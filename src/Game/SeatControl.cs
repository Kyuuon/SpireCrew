using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal enum ControlOp : byte { Grant, Take, Approve, Decline, Return, Pause, Resume }

// Clients request a change. Only the host publishes a change to the room.
// This never carries credentials, model settings or the owner's session ID.
internal struct SeatControlMessage : INetMessage
{
    public ulong Seat, User;
    public ControlOp Op;
    public bool Paused;
    internal ulong? Peer;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Seat);
        writer.WriteULong(User);
        writer.WriteByte((byte)Op);
        writer.WriteByte(Paused ? (byte)1 : (byte)0);
    }

    public void Deserialize(PacketReader reader)
    {
        this = default;
        if (reader.Buffer.Length - (reader.BitPosition + 7) / 8 < 18) return;
        Peer = SeatPeer.Current;
        Seat = reader.ReadULong();
        User = reader.ReadULong();
        Op = (ControlOp)reader.ReadByte();
        Paused = reader.ReadByte() == 1;
    }
}

internal static class SeatControl
{
    private readonly record struct State(ulong Granted, ulong Driver, bool Paused);
    private static readonly Dictionary<ulong, State> Seats = [];
    private static readonly Queue<(SeatControlMessage Message, ulong Sender)> Inbox = new();
    private static readonly Dictionary<ulong, long> Surrendered = [];
    private static INetGameService? net;
    private static RunState? run;
    private static ulong requested;
    private static long deadline;

    public static ulong[] Teammates => run?.Players.Select(p=>p.NetId)
        .Where(id=>id!=net?.NetId && !LocalPlayers.IsSeat(id)).ToArray() ?? [];
    public static ulong Granted(int slot) => Seats.GetValueOrDefault(LocalPlayers.Id(slot)).Granted;
    public static ulong Driver(int slot) => Seats.GetValueOrDefault(LocalPlayers.Id(slot)).Driver;
    public static bool IsPaused(int slot) => LocalPlayers.Owns(slot)
        ? Crew.Paused(slot) : Seats.GetValueOrDefault(LocalPlayers.Id(slot)).Paused;
    public static bool CanControl(int slot) => LocalPlayers.Owns(slot) ||
        (Granted(slot) is > 0 and var user && user == net?.NetId);
    public static bool CanControl(int slot, ulong human) => LocalPlayers.BelongsTo(LocalPlayers.Id(slot), human) ||
        (human != 0 && Granted(slot) == human);

    // The original owner remains the only machine allowed to issue model calls.
    // Gameplay input can come from exactly one machine, including during transfer.
    public static bool Drives(int slot)
    {
        if (slot <= 0 || QuickReload.Loading) return false;
        ulong id = LocalPlayers.Id(slot);
        ulong driver = Seats.GetValueOrDefault(id).Driver;
        if (driver != 0) return driver == net?.NetId && Manual.Controls(id);
        return LocalPlayers.Owns(slot) && !Surrendered.ContainsKey(id);
    }

    internal static bool Sends(ulong id, ulong sender) => Seats.GetValueOrDefault(id).Driver is > 0 and var driver
        ? driver == sender : LocalPlayers.BelongsTo(id, sender);

    internal static void Bind(INetGameService? service, RunState? state)
    {
        net?.UnregisterMessageHandler<SeatControlMessage>(Receive);
        run = state;
        net = service;
        Seats.Clear();
        Surrendered.Clear();
        Inbox.Clear();
        requested = 0;
        net?.RegisterMessageHandler<SeatControlMessage>(Receive);
        CrewPanel.Changed();
    }

    private static bool Hold(ulong seat) => run?.GetPlayer(seat) is not {} player ||
        RunManager.Instance.IsChangingRooms || RoomBots.LocalMinigame(player);

    public static bool Grant(int slot, ulong peer)
    {
        var id = LocalPlayers.Id(slot);
        if (!LocalPlayers.Owns(slot) || Granted(slot) == peer ||
            (peer != 0 && (LocalPlayers.IsSeat(peer) || peer == net?.NetId || run?.GetPlayer(peer) == null))) return false;
        if (Driver(slot) != 0 && Hold(id)) return Blocked();
        return Send(ControlOp.Grant, id, peer, Crew.Paused(slot));
    }

