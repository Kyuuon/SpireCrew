using Environment=System.Environment;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

[ModInitializer(nameof(Init))]
internal static class SpireCrewMod
{
    private static readonly Dictionary<string,long> warnings=new();
    private static long refresh;

    public static void Init()
    {
        var harmony=new Harmony("spirecrew.coop");
        try { harmony.PatchAll(typeof(SpireCrewMod).Assembly); }
        catch { harmony.UnpatchAll(harmony.Id); throw; }
        var tree=(SceneTree)Engine.GetMainLoop();
        LocalPlayers.Forward=SeatActions.Forward;
        TeamWire.Spoken+=TeamChat.Display;
        TeamWire.Left+=TeamChat.Clear;
        tree.Root.TreeExiting+=Voice.Reset;
        Crew.Init();
        tree.Root.TreeExiting+=AgentLink.Stop;
        tree.ProcessFrame+=Frame;
        GD.Print($"[SpireCrew] Loaded {BuildInfo.Full}");
    }

    private static void Frame()
    {
        if (NGame.Instance?.GameStartupComplete.IsCompleted!=true) return;
        try
        {
            var run=RunManager.Instance.DebugOnlyGetState();
            TeamWire.Bind(LocalPlayers.Service);
            SeatActions.Tick(run);
            Crew.Tick(run);
        }
        catch (Exception ex) { Warn("玩家",ex); }
        try
        {
            CrewPanel.Tick();
            if (Environment.TickCount64>=refresh)
            {
                refresh=Environment.TickCount64+140;
                CrewPanel.Update();
            }
        }
        catch (Exception ex) { Warn("界面",ex); }
#if CREW_SMOKE
        Smoke.Tick();
#endif
    }

    public static void Warn(string name,Exception ex)
    {
        string key = name + ex.Message;
        if (Environment.TickCount64 < warnings.GetValueOrDefault(key)) return;
        warnings[key] = Environment.TickCount64 + 5000;
        GD.PrintErr("[SpireCrew] " + name + " " + ex);
    }

    public static string Clip(string text,int n) => text.Length<=n ? text : text[..(char.IsHighSurrogate(text[n-1])?n-1:n)];
}
