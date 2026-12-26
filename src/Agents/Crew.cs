using Environment = System.Environment;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Runs;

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
        Apply(slot,s);
        Persist();
    }

    internal static void ChangeTeam(Func<SeatSettings,SeatSettings> change)
    {
        for (int i=1;i<=LocalPlayers.Count;i++)
            if (LocalPlayers.Owns(i)) Apply(i,change(Config(i)));
        Persist();
    }

    private static void Apply(int slot, SeatSettings s)
    {
        var old=Config(slot);
        s=s with {Name=CleanName(s.Name),StartDelayMs=Math.Clamp(s.StartDelayMs,0,15000),
            PlayDelayMs=Math.Clamp(s.PlayDelayMs,0,3000)};
        settings[LocalPlayers.LocalIndex(slot)] = s;
        var enabled=s.Follow & ~old.Follow;
        var seat=Get(slot);
        if (old.HearTeam && !s.HearTeam) seat.Team.Clear();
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
    }

    private static void Persist()
    {
        try
        {
            var file = Path.Combine(folder, "seats.json");
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(settings));
            File.Move(file + ".tmp",file,true);
            if (Models.Length>0) Notice = "已保存";
        }
        catch (Exception e) { Notice = $"本次生效，写入设置失败 · {e.Message}"; }
    }

    public static void Init()
    {
        folder = ProjectSettings.GlobalizePath("user://SpireCrew");
        try
        {
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "seats.json");
            if (File.Exists(file)) settings = JsonSerializer.Deserialize<Dictionary<int,SeatSettings>>(File.ReadAllText(file)) ?? new();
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
            foreach (var player in run.Players)
            {
                int slot=LocalPlayers.Slot(player.NetId);
                if (slot==0) continue;
                try
                {
                    ChoiceBots.Tick(player);
                    if (ChoiceBots.Busy(player) || !SeatControl.Drives(slot)) continue;
                    CombatBots.Tick(player);
                    RoomBots.Tick(player);
                }
                catch (Exception e) { Fail(slot,"当前操作无法完成"); SpireCrewMod.Warn($"席位 {slot}",e); }
            }
        }
    }

    private static void Reset()
    {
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
        if (a.Failures==1) CrewPanel.SystemLine($"{Name(slot)} · {a.Error}，将自动重试");
    }

    public static bool Retrying(int slot) => Get(slot).RetryAt>Environment.TickCount64;

    internal static bool CanRetry(int slot) => LocalPlayers.Owns(slot) && !NeedsApproval &&
        !QuickReload.Loading && !Paused(slot) && SeatControl.Driver(slot)==0 &&
        !Manual.Controls(LocalPlayers.Id(slot)) && (Models.Length==0 || Get(slot) is { Current:not null } or { Failures:>0 });

    internal static void Retry(int slot)
    {
        if (!CanRetry(slot)) return;
        if (Models.Length==0) { AgentLink.Refresh(); return; }
        var seat=Get(slot);
        seat.StopDecision();
        seat.RetryAt=0;
        seat.Status="正在重试";
    }

    public static bool Paused(int slot) => Get(slot).Paused;
    public static void Status(int slot,string text) => Get(slot).Status = text;
    public static string TokenText(int slot)
    {
        var a = Get(slot);
        return $"{a.Tokens:N0}" + (a.Unknown > 0 ? "+" : "") + " tok";
    }
    public static string Activity(int slot)
    {
        var a=Get(slot);
        if (Manual.Controls(a.Id)) return "手动操作";
        return a.Paused ? "已暂停" : NeedsApproval ? "待接入" : Models.Length==0 ? "等待连接" :
            Retrying(slot) ? $"{(a.RetryAt-Environment.TickCount64+999)/1000} 秒后重试" : a.Status;
    }

    public static string Snapshot(int slot)
    {
        var a = Get(slot);
        var driver=SeatControl.Driver(slot);
        if (driver!=0) return $"{TeamChat.Name(driver)} 操作中   {TokenText(slot)}";
        if (!LocalPlayers.Owns(slot)) return TokenText(slot);

        var timing = a.TurnCount == 0 ? "" : $" · 回合均 {a.TurnSeconds/a.TurnCount:0.0}s";
        return $"{Activity(slot)}   {TokenText(slot)}{timing}";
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

    internal static int[]? ParseIndexes(string? text, int min, int max, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            int[]? picks = JsonSerializer.Deserialize<int[]>(text);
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
