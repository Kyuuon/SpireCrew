using HarmonyLib;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;
using MegaCrit.Sts2.Core.Unlocks;
using SpireCrew;

// Test the installed game's managed assemblies without loading Godot, Steam or a profile.
var harmony = new Harmony("SpireCrew.Tests.LobbyWire");
harmony.Patch(AccessTools.Method(typeof(Godot.OS), nameof(Godot.OS.GetCmdlineArgs)), prefix: new HarmonyMethod(typeof(Headless), nameof(Headless.Args)));
harmony.Patch(AccessTools.Method(typeof(Godot.OS), nameof(Godot.OS.HasFeature)), prefix: new HarmonyMethod(typeof(Headless), nameof(Headless.Feature)));
harmony.Patch(AccessTools.Method(typeof(ConsoleLogPrinter), nameof(ConsoleLogPrinter.Print)), prefix: new HarmonyMethod(typeof(Headless), nameof(Headless.Print)));
harmony.Patch(AccessTools.Method(typeof(LocString), nameof(LocString.GetFormattedText)), prefix: new HarmonyMethod(typeof(Headless), nameof(Headless.Label)));
TestMode.IsOn = true;
AccessTools.Property(typeof(ModManager), nameof(ModManager.State)).SetValue(null, ModManagerState.Skipped);
ModelDb.Init([typeof(Ironclad), typeof(Silent), typeof(Defect), typeof(Regent), typeof(Necrobinder), typeof(Fool), typeof(StrikeIronclad)]);
AccessTools.Field(typeof(ModelDb), "_allEncounters").SetValue(null, Array.Empty<EncounterModel>());
AssemblyInfo.Init();
ModelIdSerializationCache.Init();
ModelDb.InitIds();
MessageTypes.Initialize();
// This test process has no mod loader. Add the seat request to the same
// type cache the game builds from installed mods before connecting peers.
var cacheField = AccessTools.Field(typeof(MessageTypes), "_cache");
var msgTypes = (List<Type>)AccessTools.Field(cacheField.FieldType, "_idToType").GetValue(cacheField.GetValue(null))!;
cacheField.SetValue(null, Activator.CreateInstance(cacheField.FieldType, new List<Type>(msgTypes) { typeof(SeatEditMessage) }));
ActionTypes.Initialize();

static void Check(bool ok, string note)
{
    if (!ok) throw new InvalidOperationException(note);
}

static byte[] Encode<T>(T value) where T : IPacketSerializable
{
    var w = new PacketWriter { WarnOnGrow = false };
    w.Write(value);
    return w.Buffer[..w.BytePosition];
}

static T RoundTrip<T>(T value) where T : IPacketSerializable, new()
{
    var reader = new PacketReader();
    reader.Reset(Encode(value));
    return reader.Read<T>();
}

static CombatReplay Replay(int n, uint target) => new()
{
    version = "test", gitCommit = "test",
    serializableRun = new SerializableRun
    {
        SerializableRng = new() { Seed = "CREW" }, SerializableOdds = new(), SerializableSharedRelicGrabBag = new(),
        Players = Enumerable.Range(1, n).Select(i => new SerializablePlayer
        {
            CharacterId = ModelDb.GetId<Ironclad>(), NetId = (ulong)i, Rng = new(), Odds = new(),
            ExtraFields = new(), RelicGrabBag = new(), UnlockState = new()
        }).ToList()
    },
    events = [
        new() { eventType = CombatReplayEventType.GameAction, playerId = 1, action = new NetPlayCardAction { card = NetCombatCard.ForTesting(3), modelId = ModelDb.GetId<StrikeIronclad>(), targetId = target } },
        new() { eventType = CombatReplayEventType.GameAction, playerId = 1, action = new NetUsePotionAction { targetId = target, potionIndex = 2 } },
        new() { eventType = CombatReplayEventType.GameAction, playerId = 1, action = new NetPickRelicAction { relicIndex = 2, roundIndex = 1 } }
    ]
};

var vanilla = Enumerable.Range(1, 4).ToDictionary(i => i, i => Encode(Replay(i, 63)));
harmony.PatchAll(typeof(LocalPlayers).Assembly);
foreach (var (size, bytes) in vanilla)
    Check(Encode(Replay(size, 63)).SequenceEqual(bytes), $"Vanilla replay changed for {size} players");
