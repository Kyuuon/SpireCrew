using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// QuickSL's vote and both readiness barriers only count real peers. Its
// temporary load lobby and the resulting RunLobby must also include seats.
internal static class QuickReload
{
    private static bool checkedMods;
    public static bool Loading { get; private set; }

    // Wait for the first multiplayer lobby so that mod load order is irrelevant.
    internal static void Install()
    {
        if (checkedMods) return;
        checkedMods = true;
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "QuickSL");
        if (assembly == null) return;
        var harmony = new Harmony("spirecrew.quicksl");
        try
        {
            MethodInfo Method(string type, string name) =>
                assembly.GetType("QuickSL.Core." + type)?.GetMethod(name, BindingFlags.Static |
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(type, name);
            var load = Method("QuickSlLobbyCompat", "AddConnectedPlayersToLoadLobby");
            var prune = Method("QuickSlLobbyCompat", "KeepOnlyConnectedRunLobbyPlayers");
            var reload = Method("QuickSlMultiplayerReloader", "ExecuteLocalMultiplayerQuickSlAsync");
            if (reload.ReturnType != typeof(Task) || reload.GetParameters().Last().ParameterType != typeof(RunState) ||
                prune.GetParameters().Last().ParameterType != typeof(IReadOnlySet<ulong>) ||
                load.GetParameters().First().ParameterType != typeof(LoadRunLobby))
                throw new NotSupportedException("QuickSL 接口已变化");
            HarmonyMethod Patch(string name) => new(typeof(QuickReload), name);
            harmony.Patch(load, postfix: Patch(nameof(Loaded)));
            harmony.Patch(prune, prefix: Patch(nameof(KeepSeats)));
            harmony.Patch(reload, prefix: Patch(nameof(Begin)), postfix: Patch(nameof(Watch)));
            GD.Print($"[SpireCrew] QuickSL {assembly.GetName().Version} 联机读档已接入");
        }
        catch (Exception e)
        {
            harmony.UnpatchAll(harmony.Id);
            SpireCrewMod.Warn("QuickSL 联机读档适配不可用", e);
        }
    }

    private sealed record Resume(INetGameService Service, RunState Target, bool Approved,
        (PlayerSeat Seat, ulong Grant)[] Seats);

    private static void Begin(RunState runState, out Resume? __state)
    {
        __state = null;
        var game = RunManager.Instance;
        if (Loading || game.DebugOnlyGetState() is not {} old || !old.Players.Any(p => LocalPlayers.IsSeat(p.NetId))) return;
        bool sameParty = old.Rng.Seed == runState.Rng.Seed &&
            old.Players.Select(p => p.NetId).SequenceEqual(runState.Players.Select(p => p.NetId));
        var slots = Enumerable.Range(1, LocalPlayers.Count).Where(LocalPlayers.Owns)
            .Select(i => (Seat: Crew.Get(i), Grant: SeatControl.Granted(i))).ToArray();
        __state = new(game.NetService, runState, sameParty && !Crew.NeedsApproval, sameParty ? slots : []);
        Loading = true;
        foreach (var (seat, _) in slots)
        {
            seat.Chat?.Cancel();
            seat.StopDecision();
        }
    }

    private static void Loaded(LoadRunLobby __0)
    {
        if (Loading) LocalPlayers.RestoreQuickLobby(__0);
    }

    private static void KeepSeats(RunManager __0, ref IReadOnlySet<ulong> __1)
    {
        if (!Loading || __0.RunLobby == null) return;
        // Never mutate QuickSL's own set. It is also used by the next network
        // barrier and would then wait on a peer that doesn't exist.
        var included = __1.ToHashSet();
        foreach (var id in __0.RunLobby.PlayerIds)
            if (LocalPlayers.IsSeat(id) && included.Any(owner => LocalPlayers.BelongsTo(id, owner)))
                included.Add(id);
        __1 = included;
    }

    private static void Watch(Resume? __state, ref Task __result)
    {
        if (__state != null) __result = Finish(__state, __result);
    }

    private static async Task Finish(Resume previous, Task reload)
    {
        try { await reload; }
        finally { Loading = false; }
        var game = RunManager.Instance;
        if (game.NetService != previous.Service || !previous.Service.IsConnected ||
            game.DebugOnlyGetState() != previous.Target) return;
        // New PlayerSeat instances have new external sessions. Never replay an
        // action, chat result or observation from the abandoned timeline.
        if (previous.Approved) Crew.AllowResume();
        foreach (var (old, grant) in previous.Seats)
        {
            int slot = LocalPlayers.Slot(old.Id);
            if (!LocalPlayers.Owns(slot)) continue;
            var seat = Crew.Get(slot);
            seat.Alias = old.Alias;
            seat.DefaultModel = old.DefaultModel;
            seat.Paused = old.Paused;
            seat.Tokens = old.Tokens;
            seat.Input = old.Input;
            seat.Output = old.Output;
            seat.Cached = old.Cached;
            seat.Reasoning = old.Reasoning;
            seat.Unknown = old.Unknown;
            seat.Sent = null;
            if (grant != 0 && game.RunLobby?.PlayerIds.Contains(grant) == true) SeatControl.Grant(slot, grant);
        }
    }
}
