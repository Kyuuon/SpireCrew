using System.Collections.Concurrent;
using System.IO.Pipes;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.TestSupport;

namespace SpireCrew;

// Only the transport is replaced. The game serializes both directions, negotiates
// its handshake, dispatches network messages and resolves multiplayer actions.
internal static class Wire
{
    public static readonly string Name = "SpireCrewPeer-" + OS.GetEnvironment("CREW_PIPE");
    private static readonly ConcurrentQueue<(NetTransferMode mode, int channel, byte[] bytes)> Incoming = new();
    public static int Tx, Rx;
    public static ulong DelayUntil;
    public static volatile Exception? Failure;
    private static PipeStream? transport;
    private static int phase, remotePhase;

    // An out-of-band marker on the test pipe, ordered after the game's previous
    // packets. Neither the lobby nor the Agent sees these as chat or game input.
    public static async Task Barrier(string reason)
    {
        int expected = ++phase;
        Send(transport!, BitConverter.GetBytes(expected), 4, NetTransferMode.Reliable, int.MinValue);
        var end = Time.GetTicksMsec() + 18000;
        while (remotePhase < expected && Time.GetTicksMsec() < end && Failure == null)
            await Task.Delay(30);
        if (remotePhase < expected) throw new TimeoutException($"Peer barrier {expected}: {reason}", Failure);
    }
    public static void Listen(PipeStream pipe)
    {
        transport = pipe;
        _ = Task.Run(async () =>
        {
            try
            {
                byte[] header = new byte[12];
                while (true)
                {
                    await pipe.ReadExactlyAsync(header);
                    int n = BitConverter.ToInt32(header);
                    if (n < 0 || n > 16 * 1024 * 1024) throw new IOException($"Bad packet of {n} bytes");
                    byte[] data = new byte[n];
                    await pipe.ReadExactlyAsync(data);
                    Incoming.Enqueue(((NetTransferMode)BitConverter.ToInt32(header, 4), BitConverter.ToInt32(header, 8), data));
                }
            }
            catch (Exception ex) { Failure = ex; }
        });
    }
    public static void Pump(INetHandler handler, ulong peer)
    {
        if (Time.GetTicksMsec() < DelayUntil) return;
        while (Incoming.TryDequeue(out var item))
        {
            Rx++;
            if (item.channel == int.MinValue)
            {
                remotePhase = BitConverter.ToInt32(item.bytes);
                continue;
            }
            handler.OnPacketReceived(peer, item.bytes, item.mode, item.channel);
        }
    }
    public static void Send(PipeStream pipe, byte[] bytes, int length, NetTransferMode mode, int channel)
    {
        if (!pipe.IsConnected || Failure != null) return;
        byte[] data = new byte[length + 12];
        BitConverter.TryWriteBytes(data.AsSpan(), length);
        BitConverter.TryWriteBytes(data.AsSpan(4), (int)mode);
        BitConverter.TryWriteBytes(data.AsSpan(8), channel);
        Buffer.BlockCopy(bytes, 0, data, 12, length);
        try { pipe.Write(data); Tx++; } catch (IOException e) { Failure = e; }
    }
}
internal sealed class TestHost(INetHostHandler handler) : AbstractTestNetHost(handler)
{
    private readonly NamedPipeServerStream pipe = new(Wire.Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1048576, 1048576);
    private Task? listen;
    private bool joined, stopped;
    public override bool IsConnected => !stopped;
    public override ulong NetId => 1;
    public override IEnumerable<ulong> ConnectedPeerIds => joined ? new ulong[] { 2 } : Array.Empty<ulong>();
    public override Task<NetErrorInfo?> StartHost(int maxClients)
    {
        listen = pipe.WaitForConnectionAsync();
        return Task.FromResult<NetErrorInfo?>(null);
    }
    public override void Update()
    {
        if (!joined && listen is { IsCompleted: true })
        {
            listen.GetAwaiter().GetResult();
            Wire.Listen(pipe);
            joined = true;
            _handler.OnPeerConnected(2);
        }
        if (joined) Wire.Pump(_handler, 2);
    }
    public override void SetHostIsClosed(bool isClosed) { }
    public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (peerId == 2) Wire.Send(pipe, bytes, length, mode, channel);
    }
    public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0) => SendMessageToClient(2, bytes, length, mode, channel);
    public override void DisconnectClient(ulong id, NetError reason, bool now = false, string? debugReason = null) { if (id == 2) { GD.Print($"[CrewTest] disconnected {reason}: {debugReason}"); pipe.Dispose(); } }
    public override void StopHost(NetError reason, bool now = false) { stopped = true; pipe.Dispose(); }
    public override string? GetRawLobbyIdentifier() => null;
}
internal sealed class TestClient(INetClientHandler handler, NamedPipeClientStream pipe) : NetClient(handler)
{
    public override bool IsConnected => pipe.IsConnected;
    public override ulong NetId => 2;
    public override ulong HostNetId => 1;
    public override void Update() => Wire.Pump(_handler, 1);
    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0) => Wire.Send(pipe, bytes, length, mode, channel);
    public override void DisconnectFromHost(NetError reason, bool now = false) { GD.Print($"[CrewTest] client disconnected {reason}"); pipe.Dispose(); }
    public override string? GetRawLobbyIdentifier() => null;
}
internal sealed class ClientConnect : IClientConnectionInitializer
{
    public PlatformType Platform => PlatformType.None;
    public ulong? GetHostId() => 1;
    public async Task<NetErrorInfo?> Connect(INetClientGameService service, CancellationToken token = default)
    {
        var pipe = new NamedPipeClientStream(".", Wire.Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(20000, token);
        Wire.Listen(pipe);
        service.Initialize(new TestClient(service, pipe), Platform);
        service.OnConnectedToHost();
        return null;
    }
}
