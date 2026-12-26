using System.Diagnostics;
using System.Text.Json;

namespace SpireCrew;

// One player for the whole run. A game prompt is live until the game replaces
// its source or this seat answers. Talking never serializes the other seats.
internal sealed class PlayerSeat(ulong id)
{
    public readonly ulong Id=id;
    public (long Total,bool Partial,string Name)? Sent;
    public string Alias="";
    public ModelSpec? DefaultModel;
    public string Status="已就位", Error="";
    public readonly string Session=Guid.NewGuid().ToString("N");
    public readonly Inbox Results=new(64), Team=new(8);
    public bool Paused;
    public int Failures;
    public long RetryAt, NextMention;
    public long Tokens, Input, Output, Cached, Reasoning;
    public int Unknown, TurnCount;
    public double TurnSeconds;
    public CancellationTokenSource? Chat;
    public Pending? Current;
    public string? Line;
    public object? Highlight;
    public (int Floor,int HP,int Gold,int Relics)? Last;

    // Chat and gameplay can overlap. Only acknowledge facts actually seen
    // by a successful request, even if another request finished first.
    internal sealed class Inbox(int capacity) : Queue<string>
    {
        public long Position { get; private set; }
        public void Add(string text)
        {
            if (Count==capacity) Dequeue();
            Enqueue(text);
            Position++;
        }
        public void Acknowledge(long position)
        {
            while (Count>Position-position) Dequeue();
        }
    }

    internal sealed class Pending(object source,string kind)
    {
        public readonly object Source=source;
        public readonly string Kind=kind;
        public readonly CancellationTokenSource Stop=new();
        public Task<Reply?> Response=null!;
    }

    public void StopDecision()
    {
        var request=Current;
        Current=null;
        request?.Stop.Cancel();
        request?.Stop.Dispose();
    }

    public void Cancel() { Chat?.Cancel(); StopDecision(); AgentLink.End(Session); }
    public void Ready() { Failures=0; RetryAt=0; Error=""; }
}

internal static partial class Crew
{
    public static void Record(int slot,string fact)
    {
        if (!LocalPlayers.Owns(slot)) return;
        Get(slot).Results.Add(SpireCrewMod.Clip(fact,180));
    }

    public static void CancelDecision(int slot,object source)
    {
        if (Seats.TryGetValue(LocalPlayers.Id(slot),out var a) && ReferenceEquals(a.Current?.Source,source)) a.StopDecision();
    }

    public static bool Decide(int slot,object source,string kind,Func<string> describe,out string action)
    {
        action="";
        var a=Get(slot);
        a.Line=null;
        if (Manual.Controls(a.Id) || a.Paused || !LocalPlayers.Owns(slot) || !SeatControl.Drives(slot) ||
            NeedsApproval || Models.Length==0 || Retrying(slot)) return false;
        var pending=a.Current;
        if (pending==null || pending.Kind!=kind || !ReferenceEquals(pending.Source,source))
        {
            a.StopDecision();
            string task=describe();
            if (a.Error!="") task+="\n上次请求未得到可执行的回答，请按本次选项重新决定。"+a.Error;
            a.Current=pending=new(source,kind);
            a.Status="思考中";
            pending.Response=Exchange(slot,a,kind,task,null,pending.Stop.Token);
        }
        if (!pending.Response.IsCompleted || pending!=a.Current) return false;
        var reply=pending.Response.GetAwaiter().GetResult();
        a.StopDecision();
        if (reply==null || reply.Action.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            Fail(slot,a.Error!="" ? a.Error : "模型未返回决定");
            return false;
        }
        action=reply.Action.GetRawText();
        if (kind!="map") a.Line=reply.Say;
        return true;
    }

    // Only publish speech for a plan which passed the same validation as its action.
    internal static void Accept(int slot)
    {
        var seat=Get(slot);
        seat.Ready();
        Speak(seat,seat.Line);
        seat.Line=null;
    }

    private static void Speak(PlayerSeat seat,string? text)
    {
        if (text?.Trim() is {Length:>0} line)
            TeamWire.Send(seat.Id,SpireCrewMod.Clip(line.ReplaceLineEndings(" "),240));
    }

    private static object? Observe(int slot,PlayerSeat a,string? routes)
    {
        var player=run?.GetPlayer(a.Id);
        object? state=null;
        if (player!=null)
        {
            var now=(Floor:run!.TotalFloor,HP:player.Creature.CurrentHp,Gold:player.Gold,Relics:player.Relics.Count());
            if (a.Last is {} before && before!=now)
                Record(slot,$"observed floor={now.Floor} HP {before.HP}->{now.HP} gold {before.Gold}->{now.Gold} relics {before.Relics}->{now.Relics}");
            a.Last=now;
            state=new {
                floor=now.Floor, room=run.CurrentRoom?.GetType().Name, character=player.Character.Id.Entry, routes,
                hp=now.HP, maxHP=player.Creature.MaxHp, gold=now.Gold,
                relics=player.Relics.Select(r=>r.Id.Entry),
                potions=player.PotionSlots.Select(p=>p?.Id.Entry),
                deck=player.Deck.Cards.Select(c=>c.Id.Entry+(c.IsUpgraded?"+":""))
            };
        }
        return state;
    }

    private static async Task<Reply?> Exchange(int slot,PlayerSeat a,string kind,string options,string? message,CancellationToken token,string? speaker=null,string? routes=null)
    {
        if (QuickReload.Loading || Manual.Controls(a.Id) || !LocalPlayers.Owns(slot) || SeatControl.Driver(slot)!=0 || LocalPlayers.LocalIndex(slot)>Math.Max(resumed,LocalPlayers.Requested)) return null;
        var config=Config(slot);
        if (config.Model=="" || Models.Length==0) { a.Error=Notice; return null; }
        var model=Models.FirstOrDefault(m=>m.Id==config.Model);
        if (model==null || !model.Tiers.Contains(config.Tier) ||
            model.Efforts.Length>0 && !model.Efforts.Contains(config.Effort))
        {
            a.Error="请重新选择可用的模型和档位";
            return null;
        }
        var highlight=kind=="combat" && config.Highlights && run?.GetPlayer(a.Id) is {} player ? CombatBots.Highlight(player) : null;
        if (highlight!=null && highlight!=a.Highlight)
            options+=$"\nHighlight 可简短点评或沉默。{TeamChat.PlayerName(highlight.Dealer!.Player!.NetId)} 对 {CombatBots.Mark(highlight.Receiver)}·{highlight.Receiver.Name} 造成 {highlight.Result.UnblockedDamage} 点未格挡伤害。";
        var observation=new Observation(a.Session,slot,kind,options,Observe(slot,a,routes),a.Results.ToArray(),message,config with {Name=Name(slot)},
            speaker,a.Team.Count>0 ? a.Team.ToArray() : null);
        long facts=a.Results.Position, messages=a.Team.Position;
        long start=Stopwatch.GetTimestamp();
        var reply=await AgentLink.Play(observation,a,token);
        if (token.IsCancellationRequested || QuickReload.Loading || a.Id!=LocalPlayers.Id(slot) ||
            !LocalPlayers.Owns(slot) || SeatControl.Driver(slot)!=0 || Manual.Controls(a.Id) ||
            !ReferenceEquals(a,Get(slot))) return null;
        Metric(slot,"inference",Stopwatch.GetElapsedTime(start).TotalSeconds,reply==null ? "failed" : "ok");
        if (reply!=null)
        {
            if (highlight!=null) a.Highlight=highlight;
            a.Results.Acknowledge(facts);
            a.Team.Acknowledge(messages);
        }
        return reply;
    }
}