    public static void Pause(int slot, bool pause)
    {
        if (!CanControl(slot) || Driver(slot) != 0 || Manual.Slot == slot || QuickReload.Loading) return;
        if (LocalPlayers.Owns(slot)) Crew.Pause(slot, pause);
        Send(pause ? ControlOp.Pause : ControlOp.Resume, LocalPlayers.Id(slot));
    }

    private static bool Blocked()
    {
        CrewPanel.Toast("请在房间切换或水晶球小游戏结束后交接");
        return false;
    }

    internal static bool Request(int slot)
    {
        if (requested != 0 || Granted(slot) != net?.NetId || Driver(slot) != 0) return false;
        var id = LocalPlayers.Id(slot);
        if (Hold(id)) return Blocked();
        if (!Send(ControlOp.Take, id)) return false;
        requested = id;
        deadline = Environment.TickCount64 + 8000;
        return true;
    }

    internal static bool Return(int slot)
    {
        var id = LocalPlayers.Id(slot);
        if (Driver(slot) != net?.NetId) return false;
        if (Hold(id)) return Blocked();
        return Send(ControlOp.Return, id);
    }

    private static bool Send(ControlOp op, ulong id, ulong user = 0, bool paused = false)
    {
        if (QuickReload.Loading || net is not { IsConnected: true } || run?.GetPlayer(id) == null) return false;
        var msg = new SeatControlMessage { Op = op, Seat = id, User = user, Paused = paused };
        if (net is INetHostGameService) Inbox.Enqueue((msg, net.NetId));
        else net.SendMessage(msg);
        return true;
    }

    private static bool Online(INetHostGameService host, ulong user) => !LocalPlayers.IsSeat(user) &&
        (user == host.NetId || host.ConnectedPeers.Any(p => p.peerId == user && p.readyForBroadcasting));

    private static void Receive(SeatControlMessage msg, ulong sender)
    {
        if (!LocalPlayers.IsSeat(msg.Seat) || run?.GetPlayer(msg.Seat) == null) return;
        if (net is INetHostGameService host)
        {
            if (msg.Peer != sender || sender == host.NetId || !Online(host, sender)) return;
        }
        else if (net is not INetClientGameService client || sender != client.NetClient?.HostNetId) return;
        Inbox.Enqueue((msg, sender));
    }

    internal static void Tick()
    {
        if (run == null || net == null) return;
        long now = Environment.TickCount64;
        if (requested != 0 && now > deadline)
        {
            requested = 0;
            CrewPanel.Toast("接管请求超时，席位仍由创建者控制");
        }
        if (Surrendered.Count != 0)
            foreach (var (id, until) in Surrendered)
                if (now > until) Surrendered.Remove(id);

        if (net is INetHostGameService host)
            foreach (var (id, state) in Seats.ToArray())
                if (state.Granted != 0 && !Online(host, state.Granted))
                    Publish(host, new() { Op = ControlOp.Grant, Seat = id });

        while (Inbox.TryDequeue(out var item))
        {
            if (net is INetHostGameService server) Validate(server, item.Message, item.Sender);
            else Apply(item.Message);
        }
    }

    private static void Validate(INetHostGameService host, SeatControlMessage msg, ulong sender)
    {
        if (run == null || !Online(host, sender) || run.GetPlayer(sender) == null || run.GetPlayer(msg.Seat) == null) return;
        bool owner = LocalPlayers.BelongsTo(msg.Seat, sender);
        var state = Seats.GetValueOrDefault(msg.Seat);
        switch (msg.Op)
        {
            case ControlOp.Grant:
                if (!owner || (state.Driver != 0 && Hold(msg.Seat)) ||
                    msg.User != 0 && (!Online(host, msg.User) || run.GetPlayer(msg.User) == null || sender == msg.User)) return;
                break;
            case ControlOp.Take:
                if (sender != state.Granted || state.Driver != 0) return;
                msg.User = sender;
                if (Hold(msg.Seat)) msg.Op = ControlOp.Decline;
                break;
            case ControlOp.Approve:
            case ControlOp.Decline:
                if (!owner || msg.User != state.Granted || state.Driver != 0 || msg.User == 0) return;
                if (Hold(msg.Seat) || Seats.Values.Any(s => s.Driver == msg.User)) msg.Op = ControlOp.Decline;
                break;
            case ControlOp.Return:
                if (state.Driver == 0 || state.Driver != sender) return;
                break;
            case ControlOp.Pause:
            case ControlOp.Resume:
                if (state.Driver != 0 || (!owner && state.Granted != sender)) return;
                msg.User = sender;
                break;
            default:
                return;
        }
        Publish(host, msg);
    }

