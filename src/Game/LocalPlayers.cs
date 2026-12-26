using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace SpireCrew;

[HarmonyPatch]
internal static partial class LocalPlayers
{
    // Saved identity is independent of the lobby display order: 8-bit marker,
    // 48 bits of the owner's NetId (including Steam account ID), 8-bit local index.
    private const ulong Prefix = 0x5300_0000_0000_0000UL;
    private const ulong OwnerMask = 0x0000_FFFF_FFFF_FFFFUL;
    private static ulong Seat(ulong owner, int index) => Prefix | ((owner & OwnerMask) << 8) | (byte)index;
    public static bool IsSeat(ulong id) => id >> 56 == Prefix >> 56 && (byte)id is > 0 and < byte.MaxValue;
    public static bool BelongsTo(ulong botId, ulong humanId) =>
        IsSeat(botId) && !IsSeat(humanId) && ((botId >> 8) & OwnerMask) == (humanId & OwnerMask);

    public static Action<ulong, INetMessage>? Forward { get; set; }
    public static int Requested { get; private set; }

    private static StartRunLobby? _start;
    public static StartRunLobby? CurrentLobby => _start;
    private static LoadRunLobby? _load;
    private static bool _expanded;
    private static int _clientLimit;
    private static CharacterModel[] _available = [];
    private static readonly AccessTools.FieldRef<StartRunLobby, int> MaxPlayers =
        AccessTools.FieldRefAccess<StartRunLobby, int>("_maxPlayers");
    private static readonly AccessTools.FieldRef<StartRunLobby, bool> Beginning =
        AccessTools.FieldRefAccess<StartRunLobby, bool>("_isBeginningRun");
    private static readonly AccessTools.FieldRef<NetHostGameService, NetMessageBus> Bus =
        AccessTools.FieldRefAccess<NetHostGameService, NetMessageBus>("_messageBus");

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern StartRunLobbyPlayer? TryAddPlayerInFirstAvailableSlot(StartRunLobby lobby,
        SerializableUnlockState unlockState, int maxStandardAscension, int maxBlitzAscension, bool isModded, ulong playerId);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void BroadcastMessage<T>(NetHostGameService host, T message, ulong excludePeerId,
        int channel, ulong overrideSenderId) where T : INetMessage;

    internal static INetGameService? Service => _start?.NetService ?? _load?.NetService ??
        (RunManager.Instance.IsInProgress ? RunManager.Instance.NetService : null);
    private static NetHostGameService? Host => Service as NetHostGameService;
    public static bool Hosting => Host is { IsConnected: true };
    public static bool LocalSession => Service is { IsConnected: true, Type: NetGameType.Host or NetGameType.Client } &&
        (_start?.GameMode ?? _load?.GameMode ?? RunManager.Instance.DebugOnlyGetState()?.GameMode) is { } mode &&
        mode != GameMode.Daily;
    public static bool Editable => _start is { } lobby && LocalSession &&
        !Beginning(lobby) && !lobby.LocalPlayer.isReady;

    // Keep public numbers contiguous even when a creator removes an earlier seat.
    // Once launched, the game's own player list fixes this order for the run.
    private static readonly List<ulong> Ordered = [];
    private static readonly HashSet<ulong> Ambiguous = [];
    private static object? _source;
    private static int _size;
    private static List<ulong> Seats
    {
        get
        {
            var lobby = _start?.Players;
            var saved = _load?.Run.Players;
            var run = lobby == null && saved == null ? RunManager.Instance.DebugOnlyGetState()?.Players : null;
            object? source = lobby ?? (object?)saved ?? run;
            int size = lobby?.Count ?? saved?.Count ?? run?.Count ?? 0;
            if (ReferenceEquals(_source, source) && _size == size) return Ordered;
            _source = source;
            _size = size;
            Ordered.Clear();
            Ambiguous.Clear();
            var owners = new HashSet<ulong>();
            var ids = new HashSet<ulong>();
            for (int i = 0; i < size; i++)
            {
                var id = lobby != null ? lobby[i].id : saved != null ? saved[i].NetId : run![i].NetId;
                if (IsSeat(id))
                {
                    if (!ids.Add(id)) Ambiguous.Add((id >> 8) & OwnerMask);
                    Ordered.Add(id);
                }
                else if (!owners.Add(id & OwnerMask)) Ambiguous.Add(id & OwnerMask);
            }
            return Ordered;
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(StartRunLobby), "HandlePlayerJoinedMessage")]
    private static void Added() => _size = -1;