foreach (int size in new[] { 1, 2, 3, 4, 5, 8, 20 })
{
    uint id = size <= 4 ? 63u : 65537u;
    var replay = RoundTrip(Replay(size, id));
    Check(((NetPlayCardAction)replay.events[0].action!).targetId == id &&
        ((NetUsePotionAction)replay.events[1].action!).targetId == id, "Lost replay target");
}
Check(RoundTrip(new NetPickRelicAction { relicIndex = 509, roundIndex = 2 }).relicIndex == 509, "Lost Blitz index");
Console.WriteLine("PASS 1–4 player vanilla replay bytes, expanded replay targets and Blitz indices");

var host = new NetHostGameService(default);
var client = new NetClientGameService(default);
client.Initialize(new ClientTransport(client, host), PlatformType.None);
var transport = new Transport(host, client);
await host.StartTestHost(transport, 4);
var listener = new Listener();
var lobby = new StartRunLobby(GameMode.Standard, false, host, listener, 4);
lobby.AddLocalHostPlayerInternal(new SerializableUnlockState { NumberOfRuns = 5 }, 7, 3);
Check(LocalPlayers.Hosting && LocalPlayers.LocalSession && LocalPlayers.Editable && LocalPlayers.Capacity == 254, "Lobby capacity");
foreach (int n in new[] { 1, 2, 4, 6, 3, 9, 0, 17, 254, 0 })
{
    LocalPlayers.SetCount(n);
    Check(LocalPlayers.Count == n && LocalPlayers.MyCount == n && LocalPlayers.Requested == n &&
        listener.Occupied.Count == n + 1, $"Agent count {n}");
    var begin = RoundTrip(new LobbyBeginRunMessage { playersInLobby = lobby.Players, seed = "CREW", act1 = "random", modifiers = [] });
    var join = RoundTrip(new ClientLobbyJoinResponseMessage { playersInLobby = lobby.Players, modifiers = [], ascension = 7 });
    Check(begin.seed == "CREW" && join.ascension == 7, "Damaged packet tail");
    foreach (var roster in new[] { begin.playersInLobby!, join.playersInLobby! })
    {
        Check(roster.Count == n + 1 && roster.Select(p => p.slotId).Distinct().Count() == n + 1, "Slot collision");
        Check(!roster.Skip(1).Where((p, i) => LocalPlayers.Slot(p.id) != i + 1 || !p.isReady ||
            p.unlockState.NumberOfRuns != 5 || p.maxStandardAscension != 7).Any(), "Player data lost");
    }
}
// Start after the platform handshake. Exercise the game's join, replication
// and leave handlers through a pair of in-memory transports.
var remote = new StartRunLobby(GameMode.Standard, false, client, new Listener(), -1);
Headless.Host = lobby;
client.RegisterMessageHandler<InitialGameInfoMessage>((_, _) => { });
client.RegisterMessageHandler<ClientLobbyJoinResponseMessage>((msg, _) => remote.InitializeFromMessage(msg));
client.HandshakeSucceeded(1, default);
host.HandshakeSucceeded(42, default);
client.SendMessage(new ClientLobbyJoinRequestMessage {
    unlockState = new() { NumberOfRuns = 4, UnlockedEpochs = [EpochModel.GetId<Silent1Epoch>()] }, maxStandardAscension = 4
});
Check(remote.LocalPlayer.id == 42 && LocalPlayers.Capacity == 253 && LocalPlayers.CurrentLobby == remote &&
    !LocalPlayers.Hosting && LocalPlayers.Editable && LocalPlayers.LocalSession, "Client join");
Headless.Use(lobby);
foreach (int n in new[] { 3, 9, 5 })
{
    LocalPlayers.SetCount(n);
    Check(remote.Players.Select(p => p.id).SequenceEqual(lobby.Players.Select(p => p.id)), "Remote roster drift");
}
ulong first = lobby.Players[2].id;
Check(PlatformUtil.GetPlayerNameRaw(PlatformType.None, first) == "Agent 1", "Agent display name");
Check(LocalPlayers.Owns(1) && LocalPlayers.Id(1) == first && !LocalPlayers.BelongsTo(first, 42), "Owner identity");
Headless.Use(remote);
Check(!LocalPlayers.Owns(1) && LocalPlayers.MyCount == 0 && LocalPlayers.Capacity == 248 && LocalPlayers.Requested == 0, "Client capacity");
LocalPlayers.SetCount(2);
Check(LocalPlayers.MyCount == 2 && LocalPlayers.Count == 7 && LocalPlayers.Requested == 2 && LocalPlayers.Owns(6), "Client roster");
ulong theirs = LocalPlayers.Id(6);
Check(LocalPlayers.LocalIndex(6) == 1 && LocalPlayers.BelongsTo(theirs, 42) &&
    lobby.Players.Find(p => p.id == theirs).unlockState.NumberOfRuns == 4, "Client unlocks/identity");
