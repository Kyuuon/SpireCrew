using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static partial class LocalPlayers
{
    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), MethodType.Constructor,
        [typeof(INetGameService), typeof(ILoadRunLobbyListener), typeof(ClientLoadJoinResponseMessage)])]
    private static void ClientResume(LoadRunLobby __instance)
    {
        if (__instance.NetService.Type != NetGameType.Client || __instance.GameMode == GameMode.Daily) return;
        Requested = 0;
        _load = __instance;
        // The screen does not own the lobby until this constructor returns.
        RestoreSeats(__instance, notify: false);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.AddLocalHostPlayer))]
    private static void Resume(LoadRunLobby __instance)
    {
        if (__instance.NetService.Type != NetGameType.Host || __instance.GameMode == GameMode.Daily) return;
        Requested = 0;
        _load = __instance;
        RestoreSeats(__instance);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.CleanUp))]
    private static void LeaveLoadLobby(LoadRunLobby __instance)
    {
        if (_load == __instance) _load = null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(LoadRunLobby), "HandleClientLoadJoinRequestMessage")]
    private static bool ValidateResume(LoadRunLobby __instance, ulong __1)
    {
        if (__instance.NetService is not INetHostGameService host || __instance.GameMode == GameMode.Daily ||
            !__instance.Run.Players.Any(p => IsSeat(p.NetId)))
            return true;
        if (IsSeat(__1))
        {
            host.DisconnectClient(__1, NetError.InvalidJoin, false);
            return false;
        }
        return !__instance.PlayerIds.Contains(__1);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), "HandleClientLoadJoinRequestMessage")]
    private static void HostResumed(LoadRunLobby __instance) => RestoreSeats(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), "HandlePlayerReconnectedMessage")]
    private static void PeerResumed(LoadRunLobby __instance) => RestoreSeats(__instance);

    // Derive the same roster on all three paths: host, newly joined client and
    // existing clients. No extra packets can race the load screen's handlers.
    private static void RestoreSeats(LoadRunLobby lobby, bool notify = true)
    {
        if (lobby.GameMode == GameMode.Daily || !lobby.Run.Players.Any(p => IsSeat(p.NetId))) return;
        var connected = lobby.PlayerIds.ToHashSet();
        var owners = lobby.Run.Players.Where(p => !IsSeat(p.NetId))
            .GroupBy(p => p.NetId & OwnerMask)
            .Where(g => g.Count() == 1 && connected.Contains(g.First().NetId))
            .Select(g => g.Key).ToHashSet();
        foreach (var saved in lobby.Run.Players)
        {
            var id = saved.NetId;
            if (!IsSeat(id) || !owners.Contains((id >> 8) & OwnerMask) || !connected.Add(id)) continue;
            var player = new LoadRunLobbyPlayer { id = id, isModded = true, isReady = true };
            lobby.Players.Add(player);
            if (notify) lobby.LobbyListener.PlayerConnected(player);
        }
    }

    // QuickSL uses the host lobby constructor even on clients and populates
    // its list directly instead of delivering PlayerReconnectedMessage.
    internal static void RestoreQuickLobby(LoadRunLobby lobby)
    {
        Requested = 0;
        _load = lobby;
        RestoreSeats(lobby, notify: false);
    }

    // The vanilla partial-load prompt counts connected peers, but map votes,
    // events and end turn still require the full RunState.FromSerializable roster.
    [HarmonyPostfix, HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.IsAboutToBeginGame))]
    private static void CheckRoster(LoadRunLobby __instance, ref bool __result)
    {
        var lobby = __instance;
        if (lobby.GameMode == GameMode.Daily || !lobby.NetService.Type.IsMultiplayer() ||
            !lobby.Run.Players.Any(p => IsSeat(p.NetId))) return;
        var connected = lobby.PlayerIds.ToHashSet();
        if (connected.Count == lobby.Run.Players.Count && lobby.Run.Players.All(p => connected.Contains(p.NetId))) return;
        __result = false;
        if (!lobby.IsPlayerReady(lobby.NetService.NetId)) return;
        CrewPanel.Toast(lobby.Run.Players.Any(p => !IsSeat(p.NetId) && !connected.Contains(p.NetId))
            ? "请等待原存档的所有真人玩家回到大厅。各自的 Agent 会随本人恢复。"
            : "无法确认存档里的 Agent 归属，已暂停载入。");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandlePlayerLeftMessage")]
    private static extern void LeaveLoad(LoadRunLobby lobby, PlayerLeftMessage message, ulong senderId);

    [HarmonyPrefix, HarmonyPatch(typeof(LoadRunLobby), "OnDisconnectedFromClientAsHost")]
    private static void OwnerLeftLoad(LoadRunLobby __instance, ulong __0) => DropSeats(__instance, __0);

    [HarmonyPrefix, HarmonyPatch(typeof(LoadRunLobby), "HandlePlayerLeftMessage")]
    private static void PeerLeftLoad(LoadRunLobby __instance, PlayerLeftMessage __0) =>
        DropSeats(__instance, __0.playerId);

    private static void DropSeats(LoadRunLobby lobby, ulong owner)
    {
        if (IsSeat(owner) || lobby.GameMode == GameMode.Daily || !lobby.PlayerIds.Contains(owner)) return;
        foreach (var id in lobby.PlayerIds.Where(id => BelongsTo(id, owner)).ToArray())
            LeaveLoad(lobby, new PlayerLeftMessage(id), lobby.NetService.NetId);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandlePlayerLeftMessage")]
    private static extern void LeaveRun(RunLobby lobby, PlayerLeftMessage message, ulong senderId);

    // NJoinFriendScreen disconnects every Running response. Avoid accepting a
    // transient live peer (and enabling actions) before that disconnect arrives.
    [HarmonyPrefix, HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
    private static bool CheckLiveJoin(RunLobby __instance, ulong __1, INetGameService ____netService,
        IPlayerCollection ____playerCollection)
    {
        if (____netService is not INetHostGameService host || __instance.GameMode == GameMode.Daily ||
            !____playerCollection.Players.Any(p => IsSeat(p.NetId))) return true;
        if (!__instance.PlayerIds.Contains(__1))
            host.DisconnectClient(__1, NetError.RunInProgress, false);
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RunLobby), MethodType.Constructor,
        [typeof(GameMode), typeof(INetGameService), typeof(IRunLobbyListener), typeof(IPlayerCollection),
            typeof(IEnumerable<RunLobbyPlayer>)])]
    private static void WatchRun(RunLobby __instance, INetGameService netService, IPlayerCollection playerCollection)
    {
        if (__instance.GameMode == GameMode.Daily || !netService.Type.IsMultiplayer() ||
            !playerCollection.Players.Any(p => IsSeat(p.NetId))) return;
        // Keep saved identities intact. Only the live lobby loses these seats.
        // Invoke the game's normal handlers for combat sync, shops and rest sites.
        void DisconnectOwner(ulong owner)
        {
            if (IsSeat(owner)) return;
            foreach (var id in __instance.PlayerIds.Where(id => BelongsTo(id, owner)).ToArray())
                LeaveRun(__instance, new PlayerLeftMessage(id), netService.NetId);
            if (netService.Type == NetGameType.Host && netService.IsConnected)
                CrewPanel.Toast("有队友掉线。请房主保存退出，从联机读档大厅等原队友重连，再继续游戏。");
        }
        // A disconnect during the fade can precede construction of the run lobby.
        foreach (var player in playerCollection.Players)
            if (!IsSeat(player.NetId) && !__instance.PlayerIds.Contains(player.NetId))
                DisconnectOwner(player.NetId);
        __instance.RemotePlayerDisconnected += DisconnectOwner;
    }
}
