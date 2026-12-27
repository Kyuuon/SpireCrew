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
    public readonly Inbox Results=new(64), Team=new(8), Direct=new(16);
    public object? Review, AgentWakeFor;
    public Wait? Waiting;
    public ulong Sender;
    public bool TeamChanged;
    public bool Asked;
    public void Wake() { Review=null; Waiting=null; }
    public void ReleaseInput() { Wake(); Direct.Clear(); Sender=0; }
    public bool Paused;
    public int Failures;
    public long RetryAt, NextMention;
    public long Tokens, Input, Output, Cached, Reasoning;
    public int Unknown, TurnCount;
    public double TurnSeconds;
    public CancellationTokenSource? Chat;
    public Pending? Current;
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

    internal sealed class Pending(object source,string kind,string[] next)
    {
        public object Source { get; set; }=source;
        public readonly string Kind=kind;
        public readonly string[] Next=next;
        public readonly CancellationTokenSource Stop=new();
        public Task<Reply?> Response=null!;
        public long Messages;
    }

    // No background timer. Once the live input is released its deadline is gone.
    internal sealed class Wait(Pending input,bool watch,int? requestedMs)
    {
        public readonly Pending Input=input;
        public readonly bool Watch=watch;
        public readonly long Started=Environment.TickCount64;
        public int DurationMs { get; private set; }
        public void Limit(int maxMs) => DurationMs=requestedMs is >0 ? Math.Min(requestedMs.Value,maxMs) : maxMs;
    }

    public void LimitWait(int maxMs)
    {
        if (Waiting is not {} wait) return;
        wait.Limit(maxMs);
        Status=(wait.Watch ? "等队友操作或消息" : "等消息")+$" · {wait.DurationMs/1000.0:0.###} 秒后再看";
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
        if (!Seats.TryGetValue(LocalPlayers.Id(slot),out var a)) return;
        if (ReferenceEquals(a.Current?.Source,source)) a.StopDecision();
        if (ReferenceEquals(a.Review,source))
        {
            if (a.Waiting!=null) a.Status="已完成";
            a.Wake();
        }
        if (ReferenceEquals(a.AgentWakeFor,source)) a.AgentWakeFor=null;
    }

    // Only an observed change or a request from the player reopens a submitted input.
    public static bool Revisit(int slot,object source)
    {
        var a=Get(slot);
        return a.Direct.Count!=0 || ReferenceEquals(a.Review,source);
    }

    public static void TransferReview(int slot,object from,object to)
    {
        if (!Seats.TryGetValue(LocalPlayers.Id(slot),out var a)) return;
        if (ReferenceEquals(a.Review,from)) a.Review=to;
        if (ReferenceEquals(a.AgentWakeFor,from)) a.AgentWakeFor=to;
        if (a.Waiting is {} wait && ReferenceEquals(wait.Input.Source,from)) wait.Input.Source=to;
    }

    // Use the same public event for the wake condition and the next observation.
    // Several changes before the player can act still require only one new view.
    internal static void TeamActed(MegaCrit.Sts2.Core.Entities.Players.Player actor,string fact)
    {
        if (run==null || !ReferenceEquals(actor.RunState,run) || !LocalPlayers.HasLocal) return;
        string line=PlayerName(actor)+" · "+fact;
        foreach (var seat in Seats.Values)
        {
            if (seat.Id==actor.NetId || !LocalPlayers.Owns(LocalPlayers.Slot(seat.Id))) continue;
            seat.Results.Add(line);
            seat.TeamChanged=true;
        }
    }

    internal sealed record Batch<T>(Queue<T> Steps,Decision Answer);

    internal sealed class Decision(Reply reply,PlayerSeat.Pending request)
    {
        public JsonElement Action => reply.Action;
        public string Next => reply.Next!;

        public void Accept(int slot)
        {
            var a=Get(slot);
            a.Ready();
            a.Status="正在执行";
            a.ReleaseInput();
            Speak(a,reply.Say);
        }

        // Called by the native adapter only after the last step actually succeeded.
        // Only the native input's lifetime determines whether a wait survives.
        public void Complete(int slot,bool acted=true)
        {
            var a=Get(slot);
            if (!SeatControl.Drives(slot) || Manual.Controls(a.Id) || a.Paused) return;
            if (a.Status=="正在执行") a.Status="已完成";
            if (acted) a.AgentWakeFor=null;
            Speak(a,reply.SayAfter);
            if (a.Direct.Count>0) return;
            if (Next is "observe" or "wait" or "watch") a.Review=request.Source;
            if (Next is "wait" or "watch")
            {
                a.Waiting=new(request,Next=="watch",reply.WaitMs);
                a.LimitWait(Config(slot).MaxWaitMs);
            }
        }
    }

    private static void Speak(PlayerSeat seat,string? message)
    {
        if (message?.Trim() is {Length:>0} line)
            TeamWire.Send(seat.Id,SpireCrewMod.Clip(line.ReplaceLineEndings(" "),240));
    }

    private static bool Sleeping(PlayerSeat seat,object source)
    {
        if (seat.Waiting is not {} wait || !ReferenceEquals(wait.Input.Source,source)) return false;
        var before=wait.Input;
        if (wait.Watch && seat.TeamChanged)
        {
            seat.AgentWakeFor=null;
            return false;
        }
        // One speech-only wake per unchanged input prevents two waiting models
        // from keeping each other running forever. All lines still enter context.
        if (seat.Team.Position!=before.Messages && seat.Team.Count!=0 && !ReferenceEquals(seat.AgentWakeFor,source))
        {
            seat.AgentWakeFor=source;
            return false;
        }
        long elapsed=Environment.TickCount64-wait.Started;
        if (elapsed<wait.DurationMs) return true;
        seat.Results.Add($"主动等待已到期，已等 {elapsed} ms。请按最新局面自行决定。");
        return false;
    }

    public static bool Decide(int slot,object source,string kind,Func<string> describe,string[] outcomes,
        out Decision decision,bool keep=false,Func<JsonElement,bool>? idle=null)
    {
        decision=null!;
        var a=Get(slot);
        a.Asked=true;
        if (Manual.Controls(a.Id) || a.Paused || !LocalPlayers.Owns(slot) || !SeatControl.Drives(slot) ||
            NeedsApproval || Models.Length==0 || Retrying(slot) || a.Chat!=null || Sleeping(a,source)) return false;
        a.Waiting=null;
        a.Review=source; // still needs a decision after a disconnect, even on a submitted vote
        bool control=a.Direct.Count!=0 && a.Sender!=0 && SeatControl.CanControl(slot,a.Sender);
        var pending=a.Current;
        if (pending==null || !ReferenceEquals(pending.Source,source))
        {
            a.StopDecision();
            string task=describe();
            if (a.Error!="") task+="\n上次请求未得到可执行的回答，请按本次选项重新决定。"+a.Error;
            string[] next=[..outcomes,"wait","watch"];
            if (keep) next=[..next,"keep"];
            if (control) next=[..next,"pause"];
            a.TeamChanged=false;
            a.Current=pending=new(source,kind,next) { Messages=a.Team.Position };
            a.Status="思考中";
            string? message=a.Direct.Count>0 ? string.Join('\n',a.Direct) : null;
            pending.Response=Exchange(slot,a,kind,task,message,pending.Stop.Token,next:next);
        }
        if (!pending.Response.IsCompleted || pending!=a.Current) return false;
        var reply=pending.Response.GetAwaiter().GetResult();
        a.StopDecision();
        if (reply==null || reply.Action.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object) ||
            reply.Next==null || !pending.Next.Contains(reply.Next) || reply.Next=="pause" && !control || reply.Next=="keep" && !keep)
        {
            Fail(slot,a.Error!="" ? a.Error : "模型未指定可用的行动及后续操作");
            return false;
        }
        decision=new(reply,pending);
        bool empty=idle?.Invoke(reply.Action) ?? (reply.Action.ValueKind==JsonValueKind.Array && reply.Action.GetArrayLength()==0);
        if (reply.Next is "pause" or "keep" || empty && reply.Next is ("wait" or "watch"))
        {
            if (!empty || !string.IsNullOrWhiteSpace(reply.SayAfter))
            {
                Fail(slot,"空操作时用 say 发言，暂停或保留原决定不能附带行动");
                return false;
            }
            decision.Accept(slot);
            if (reply.Next=="pause") SeatControl.Pause(slot,true);
            else if (reply.Next=="keep") a.Status="维持原选择";
            else decision.Complete(slot,acted:false);
            return false;
        }
        return true;
    }

    public static string PlayerName(MegaCrit.Sts2.Core.Entities.Players.Player player) =>
        LocalPlayers.IsSeat(player.NetId) ? $"@{LocalPlayers.Slot(player.NetId)} {Name(LocalPlayers.Slot(player.NetId))}" :
        LocalPlayers.Service?.NetId==player.NetId ? "创建者" : TeamChat.Name(player.NetId);

    private static object? Observe(int slot,PlayerSeat a)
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
                floor=now.Floor, room=run.CurrentRoom?.GetType().Name, character=player.Character.Id.Entry,
                hp=now.HP, maxHP=player.Creature.MaxHp, gold=now.Gold,
                routes=RoomBots.Routes(player),
                votes=run.Players.Select(p=>(p,point:RoomBots.ConfirmedDestination(p))).Where(v=>v.point!=null)
                    .Select(v=>new {player=PlayerName(v.p),row=v.point!.coord.row,col=v.point.coord.col+1,type=v.point.PointType.ToString()}).ToArray(),
                relics=player.Relics.Select(r=>r.Id.Entry),
                potions=player.PotionSlots.Select(p=>p?.Id.Entry),
                deck=player.Deck.Cards.Select(c=>c.Id.Entry+(c.IsUpgraded?"+":""))
            };
        }
        return state;
    }

    private static async Task<Reply?> Exchange(int slot,PlayerSeat a,string kind,string options,string? message,CancellationToken token,string? speaker=null,string[]? next=null)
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
        var observation=new Observation(a.Session,slot,kind,options,Observe(slot,a),a.Results.ToArray(),message,config with {Name=Name(slot)},
            speaker,config.HearTeam && a.Team.Count>0 ? a.Team.ToArray() : null,next);
        long facts=a.Results.Position, messages=a.Team.Position;
        long start=Stopwatch.GetTimestamp();
        var reply=await AgentLink.Play(observation,a,token);
        if (token.IsCancellationRequested || QuickReload.Loading || a.Id!=LocalPlayers.Id(slot) ||
            !LocalPlayers.Owns(slot) || SeatControl.Driver(slot)!=0 || Manual.Controls(a.Id) ||
            !ReferenceEquals(a,Get(slot))) return null;
        Metric(slot,"inference",Stopwatch.GetElapsedTime(start).TotalSeconds,reply==null ? "failed" : "ok");
        if (reply!=null)
        {
            a.Results.Acknowledge(facts);
            a.Team.Acknowledge(messages);
        }
        return reply;
    }
}