Check(remote.Players.Select(p => p.id).SequenceEqual(lobby.Players.Select(p => p.id)), "Client add not replicated");
LocalPlayers.SetCount(249);
Check(LocalPlayers.Requested == 2 && LocalPlayers.MyCount == 2, "Oversized request");
var previous = LocalPlayers.Character(1);
LocalPlayers.SetCharacter(1, LocalPlayers.Characters.First(c => c != previous));
Check(LocalPlayers.Character(1) == previous, "Changing another creator's seat");
int forwarded = 0;
LocalPlayers.Forward = (_, _) => forwarded++;
LocalPlayers.SendAs(theirs, new LobbyPlayerSetReadyMessage { ready = false });
Check(forwarded == 0 && remote.Players.Find(p => p.id == theirs).isReady, "Forwarded a lobby message");
client.SendMessage(new PlayerLeftMessage(first));
Check(LocalPlayers.Id(1) == first && lobby.Players.Any(p => p.id == first), "A client removed a host seat directly");
var bus = (NetMessageBus)AccessTools.Field(typeof(NetClientGameService), "_messageBus").GetValue(client)!;
var forged = bus.SerializeMessage(first, new LobbyPlayerSetReadyMessage { ready = false }, out var length);
host.OnPacketReceived(42, forged[..length], NetTransferMode.Reliable, 0);
Check(lobby.Players.Find(p => p.id == first).isReady && SeatPeer.Current == null, "Forged logical sender");
remote.SetReady(true);
client.SendMessage(new SeatEditMessage { Count = 3 });
Check(!LocalPlayers.Editable && LocalPlayers.MyCount == 2, "Accepted a request after ready");
remote.SetReady(false);
Headless.Use(lobby);
Check(LocalPlayers.MyCount == 5 && LocalPlayers.Requested == 5 && LocalPlayers.Capacity == 251, "Host ownership drift");
LocalPlayers.SetCount(2);
Check(LocalPlayers.Id(3) == theirs && LocalPlayers.Slot(theirs) == 3 && LocalPlayers.LocalIndex(3) == 1, "Renumbering");
Headless.Use(remote);
var character = LocalPlayers.Characters.First(c => c != LocalPlayers.Character(3));
LocalPlayers.SetCharacter(3, character);
Check(LocalPlayers.Character(3) == character && lobby.Players.Find(p => p.id == theirs).character.Id.Entry == character,
    "Client character was not applied to its own seat");
LocalPlayers.SetCount(1);
Check(LocalPlayers.MyCount == 1 && LocalPlayers.Id(3) == theirs && !LocalPlayers.Owns(2), "Client reduction");
Headless.Use(lobby);
LocalPlayers.SetCount(5);
Check(LocalPlayers.Id(3) == theirs && LocalPlayers.LocalIndex(4) == 3 &&
    remote.Players.Select(p => p.id).SequenceEqual(lobby.Players.Select(p => p.id)), "Interleaved additions");
var beforeLeave = Replay(lobby.Players.Count, 0).serializableRun;
for (var i = 0; i < lobby.Players.Count; i++)
{
    beforeLeave.Players[i].NetId = lobby.Players[i].id;
    beforeLeave.Players[i].CharacterId = lobby.Players[i].character.Id;
}
LocalPlayers.SendAs(first, new LobbyPlayerSetReadyMessage { ready = false });
Check(!lobby.Players[2].isReady && !remote.Players[2].isReady && remote.Players.Skip(3).All(p => p.isReady),
    "Local handler / remote sender mismatch");
