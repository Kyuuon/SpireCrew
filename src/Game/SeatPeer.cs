using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace SpireCrew;

// The game's message bus may replace the sender with an ID inside the packet.
// Capture the actual connection before decoding, including for buffered messages.
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
internal static class SeatPeer
{
    [ThreadStatic] private static (ulong Sender, byte[] Packet)? _current;
    public static ulong? Current => _current?.Sender;
    internal static bool Incoming(byte[] packet) => ReferenceEquals(_current?.Packet, packet);

    [HarmonyPrefix]
    private static void Enter(ulong senderId, byte[] __1, out (ulong, byte[])? __state)
    {
        __state = _current;
        _current = (senderId, __1);
    }

    [HarmonyFinalizer]
    private static void Leave((ulong, byte[])? __state) => _current = __state;
}

// Check before the game broadcasts the payload, not just in the recipient's
// handler. Only a host can send another player's actions or publish a roster.
[HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage))]
internal static class SeatPacketValidation
{
    [HarmonyPostfix]
    private static void Validate(byte[] __0, INetMessage? __1, ulong? __2, ref bool __result)
    {
        if (!__result || !SeatPeer.Incoming(__0)) return;
        if ((__2.HasValue && __2 != SeatPeer.Current) ||
            __1 is PlayerJoinedMessage or PlayerLeftMessage or LobbyBeginRunMessage or
                PlayerReconnectedMessage or PlayerRejoinedMessage or LobbyBeginLoadedRunMessage)
            __result = false;
    }
}

// Index 0 requests a personal count. Indices 1..254 refer to the sender's
// own seats. Only the host can advertise a custom room limit (index 255).
internal struct SeatEditMessage : INetMessage
{
    public byte Index, Count;
    public CharacterModel? Character;
    internal ulong? Peer;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte(Index);
        if (Index is 0 or byte.MaxValue) writer.WriteByte(Count);
        else writer.Write(new LobbyPlayerChangedCharacterMessage { character = Character! });
    }

    public void Deserialize(PacketReader reader)
    {
        this = default;
        Index = reader.ReadByte();
        if (Index is 0 or byte.MaxValue) Count = reader.ReadByte();
        else Character = reader.Read<LobbyPlayerChangedCharacterMessage>().character;
        Peer = SeatPeer.Current;
    }
}
