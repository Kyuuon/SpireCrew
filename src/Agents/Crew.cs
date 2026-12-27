using Environment = System.Environment;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.GameActions;

namespace SpireCrew;

internal static partial class Crew
{
    private static readonly Dictionary<ulong,PlayerSeat> Seats = new();
    private static Dictionary<int,SeatSettings> settings = new();
    private static RunState? run;
    private static string folder = "";
    private static bool controlling;
    private static long nextStatus, nextCatalog;
    private static int resumed;
    public static bool NeedsApproval => run!=null && LocalPlayers.MyCount>Math.Max(resumed,LocalPlayers.Requested);
    public static void AllowResume() => resumed=LocalPlayers.MyCount;
    public static ModelSpec[] Models = [];
    public static string Notice = "在多人选角时添加队友";
    public static PlayerSeat Get(int slot)
    {
        var id=LocalPlayers.Id(slot);
        if (!Seats.TryGetValue(id,out var seat)) Seats[id]=seat=new(id);
        return seat;
    }
    public static string CleanName(string? name) => SpireCrewMod.Clip(
        string.Concat((name ?? "").Where(c=>!char.IsControl(c) && c is not ('[' or ']' or '@' or '＠'))).Trim(),12);

    private static readonly string[] Roots = [
        "七海","千夏","小凛","小葵","白露","小满","小雪","小椿","月见","星野","小羽","莉莉",
        "布丁","白桃","柚子","小熊","奶盖","年糕","抹茶","橘子","可乐","小鹿","团子","猫猫",
        "阿澪","小雾","小樱","小夏","小夜","铃音","小鱼","小盐","小蓝","桃子","咕咕","小光"
    ];
    private static readonly string[] Endings = [
        "不熬夜","想睡觉","同学","酱","不咕了","今天也在摸鱼","要早睡","超凶","不加糖","困了",
        "不想上班","不吃葱","在摸猫","不迷路","不背锅","打不过","魔法使","是只猫","不掉线","有点菜"
    ];

    private static string RandomName(string avoid="")
    {
        var taken=Seats.Values.Select(s=>s.Alias).ToHashSet();
        taken.Add(avoid);
        string name;
        do
        {
            var root=Roots[Random.Shared.Next(Roots.Length)];
            name=Random.Shared.Next(6) switch {
                0=>"晚安"+root, 1=>"路过的"+root, _=>root+Endings[Random.Shared.Next(Endings.Length)]
            };
        } while (taken.Contains(name));
        return name;
    }

    public static string Name(int slot)
    {
        var seat=Get(slot);
        if (seat.Alias=="" && LocalPlayers.Owns(slot))
        {
            var saved=CleanName(settings.GetValueOrDefault(LocalPlayers.LocalIndex(slot))?.Name);
            seat.Alias=saved=="" ? RandomName() : saved;
        }
        return seat.Alias=="" ? $"Agent {slot}" : seat.Alias;
    }

    public static void Rename(int slot,string text)
    {
        if (!LocalPlayers.Owns(slot)) return;
        string name=CleanName(text);
        if (name==Name(slot)) return;
        var seat=Get(slot);
        seat.Alias=name=="" ? RandomName(seat.Alias) : name;
        Save(slot,Config(slot) with {Name=name});
        LocalPlayers.RefreshName(seat.Id);
        CrewPanel.Changed();
        nextStatus=0;
    }

    public static SeatSettings Config(int slot)
    {
        if (!LocalPlayers.Owns(slot)) return new("", "", "default");
        var s=settings.GetValueOrDefault(LocalPlayers.LocalIndex(slot)) ?? new("", "", "default");
        // Choose the default once per seat. Reconnecting may reorder the catalog.
        return s.Model=="" && Models.Length>0 ? WithModel(s,Get(slot).DefaultModel ??= Models[0]) : s;
    }
    public static SeatSettings WithModel(SeatSettings s,ModelSpec model) =>
        s with { Model=model.Id, Effort=model.Efforts.Contains("low") ? "low" : model.DefaultEffort ?? "",
            Tier=model.Tiers.Contains("default") ? "default" : model.Tiers[0] };