host.OnPeerDisconnected(42, new NetErrorInfo(NetError.Quit, false));
Check(lobby.Players.Count == 6 && LocalPlayers.Count == 5, "Client disconnect");
var saved = new SerializableRun { Players = lobby.Players.Select(p => new SerializablePlayer { NetId = p.id, CharacterId = p.character.Id }).ToList() };
lobby.CleanUp(false);
remote.CleanUp(false);
var load = new LoadRunLobby(host, listener, saved);
load.AddLocalHostPlayer();
Check(!LocalPlayers.Editable && load.PlayerCount == 6 && load.Players.Skip(1).All(p => p.isReady), "Resume seats");
load.CleanUp(false);
var disputed = new SerializableRun { Players = [..saved.Players, new() { NetId = (1UL << 48) | 1 }] };
var conflict = new LoadRunLobby(host, listener, disputed);
conflict.AddLocalHostPlayer();
Check(!LocalPlayers.HasLocal && conflict.PlayerCount == 1, "Ambiguous saved creator was assigned control");
conflict.CleanUp(false);
var plain = new LoadRunLobby(host, listener, Replay(3, 0).serializableRun);
plain.AddLocalHostPlayer();
plain.Players[0] = new() { id = host.NetId, isReady = true };
plain.Players.Add(new() { id = 2, isReady = true });
Check(plain.IsAboutToBeginGame(), "Changed the vanilla partial-load prompt for a human-only save");
plain.CleanUp(false);

// Keep a third, independently connected client in the lobby during both joins.
var observer = new NetClientGameService(default);
observer.Initialize(new ClientTransport(observer, host, 77), PlatformType.None);
observer.HandshakeSucceeded(1, default);
transport.Observer = observer;
var extra = Replay(1, 0).serializableRun.Players[0];
extra.NetId = 77;
beforeLeave.Players.Add(extra);
var resumed = new LoadRunLobby(host, listener, beforeLeave);
resumed.AddLocalHostPlayer();
Check(LocalPlayers.Requested == 0 && LocalPlayers.Count == 6 && LocalPlayers.MyCount == 5 &&
    LocalPlayers.Id(3) == theirs && !LocalPlayers.Owns(3), "Lost creator on resume");
resumed.SetReady(true);
Check(!resumed.PlayerIds.Contains(theirs) && !resumed.IsAboutToBeginGame() && listener.Loads == 0 &&
    CrewPanel.Notice.Contains("真人玩家"), "Orphaned seats started the run");
LoadRunLobby? third = null;
observer.RegisterMessageHandler<InitialGameInfoMessage>((_, _) => { });
observer.RegisterMessageHandler<ClientLoadJoinResponseMessage>((response, _) =>
    third = new LoadRunLobby(observer, new Listener(), response));
host.HandshakeSucceeded(77, default);
observer.SendMessage(default(ClientLoadJoinRequestMessage));
var watching = third ?? throw new InvalidOperationException("Missing third client");
watching.SetReady(true);
Check(!watching.PlayerIds.Contains(theirs) && !watching.IsAboutToBeginGame(), "Observer saw orphaned seats");
LoadRunLobby? remoteResume = null;
client.RegisterMessageHandler<ClientLoadJoinResponseMessage>((response, _) =>
    remoteResume = new LoadRunLobby(client, new Listener(), response));
for (int attempt = 0; attempt < 2; attempt++)
{
    host.HandshakeSucceeded(42, default);
    client.SendMessage(default(ClientLoadJoinRequestMessage));
    var joined = remoteResume ?? throw new InvalidOperationException("No load join reply");
    Check(joined.PlayerIds.SequenceEqual(resumed.PlayerIds) && watching.PlayerIds.SequenceEqual(resumed.PlayerIds) &&
        watching.IsPlayerReady(theirs) && joined.IsPlayerReady(theirs) &&
        resumed.IsPlayerReady(theirs) && !resumed.IsPlayerReady(42), "Missing or premature ready after rejoin");
    Check(LocalPlayers.LocalSession && !LocalPlayers.Editable && LocalPlayers.Requested == 0 &&
        LocalPlayers.MyCount == 1 && LocalPlayers.Owns(3) && LocalPlayers.Id(3) == theirs, "Client resume");
    client.SendMessage(default(ClientLoadJoinRequestMessage));
    client.SendMessage(new PlayerReconnectedMessage { player = new() { id = 77, isReady = true } });
    client.SendMessage(default(LobbyBeginLoadedRunMessage));
    Check(resumed.PlayerCount == beforeLeave.Players.Count && listener.Loads == 0 &&
        !resumed.IsAboutToBeginGame(), "Duplicate or unauthorized lobby changes");
    if (attempt == 0)
    {
        host.OnPeerDisconnected(42, new NetErrorInfo(NetError.Quit, false));
        Check(watching.PlayerIds.SequenceEqual(resumed.PlayerIds) && listener.Loads == 0 &&
            !resumed.IsAboutToBeginGame() && !resumed.PlayerIds.Contains(theirs)
            && resumed.PlayerIds.Contains(first), "Detached creator left a connected agent");
    }
    else
    {
        joined.SetReady(true);
        Check(listener.Loads == 1 && resumed.IsAboutToBeginGame(), "Rejoined owner could not resume");
    }
    joined.CleanUp(false);
    remoteResume = null;
}
resumed.CleanUp(false);
watching.CleanUp(false);
host.SetBufferMessages(false);
client.SetBufferMessages(false);
observer.SetBufferMessages(false);
Console.WriteLine("PASS client seat ownership, add/remove, character, permissions, disconnect and resume");