    [HarmonyPrefix, HarmonyPatch(typeof(StartRunLobby), "HandlePlayerLeftMessage")]
    private static void Removed() => _size = -1;

    public static int Count => Seats.Count;
    public static int MyCount => LocalSession && Service is { } net && Count > 0 && !Ambiguous.Contains(net.NetId & OwnerMask)
        ? Ordered.Count(id => BelongsTo(id, net.NetId)) : 0;
    public static bool HasLocal => MyCount != 0;
    public static ulong Id(int slot) => slot > 0 && slot <= Count ? Ordered[slot - 1] : 0;
    public static int Slot(ulong id) => IsSeat(id) ? Seats.IndexOf(id) + 1 : 0;
    public static bool Owns(int slot) => LocalSession && Service is { } net && BelongsTo(Id(slot), net.NetId) &&
        !Ambiguous.Contains(net.NetId & OwnerMask);
    public static int LocalIndex(int slot) => (byte)Id(slot);

    // A modded room may supply a different slot limit. Only the stock four-seat
    // room is automatically extended when an agent is actually added.
    private static int Limit(StartRunLobby lobby)
    {
        if (lobby.NetService.Type == NetGameType.Client) return _clientLimit;
        var max = MaxPlayers(lobby);
        return max == 4 ? ExpansionWire.MaxParty : Math.Min(max, ExpansionWire.MaxParty);
    }
    public static int Capacity => _start is { } lobby
        ? Math.Max(0, Limit(lobby) - lobby.Players.Count + MyCount) : MyCount;