    public static void Save(int slot, SeatSettings s)
    {
        if (!LocalPlayers.Owns(slot)) return;
        var old=Config(slot);
        s=s with {Name=CleanName(s.Name),StartDelayMs=Math.Clamp(s.StartDelayMs,0,15000),
            PlayDelayMs=Math.Clamp(s.PlayDelayMs,0,3000),MaxWaitMs=Math.Clamp(s.MaxWaitMs,1000,30000)};
        settings[LocalPlayers.LocalIndex(slot)] = s;
        var enabled=s.Follow & ~old.Follow;
        var seat=Get(slot);
        if (s.MaxWaitMs!=old.MaxWaitMs) seat.LimitWait(s.MaxWaitMs);
        if (!s.HearTeam) seat.Team.Clear();
        if (old.Model!=s.Model || old.Effort!=s.Effort || old.Tier!=s.Tier)
        {
            seat.Chat?.Cancel();
            seat.StopDecision();
            seat.Ready();
        }
        if (seat.Current is {} pending && pending.Kind switch {
            "map"=>enabled.HasFlag(Follow.Route),
            "chest"=>enabled.HasFlag(Follow.Relic),
            "event"=>enabled.HasFlag(Follow.Event) && run?.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom &&
                RunManager.Instance.EventSynchronizer.IsShared,
            _=>false
        }) seat.StopDecision();
        try
        {
            var file = Path.Combine(folder, "seats-0.8.json");
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(settings));
            File.Move(file + ".tmp",file,true);
            if (Models.Length>0) Notice = $"{Name(slot)} · 已保存";
        }
        catch (Exception e) { Notice = $"本次生效，写入设置失败 · {e.Message}"; }
    }

    public static void Init()
    {
        folder = ProjectSettings.GlobalizePath("user://SpireCrew");
        try
        {
            Directory.CreateDirectory(folder);
            // The shared file may contain settings belonging to newer versions.
            var file = Path.Combine(folder, "seats-0.8.json");
            if (!File.Exists(file)) file = Path.Combine(folder, "seats.json");
            if (File.Exists(file)) settings = JsonSerializer.Deserialize<Dictionary<int,SeatSettings>>(File.ReadAllText(file)) ?? new();
            foreach (var (slot,s) in settings)
                if (s.MaxWaitMs is <1000 or >30000) settings[slot]=s with {MaxWaitMs=5000};
        }
        catch (Exception ex) { Notice = $"读取本地设置失败 · {ex.Message}"; }
        TeamWire.Spoken+=(sender,text)=>Hear(sender,text);
        TeamWire.SeatReceived+=(id,total,partial,name)=>{
            var seat=Get(LocalPlayers.Slot(id));
            seat.Tokens=total;
            seat.Unknown=partial ? 1 : 0;
            if (seat.Alias==name) return;
            seat.Alias=name;
            LocalPlayers.RefreshName(id);
            CrewPanel.Changed();
        };
        TeamWire.Left+=Reset;
    }

    public static void Tick(RunState? state)
    {
        if (run!=state)
        {
            if (run!=null) Reset();
            run=state;
        }
        if (QuickReload.Loading) return;
        bool local=LocalPlayers.HasLocal;
        if (local && (!controlling || Models.Length==0 && Environment.TickCount64>=nextCatalog))
        {
            nextCatalog=Environment.TickCount64+10000;
            AgentLink.Refresh();
        }
        controlling=local;
        if ((local || Seats.Count>0) && Environment.TickCount64>=nextStatus)
        {
            nextStatus=Environment.TickCount64+1000;
            // The lobby can renumber players. Keep seats by game identity.
            if (LocalPlayers.CurrentLobby!=null)
                foreach (var id in Seats.Keys.Where(id=>id!=0 && LocalPlayers.Slot(id)==0).ToArray())
                    if (Seats.Remove(id,out var seat)) seat.Cancel();
            for (int i=1;i<=LocalPlayers.Count;i++)
            {
                if (!LocalPlayers.Owns(i)) continue;
                var a=Get(i);
                var usage=(a.Tokens,a.Unknown>0,Name(i));
                if (usage==a.Sent) continue;
                TeamWire.Send(a.Id,"",usage);
                a.Sent=usage;
            }
        }
        if (run is { IsGameOver:false } && LocalPlayers.Count>0)
        {
            unsubscribe ??= Listen(RunManager.Instance);
            foreach (var player in run.Players)
            {
                int slot=LocalPlayers.Slot(player.NetId);
                if (slot==0) continue;
                try
                {
                    var seat=Get(slot);
                    seat.Asked=false;
                    ChoiceBots.Tick(player);
                    if (ChoiceBots.Busy(player) || !SeatControl.Drives(slot)) continue;
                    CombatBots.Tick(player);
                    RoomBots.Tick(player);
                    if (!seat.Asked && seat.Direct.Count>0 && seat.Current==null && seat.Chat==null &&
                        !Manual.Controls(player.NetId) && !SeatActions.Busy(player.NetId) && !RoomBots.Resolving(player) &&
                        !RoomBots.Moving(player) && !RunManager.Instance.IsChangingRooms && CombatBots.CurrentTurn(player)==null)
                    {
                        var message=string.Join('\n',seat.Direct);
                        var sender=seat.Sender;
                        seat.ReleaseInput();
                        _=Chat(slot,seat,message,sender,sender==LocalPlayers.Service?.NetId ? null : "队伍");
                    }
                }
                catch (Exception e) { Fail(slot,"当前操作无法完成"); SpireCrewMod.Warn($"席位 {slot}",e); }
            }
        }
    }

    // Bind once to the actual run. Local UI focus belongs to the human and
    // cannot describe the other players' inputs.
    private static Action? unsubscribe;
    private static Action Listen(RunManager game)
    {
        var queue=game.ActionQueueSet;
        var executor=game.ActionExecutor;
        var combat=CombatManager.Instance;
        var flavor=game.FlavorSynchronizer;
        var rest=game.RestSiteSynchronizer;
        var events=game.EventSynchronizer;
        void Ping(Player p,MapCoord coord)
        {
            if (p.RunState.GameMode!=GameMode.Blitz && p.RunState.Map.GetPoint(coord) is {} point)
                TeamActed(p,$"地图标点 {coord.row}行{coord.col+1}列 {point.PointType}");
        }
        void Chosen(RestSiteOption option,bool success,ulong id)
        {
            if (success && run?.GetPlayer(id) is {} p) TeamActed(p,"营火选择 "+option.OptionId);
        }
        void Voted(Player p)
        {
            if (events.GetPlayerVote(p) is {} index)
                TeamActed(p,$"公共事件 {events.GetEventForPlayer(p).Id.Entry} 投票，原版选项 {index}");
        }
        void Executed(GameAction action)
        {
            if (action.Exception!=null) return;
            // Finished includes no-ops when an earlier effect removed the card.
            if (action is PlayCardAction {PlayerChoiceContext:not null} play)
                TeamActed(play.Player,$"打出 {play.CardModelId.Entry} target={play.TargetId?.ToString() ?? "-1"}");
            if (action is VoteToMoveToNextActAction move && run?.GetPlayer(move.OwnerId) is {} p &&
                RoomBots.IsReady(p,move.CurrentActIndex)) TeamActed(p,"已准备进入下一幕");
        }
        void Resumed(Player p)=>TeamActed(p,"撤回了结束回合");
        void Discard(PotionModel potion)=>TeamActed(potion.Owner,"丢弃药水 "+potion.Id.Entry);
        void Use(PotionModel potion)
        {
            // The bottle is gone before the effect and any nested choice finish.
            if (executor.CurrentlyRunningAction is UsePotionAction action && action.Player==potion.Owner)
                action.AfterFinished+=done=>{
                    if (done.Exception==null) TeamActed(action.Player,$"使用药水 {potion.Id.Entry} target={action.TargetId?.ToString() ?? "-1"}");
                };
        }
        var players=run!.Players;
        foreach (var player in players)
        {
            player.PotionDiscarded+=Discard;
            player.UsedPotionRemoved+=Use;
        }
        flavor.MapPingReceived+=Ping;
        rest.AfterPlayerOptionChosen+=Chosen;
        events.PlayerVoteChanged+=Voted;
        queue.ActionEnqueued+=RoomBots.Enqueued;
        queue.ActionEnqueued+=CombatBots.Enqueued;
        executor.AfterActionExecuted+=Executed;
        combat.StateTracker.CombatStateChanged+=CombatBots.StateChanged;
        combat.PlayerEndedTurn+=CombatBots.Ended;
        combat.PlayerUnendedTurn+=Resumed;
        return ()=>{
            foreach (var player in players)
            {
                player.PotionDiscarded-=Discard;
                player.UsedPotionRemoved-=Use;
            }
            flavor.MapPingReceived-=Ping;
            rest.AfterPlayerOptionChosen-=Chosen;
            events.PlayerVoteChanged-=Voted;
            queue.ActionEnqueued-=RoomBots.Enqueued;
            queue.ActionEnqueued-=CombatBots.Enqueued;
            executor.AfterActionExecuted-=Executed;
            combat.StateTracker.CombatStateChanged-=CombatBots.StateChanged;
            combat.PlayerEndedTurn-=CombatBots.Ended;
            combat.PlayerUnendedTurn-=Resumed;
        };
    }

    private static void Reset()
    {
        unsubscribe?.Invoke();
        unsubscribe=null;
        foreach (var seat in Seats.Values) seat.Cancel();
        Manual.Reset();
        ChoiceBots.Reset();
        RoomBots.Reset();
        CombatBots.Reset();
        resumed=0;
        controlling=false;
        Seats.Clear();
    }

    public static void Fail(int slot,string reason)
    {
        if (!LocalPlayers.Owns(slot)) return;
        var a=Get(slot);
        if (a.Paused || Manual.Controls(a.Id)) return;
        a.StopDecision();
        if (Retrying(slot)) return;
        int seconds=Math.Min(15,1<<a.Failures);
        a.Failures=Math.Min(4,a.Failures+1);
        a.RetryAt=Environment.TickCount64+seconds*1000;
        a.Error=SpireCrewMod.Clip(reason,100);
        a.Status="等待重试";
        GD.Print($"[SpireCrew] slot={slot} retry={seconds}s reason={a.Error}");
        if (a.Failures==1) CrewPanel.Toast($"{Name(slot)} · {a.Error} · 将自动重试");
    }

    public static bool Retrying(int slot) => Get(slot).RetryAt>Environment.TickCount64;

    public static bool Paused(int slot) => Get(slot).Paused;
    public static void Status(int slot,string text) => Get(slot).Status = text;
    public static string TokenText(int slot)
    {
        var a = Get(slot);
        return $"{a.Tokens:N0}" + (a.Unknown > 0 ? "+" : "") + " tok";
    }
    public static string Snapshot(int slot)
    {
        var a = Get(slot);
        var driver=SeatControl.Driver(slot);
        if (driver!=0) return $"{TeamChat.Name(driver)} 操作中   {TokenText(slot)}";
        if (!LocalPlayers.Owns(slot)) return TokenText(slot);

        var timing = a.TurnCount == 0 ? "" : $" · 回合均 {a.TurnSeconds/a.TurnCount:0.0}s";
        if (Manual.Controls(a.Id)) return $"手动操作   {TokenText(slot)}";
        var status=a.Paused ? "已暂停" : NeedsApproval ? "待接入" : Models.Length==0 ? "等待连接" : a.Status;
        return $"{status}   {TokenText(slot)}{timing}";
    }

    public static void TurnEnded(int slot,double seconds)
    {
        var a=Get(slot);
        a.TurnSeconds+=seconds;
        a.TurnCount++;
        Metric(slot,"turn",seconds,"ended");
    }

    [System.Diagnostics.Conditional("CREW_SMOKE")]
    public static void Metric(int slot,string kind,double seconds,string detail)
        => GD.Print("[SpireCrew] "+JsonSerializer.Serialize(new {slot,kind,seconds=Math.Round(seconds,3),detail}));

    internal static int[]? ParseIndexes(JsonElement action, int min, int max, int count)
    {
        try
        {
            int[]? picks = action.Deserialize<int[]>();
            if (picks == null || picks.Length < min || picks.Length > max ||
                picks.Any(i => i < 0 || i >= count) || picks.Distinct().Count() != picks.Length) return null;
            return picks;
        }
        catch (JsonException) { return null; }
    }

    public static void Catalog(ModelSpec[] models,string error)
    {
        bool restored=Models.Length==0 && models.Length>0;
        if (Models.Length>0 && models.Length==0)
            foreach (var agent in Seats.Values) agent.StopDecision();
        Models=models;
        if (restored)
            foreach (var agent in Seats.Values) agent.Ready();
        Notice=error!="" ? error : models.Length>0 ? $"已连接 · {models.Length} 个模型" : "请先连接模型";
        CrewPanel.Changed();
    }

}