// No engine startup: supply just the run roster required by the ownership checks.
var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
var players = beforeLeave.Players.Select(p => Headless.Player(p.NetId)).ToList();
AccessTools.Field(typeof(RunState), "_players").SetValue(run, players);
var connected = players.Select(p => new RunLobbyPlayer { id = p.NetId, isModded = true }).ToList();
var playing = new RunLobby(GameMode.Standard, host, listener, run, connected);
var observing = new RunLobby(GameMode.Standard, observer, listener, run, connected);
var left = new List<ulong>();
playing.RemotePlayerDisconnected += left.Add;
CrewPanel.Notice = "";
host.OnPeerDisconnected(42, new NetErrorInfo(NetError.Quit, false));
Check(playing.PlayerIds.SequenceEqual(observing.PlayerIds) && playing.PlayerIds.Contains(first) &&
    !playing.PlayerIds.Contains(theirs) && !playing.PlayerIds.Contains(42UL) && run.GetPlayer(theirs) != null &&
    left.Order().SequenceEqual(new ulong[] { 42, theirs }) && CrewPanel.Notice.Contains("读档"),
    "Run disconnect did not preserve saved seats, mirror live membership or notify the host");
host.HandshakeSucceeded(42, default);
client.SendMessage(default(ClientRejoinRequestMessage));
Check(transport.LastDisconnect == (42UL, NetError.RunInProgress) && !playing.PlayerIds.Contains(42UL) &&
    !host.ConnectedPeers.Any(peer => peer.peerId == 42 && peer.readyForBroadcasting),
    "Incomplete live rejoin made a peer appear online");
host.OnPeerDisconnected(42, new NetErrorInfo(NetError.RunInProgress, false));
playing.Dispose();
observing.Dispose();
var interrupted = new RunLobby(GameMode.Standard, host, listener, run, connected.Where(p => p.id != 42));
Check(!interrupted.PlayerIds.Contains(theirs) && interrupted.PlayerIds.Contains(first), "Disconnect during fade");
interrupted.Dispose();
Console.WriteLine("PASS live disconnection events and ownership-preserving reload through original network messages");
AccessTools.Property(typeof(RunManager), "State").SetValue(RunManager.Instance, run);
AccessTools.Property(typeof(RunManager), nameof(RunManager.NetService)).SetValue(RunManager.Instance, client);
Check(LocalPlayers.HasLocal && LocalPlayers.Owns(3) && LocalPlayers.Slot(42) == 0 && !LocalPlayers.Owns(0), "Run ownership");
LocalPlayers.SendAs(first, default(PlayerChoiceMessage));
LocalPlayers.SendAs(42, default(PlayerChoiceMessage));
LocalPlayers.SendAs(theirs, default(PlayerChoiceMessage));
Check(forwarded == 1, "Client forwarding did not preserve seat ownership");
players.Add(Headless.Player((1UL << 48) | 42));
Check(!LocalPlayers.HasLocal && !LocalPlayers.Owns(3), "Ambiguous creator");
LocalPlayers.SendAs(theirs, default(PlayerChoiceMessage));
Check(forwarded == 1, "Ambiguous creator forwarded a packet");
Console.WriteLine("PASS run forwarding, real player exclusion and owner collisions");
Console.WriteLine("PASS lobby roster through 254 agents, both roster packet types, sender ID and six-player resume");

// This harness never delegates a seat. The game-level peer tests exercise delegation.
static class SeatControl
{
    public static bool Drives(int slot) => LocalPlayers.Owns(slot);
}

static class Crew
{
    public static string Name(int slot) => $"Agent {slot}";
}

static class CrewPanel
{
    public static string Notice = "";
    public static void Toast(string message) => Notice = message;
}