    public static string[] Characters => _available.Select(c => c.Id.Entry).ToArray();
    public static string CharacterLabel(string id) =>
        ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry == id)?.Title.GetFormattedText() ?? id;

    public static string Character(int slot)
    {
        var id = Id(slot);
        if (id == 0) return "";
        if (_start != null) return _start.Players.Find(p => p.id == id).character?.Id.Entry ?? "";
        if (_load != null) return _load.Run.Players.Find(p => p.NetId == id)?.CharacterId?.Entry ?? "";
        return RunManager.Instance.DebugOnlyGetState()?.Players.FirstOrDefault(p => p.NetId == id)?.Character.Id.Entry ?? "";
    }

    [HarmonyPostfix, HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.InitializeFromMessage))]
    private static void ClientLobby(StartRunLobby __instance) => NewLobby(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.AddLocalHostPlayerInternal))]
    private static void NewLobby(StartRunLobby __instance)
    {
        if (__instance.NetService.Type is not (NetGameType.Host or NetGameType.Client) || __instance.Players.Count == 0 ||
            __instance.GameMode == GameMode.Daily) return;
        _start = __instance;
        Requested = 0;
        _expanded = false;
        _clientLimit = ExpansionWire.MaxParty;
        _available = UnlockState.FromSerializable(__instance.LocalPlayer.unlockState).Characters.ToArray();
        __instance.NetService.RegisterMessageHandler<SeatEditMessage>(Receive);
    }

    // A client can still hold its selection screen after RunManager.Launch.
    // From launch onwards the vanilla run roster is authoritative.
    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
    private static void Launch()
    {
        if (_start!=null) _start.NetService.UnregisterMessageHandler<SeatEditMessage>(Receive);
        _start=null;
        _load=null;
        _available=[];
    }

    [HarmonyPostfix, HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp))]
    private static void LeaveLobby(StartRunLobby __instance)
    {
        if (_start != __instance) return;
        __instance.NetService.UnregisterMessageHandler<SeatEditMessage>(Receive);
        if (!Beginning(__instance)) Requested = 0;
        _start = null;
        _available = [];
    }

    // Two accounts sharing the saved owner bits would be ambiguous on resume.
    [HarmonyPrefix, HarmonyPatch(typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage")]
    private static bool ValidateJoin(StartRunLobby __instance, ulong __1)
    {
        if (__instance != _start || __instance.NetService is not INetHostGameService host) return true;
        if (!IsSeat(__1) && !__instance.Players.Any(p => !IsSeat(p.id) && p.id != __1 &&
            (p.id & OwnerMask) == (__1 & OwnerMask))) return true;
        host.DisconnectClient(__1, NetError.InvalidJoin, false);
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage")]
    private static void AdvertiseLimit(StartRunLobby __instance, ulong __1)
    {
        if (__instance != _start || __instance.NetService is not INetHostGameService host ||
            !__instance.Players.Any(p => p.id == __1)) return;
        int limit = Limit(__instance);
        if (limit < ExpansionWire.MaxParty)
            host.SendMessage(new SeatEditMessage { Index = byte.MaxValue, Count = (byte)limit }, __1);
    }

    // Vanilla checks whether all remaining players are ready as soon as a human
    // leaves. Remove their seats first, before the roster can be committed.
    [HarmonyPrefix, HarmonyPatch(typeof(StartRunLobby), "OnDisconnectedFromClientAsHost")]
    private static void Disconnect(StartRunLobby __instance, ulong __0)
    {
        if (__instance != _start || Beginning(__instance) || __instance.NetService is not NetHostGameService host ||
            !__instance.Players.Any(p => p.id == __0)) return;
        Resize(__instance, host, __0, 0);
    }

    public static string SetCount(int count)
    {
        if (!Editable || _start is not { } lobby) return "请在联机选角时调整自己的席位";
        if (count < 0 || count > Capacity) return $"当前可添加 0–{Capacity} 名 Agent";
        Requested = count;
        if (lobby.NetService is NetHostGameService host)
        {
            Resize(lobby, host, host.NetId, count);
            return $"我的 Agent {MyCount} 名，房间共 {Count} 名";
        }
        lobby.NetService.SendMessage(new SeatEditMessage { Count = (byte)count });
        return $"已请求将我的 Agent 调整为 {count} 名";
    }

    public static string SetCharacter(int slot, string id)
    {
        if (!Editable || _start is not { } lobby || !Owns(slot)) return "只能选择自己添加的 Agent 的角色";
        var character = _available.FirstOrDefault(c => string.Equals(c.Id.Entry, id, StringComparison.OrdinalIgnoreCase));
        if (character == null) return "此角色尚未解锁";
        if (lobby.NetService.Type == NetGameType.Host)
            SendAs(Id(slot), new LobbyPlayerChangedCharacterMessage { character = character });
        else
            lobby.NetService.SendMessage(new SeatEditMessage { Index = (byte)LocalIndex(slot), Character = character });
        return $"{Crew.Name(slot)} · {character.Title.GetFormattedText()}";
    }

    private static void Receive(SeatEditMessage request, ulong sender)
    {
        if (_start is not { } lobby || !lobby.NetService.IsConnected || Beginning(lobby)) return;
        if (lobby.NetService is INetClientGameService client)
        {
            if (sender == client.NetClient?.HostNetId && request.Index == byte.MaxValue && request.Count != 0)
                _clientLimit = request.Count;
            return;
        }
        if (lobby.NetService is not NetHostGameService host || request.Peer != sender || sender == host.NetId ||
            IsSeat(sender) || !host.ConnectedPeers.Any(p => p.peerId == sender && p.readyForBroadcasting) ||
            !lobby.Players.Any(p => p.id == sender && !p.isReady)) return;

        if (request.Index == 0)
        {
            // Joining/leaving runs vanilla message handlers too. Do not re-enter
            // their dispatch loop while it still owns a shared callback list.
            Dispatch(() => Resize(lobby, host, sender, request.Count));
        }
        else if (request.Index < byte.MaxValue && request.Character is { } character)
        {
            var id = Seat(sender, request.Index);
            if (!lobby.Players.Any(p => p.id == id)) return;
            var creator = lobby.Players.Find(p => p.id == sender);
            if (UnlockState.FromSerializable(creator.unlockState).Characters.Contains(character))
                SendAs(id, new LobbyPlayerChangedCharacterMessage { character = character });
        }
    }

    private static void Resize(StartRunLobby lobby, NetHostGameService host, ulong owner, int count)
    {
        if (_start != lobby || Beginning(lobby)) return;
        var mine = lobby.Players.Where(p => BelongsTo(p.id, owner)).OrderBy(p => p.id).ToArray();
        if (mine.Length == count || count > Limit(lobby) - lobby.Players.Count + mine.Length) return;
        foreach (var player in mine.Skip(count))
            Announce(host, new PlayerLeftMessage(player.id));

        if (_expanded && lobby.Players.Count <= 4 && !lobby.Players.Any(p => IsSeat(p.id)))
        {
            MaxPlayers(lobby) = 4;
            _expanded = false;
        }
        if (mine.Length >= count) return;

        // Copy the creator's unlocks and ascension into a separate vanilla player.
        var template = lobby.Players.Find(p => p.id == owner);
        var characters = UnlockState.FromSerializable(template.unlockState).Characters.ToArray();
        if (characters.Length == 0) return;
        if (MaxPlayers(lobby) == 4)
        {
            MaxPlayers(lobby) = ExpansionWire.MaxParty;
            _expanded = true;
        }
        var indices = mine.Select(p => (byte)p.id).ToHashSet();
        int index = 0;
        for (var i = mine.Length; i < count; i++)
        {
            do index++; while (indices.Contains((byte)index));
            if (TryAddPlayerInFirstAvailableSlot(lobby, template.unlockState, template.maxStandardAscension,
                template.maxBlitzAscension, true, Seat(owner, index)) is not { } bot) break;
            // Vanilla allocates and appends before announcing. Let its join handler
            // insert the finalized player once on every machine, including the host.
            lobby.Players.RemoveAt(lobby.Players.Count - 1);
            bot.character = characters.FirstOrDefault(c => lobby.Players.All(p => p.character != c))
                ?? characters[(index - 1) % characters.Length];
            bot.isReady = true;
            Announce(host, new PlayerJoinedMessage { lobbyPlayer = bot });
        }
    }

    private static void Announce(NetHostGameService host, INetMessage message)
    {
        host.SendMessage(message);
        Bus(host).SendMessageToAllHandlers(message, host.NetId);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw))]
    private static bool Name(ulong playerId, ref string __result)
    {
        if (!IsSeat(playerId)) return true;
        __result = DisplayName(playerId);
        return false;
    }

    private static string DisplayName(ulong id) => Slot(id) is > 0 and var slot ? Crew.Name(slot) : "Agent";

    [HarmonyPostfix, HarmonyPatch(typeof(NRemoteLobbyPlayer), nameof(NRemoteLobbyPlayer._Ready))]
    private static void TrackLobbyName(NRemoteLobbyPlayer __instance) => __instance.AddToGroup("SpireCrewLobby");

    public static void RefreshName(ulong id)
    {
        if (_start!=null && Godot.Engine.GetMainLoop() is Godot.SceneTree tree)
            foreach(var row in tree.GetNodesInGroup("SpireCrewLobby").OfType<NRemoteLobbyPlayer>())
                if (row.PlayerId==id) row.GetNode<MegaLabel>("%NameplateLabel").SetTextAutoSize(DisplayName(id));
        if (MegaCrit.Sts2.Core.Nodes.NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is {} team)
            foreach(var row in team.GetChildren().OfType<NMultiplayerPlayerState>())
                if (row.Player?.NetId==id) row.GetNode<MegaLabel>("%NameplateLabel").SetTextAutoSize(DisplayName(id));
    }

    // The stock nameplate reads GetPlayerNameRaw only once, in _Ready.
    [HarmonyPostfix, HarmonyPatch(typeof(NRemoteLobbyPlayerContainer), nameof(NRemoteLobbyPlayerContainer.OnPlayerDisconnected))]
    private static void RefreshNames(StartRunLobbyPlayer __0, List<NRemoteLobbyPlayer> ____nodes)
    {
        if (!IsSeat(__0.id)) return;
        foreach (var node in ____nodes)
            if (IsSeat(node.PlayerId) && node.IsNodeReady())
                node.GetNode<MegaLabel>("%NameplateLabel").SetTextAutoSize(DisplayName(node.PlayerId));
    }

    // The game sends direct join notifications to everyone in a lobby, including
    // a previous participant when a human joins late. Bots have no transport.
    [HarmonyPrefix, HarmonyPatch(typeof(SteamHost), nameof(SteamHost.SendMessageToClient))]
    private static bool SteamRecipient(ulong peerId) => !IsSeat(peerId);

    [HarmonyPrefix, HarmonyPatch(typeof(ENetHost), nameof(ENetHost.SendMessageToClient))]
    private static bool LanRecipient(ulong peerId) => !IsSeat(peerId);

    [HarmonyPostfix, HarmonyPatch(typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.StartSync))]
    private static void SyncBots(CombatStateSynchronizer __instance, RunState ____runState,
        INetGameService ____netService, RunLobby? ____runLobby)
    {
        if (__instance.IsDisabled || ____netService.Type != NetGameType.Host || ____runLobby == null) return;
        foreach (var player in ____runState.Players)
        {
            if (IsSeat(player.NetId) && ____runLobby.PlayerIds.Contains(player.NetId))
                SendAs(player.NetId, new SyncPlayerDataMessage { player = player.ToSerializable() });
        }
    }

    // NetMessageBus iterates a reusable list. If a handler requests a nested
    // choice, finish its dispatch before entering the same bus again.
    private static readonly Queue<Action> Pending = new();
    private static int _dispatchDepth;
    private static bool _draining;

    [HarmonyPrefix, HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.SendMessageToAllHandlers))]
    private static void EnterDispatch() => _dispatchDepth++;

    [HarmonyFinalizer, HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.SendMessageToAllHandlers))]
    private static void LeaveDispatch()
    {
        if (--_dispatchDepth == 0 && Pending.Count != 0) Drain();
    }

    public static void SendAs(ulong id, INetMessage message)
    {
        if (!IsSeat(id)) return;
        if (Host is { IsConnected: true } host)
            Dispatch(() => Publish(host, id, message));
        else if (RunManager.Instance.DebugOnlyGetState()?.GetPlayer(id) != null &&
            RunManager.Instance.NetService is INetClientGameService && SeatControl.Drives(Slot(id)))
            Forward?.Invoke(id, message);
    }

    private static void Publish(NetHostGameService host, ulong id, INetMessage message)
    {
        if (host != Host || host.NetHost is not { IsConnected: true }) return;
        if (message.ShouldBroadcast) BroadcastMessage(host, message, id, message.Mode.ToChannelId(), id);
        Bus(host).SendMessageToAllHandlers(message, id);
    }

    private static void Dispatch(Action action)
    {
        Pending.Enqueue(action);
        if (_dispatchDepth == 0) Drain();
    }

    private static void Drain()
    {
        if (_draining) return;
        _draining = true;
        try
        {
            while (Pending.TryDequeue(out var request)) request();
        }
        finally
        {
            _draining = false;
        }
    }
}