    private static void Publish(INetHostGameService host, SeatControlMessage msg)
    {
        foreach (var peer in host.ConnectedPeers)
            if (peer.readyForBroadcasting) host.SendMessage(msg, peer.peerId);
        Apply(msg);
    }

    private static void Apply(SeatControlMessage msg)
    {
        int slot = LocalPlayers.Slot(msg.Seat);
        if (net == null || slot == 0 || run?.GetPlayer(msg.Seat) is not {} player) return;
        var current = Seats.GetValueOrDefault(msg.Seat);
        bool owner = LocalPlayers.Owns(slot);
        switch (msg.Op)
        {
            case ControlOp.Take:
                // Owner stops sending *before* approving. Its older reliable
                // actions reach the host ahead of this approval.
                if (!owner) return;
                if (Manual.Controls(msg.Seat) || current.Granted != msg.User || Hold(msg.Seat))
                {
                    Send(ControlOp.Decline, msg.Seat, msg.User);
                    return;
                }
                var seat = Crew.Get(slot);
                seat.Chat?.Cancel();
                seat.StopDecision();
                seat.ReleaseInput();
                CombatBots.HandOff(player);
                RoomBots.Handoff(player);
                Surrendered[msg.Seat] = Environment.TickCount64 + 8000;
                Send(ControlOp.Approve, msg.Seat, msg.User);
                return;
            case ControlOp.Decline:
                Surrendered.Remove(msg.Seat);
                if (msg.User == net.NetId && msg.Seat == requested)
                {
                    requested = 0;
                    CrewPanel.Toast("队友正在操作或房间正在切换，暂时无法交接");
                }
                return;
            case ControlOp.Grant:
                Seats[msg.Seat] = new(msg.User, 0, msg.Paused);
                Surrendered.Remove(msg.Seat);
                break;
            case ControlOp.Approve:
                Surrendered.Remove(msg.Seat);
                Seats[msg.Seat] = current with { Driver = msg.User, Paused = false };
                if (owner) Crew.Record(slot, "队友已接管，暂停自主决策");
                if (msg.User == net.NetId)
                {
                    bool wanted = requested == msg.Seat && Manual.Slot == 0;
                    requested = 0;
                    try { if (wanted && Manual.Apply(slot)) break; }
                    catch (Exception e) { SpireCrewMod.Warn("接管队友", e); }
                    Send(ControlOp.Return, msg.Seat);
                }
                break;
            case ControlOp.Return:
                Seats[msg.Seat] = current with { Driver = 0, Paused = false };
                break;
            case ControlOp.Pause:
            case ControlOp.Resume:
                bool pause = msg.Op == ControlOp.Pause;
                Seats[msg.Seat] = current with { Paused = pause };
                // A granted player's /go also wakes a seat that chose to wait.
                // The owner's local command was already applied before sending.
                if (owner && (Crew.Paused(slot) != pause || !pause && msg.User != net.NetId))
                    Crew.Pause(slot, pause);
                break;
        }
        if (current.Driver != 0 && Driver(slot) == 0)
        {
            if (current.Driver == net.NetId && Manual.Controls(msg.Seat)) Manual.Apply(0);
            if (owner)
            {
                Crew.Pause(slot, false);
                Crew.Record(slot, "队友已交还控制，按现在的局面继续");
            }
        }
        CrewPanel.Changed();
    }
}