static class Headless
{
    public static Player Player(ulong id)
    {
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        AccessTools.Field(typeof(Player), "<NetId>k__BackingField").SetValue(player, id);
        return player;
    }
    // All endpoints share a test process. Switch just the active local view
    // when dispatching a packet across the simulated transport.
    public static StartRunLobby? Host;
    private static readonly Dictionary<StartRunLobby,int> Requests = new();
    public static void Use(StartRunLobby view)
    {
        if (LocalPlayers.CurrentLobby is { } previous) Requests[previous] = LocalPlayers.Requested;
        AccessTools.Field(typeof(LocalPlayers), "_start").SetValue(null, view);
        AccessTools.Property(typeof(LocalPlayers), nameof(LocalPlayers.Requested)).SetValue(null, Requests.GetValueOrDefault(view));
        AccessTools.Field(typeof(LocalPlayers), "_available").SetValue(null,
            UnlockState.FromSerializable(view.LocalPlayer.unlockState).Characters.ToArray());
    }
    public static bool Args(ref string[] __result) { __result = ["--headless"]; return false; }
    public static bool Feature(ref bool __result) { __result = false; return false; }
    public static bool Label(ref string __result) { __result = "character"; return false; }
    public static bool Print(string text) { Console.WriteLine(text); return false; }
}

sealed class Transport(INetHostHandler handler, NetClientGameService client) : AbstractTestNetHost(handler)
{
    public NetClientGameService? Observer;
    public (ulong, NetError)? LastDisconnect;
    public override IEnumerable<ulong> ConnectedPeerIds => Observer == null ? [42] : [42, 77];
    public override bool IsConnected => true;
    public override ulong NetId => 1;
    public override Task<NetErrorInfo?> StartHost(int maxClients) => Task.FromResult<NetErrorInfo?>(null);
    public override void Update() { }
    public override void SetHostIsClosed(bool isClosed) { }
    public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        // Mirror the Steam/ENet recipient filters when the load lobby directly
        // addresses every existing player, including agents with no transport.
        if (LocalPlayers.IsSeat(peerId)) return;
        var peer = peerId switch { 42 => client, 77 => Observer, _ => null };
        if (peer == null) throw new InvalidOperationException("Sent to a non-peer");
        peer.OnPacketReceived(NetId, bytes[..length], mode, channel);
    }
    public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0) => throw new NotSupportedException();
    public override void DisconnectClient(ulong peerId, NetError reason, bool now = false, string? debugReason = null)
        => LastDisconnect = (peerId, reason);
    public override void StopHost(NetError reason, bool now = false) { }
    public override string? GetRawLobbyIdentifier() => null;
}

sealed class ClientTransport(INetClientHandler handler, NetHostGameService host, ulong id = 42) : NetClient(handler)
{
    public override bool IsConnected => true;
    public override ulong NetId => id;
    public override ulong HostNetId => 1;
    public override void Update() { }
    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        var original = LocalPlayers.CurrentLobby;
        if (original == Headless.Host || original == null)
        {
            host.OnPacketReceived(NetId, bytes[..length], mode, channel);
            return;
        }
        Headless.Use(Headless.Host!);
        try { host.OnPacketReceived(NetId, bytes[..length], mode, channel); }
        finally { Headless.Use(original); }
    }
    public override void DisconnectFromHost(NetError reason, bool now = false) { }
    public override string? GetRawLobbyIdentifier() => null;
}

sealed class Listener : IStartRunLobbyListener, ILoadRunLobbyListener, IRunLobbyListener
{
    public HashSet<ulong> Occupied = [];
    public void PlayerConnected(StartRunLobbyPlayer p) => Occupied.Add(p.id);
    public void RemotePlayerDisconnected(StartRunLobbyPlayer p) => Occupied.Remove(p.id);
    public void PlayerChanged(StartRunLobbyPlayer p) { }
    public void AscensionChanged() { }
    public void SeedChanged() { }
    public void ModifiersChanged() { }
    public void GameModeChanged() { }
    public void MaxAscensionChanged() { }
    public void BeginRun(string seed, List<ActModel> acts, IReadOnlyList<ModifierModel> modifiers) { }
    public void LocalPlayerDisconnected(NetErrorInfo info) { }
    public void PlayerConnected(LoadRunLobbyPlayer p) { }
    public void RemotePlayerDisconnected(ulong id) { }
    public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(true);
    public int Loads;
    public void BeginRun() => Loads++;
    public void RunAbandoned() => throw new InvalidOperationException("Abandoned run");
    public ClientRejoinResponseMessage GetRejoinMessage() => throw new NotSupportedException();
    public void PlayerReadyChanged(ulong id) { }
}
