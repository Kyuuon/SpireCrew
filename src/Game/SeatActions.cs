using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// The outer message is never broadcast. Only the host can send the inner
// native message under a second player's identity, including back to its owner.
internal struct SeatActionMessage : INetMessage
{
    internal ulong Seat;
    internal byte Kind;
    internal INetMessage? Outgoing;
    internal ulong? Peer;
    internal byte[]? Payload;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => true;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Seat);
        writer.WriteByte(Kind);
        if (Outgoing is RequestEnqueueActionMessage request)
        {
            // The tag already selects a specific action. Do not encode a second,
            // unconstrained type ID for the game's generic action dispatcher.
            writer.Write(request.location);
            request.action.Serialize(writer);
        }
        else Outgoing!.Serialize(writer);
    }

    public void Deserialize(PacketReader reader)
    {
        this = default;
        // The bus may buffer this through launch. Keep the actual connection ID
        // and defer native decoding until ownership has been checked on the host.
        Peer = SeatPeer.Current;
        int remaining = reader.Buffer.Length - reader.BitPosition / 8;
        if (Peer == null || remaining is <= 9 or > 65535) return;
        Seat = reader.ReadULong();
        Kind = reader.ReadByte();
        Payload = new byte[remaining - 9];
        reader.ReadBytes(Payload, Payload.Length);
    }
}

internal static class SeatActions
{
    private sealed record Codec(Type Type, Func<PacketReader, INetMessage> Read, Action<INetGameService, bool>? Listen);
    private static Codec Message<T>() where T : INetMessage, new() =>
        new(typeof(T), reader => reader.Read<T>(), Listen<T>);
    private static Codec Action<T>() where T : INetAction, new() =>
        new(typeof(T), reader => new RequestEnqueueActionMessage {
            location = reader.Read<RunLocation>(), action = reader.Read<T>()
        }, null);

    // Required members prevent this struct from satisfying PacketReader.Read<T>'s new() constraint.
    private static Codec ValueMessage<T>() where T:struct,INetMessage =>
        new(typeof(T),reader=>{
            T message=default;
            message.Deserialize(reader);
            return message;
        },Listen<T>);

    // Fixed wire order. Both directions use this one allowlist.
    private static readonly Codec[] Allowed =
    [
        Message<PlayerChoiceMessage>(), Message<OptionIndexChosenMessage>(), Message<VotedForSharedEventOptionMessage>(),
        Message<RestSiteSkippedMessage>(), Message<TreasureChestOpenedMessage>(), Message<MerchantEntryPurchasedMessage>(),
        Message<ExitingMerchantRoomMessage>(), Message<RewardSelectedMessage>(), Message<RewardSetSkippedMessage>(),
        Message<CrystalSphereRewardsMessage>(), ValueMessage<RewardObtainedMessage>(),
        Action<NetPlayCardAction>(), Action<NetUsePotionAction>(), Action<NetEndPlayerTurnAction>(),
        Action<NetVoteForMapCoordAction>(), Action<NetVoteToMoveToNextActAction>(), Action<NetPickRelicAction>(),
        Action<NetDiscardPotionGameAction>(), Action<NetUndoEndPlayerTurnAction>(), ValueMessage<MapPingMessage>()
    ];
    public static event Action<ulong,Type>? TimedOut;
    private static INetGameService? service;
    private static RunState? active;
    private static readonly Queue<SeatActionMessage> Inbox = new();
    private static readonly Dictionary<ulong, (List<Type> Types, long Until)> Waiting = new();

    public static void Forward(ulong id, INetMessage message)
    {
        if (service is not INetClientGameService { IsConnected: true } client || active?.GetPlayer(id) == null ||
            !LocalPlayers.IsSeat(id) || !SeatControl.Drives(LocalPlayers.Slot(id))) return;
        var type = message is RequestEnqueueActionMessage request ? request.action?.GetType() : message.GetType();
        // The native action encodes only four slot bits. Check before encoding
        // as well as on the host so an expanded inventory cannot wrap to slot 0.
        if (type == typeof(NetDiscardPotionGameAction) && !AllowedFor(id, message)) return;
        int kind = Array.FindIndex(Allowed, codec => codec.Type == type);
        if (kind < 0) return;
        if (message is not MapPingMessage)
        {
            var pending = Waiting.TryGetValue(id, out var entry) ? entry.Types : [];
            pending.Add(type!);
            Waiting[id] = (pending, Environment.TickCount64 + 8000);
        }
        client.SendMessage(new SeatActionMessage { Seat = id, Kind = (byte)kind, Outgoing = message });
    }

    // Room decisions must see the host's echoed message before making another
    // choice. Some events legitimately send several different messages at once.
    public static bool Busy(ulong id) => Waiting.ContainsKey(id);

    private static void Echo<T>(T message, ulong id) where T : INetMessage
    {
        Type type = typeof(T);
        if (message is ActionEnqueuedMessage action)
        {
            id = action.playerId;
            type = action.action.GetType();
        }
        if (Waiting.TryGetValue(id, out var entry) && entry.Types.Remove(type) && entry.Types.Count == 0)
            Waiting.Remove(id);
    }

    private static void Listen<T>(INetGameService net, bool add) where T : INetMessage
    {
        if (add) net.RegisterMessageHandler<T>(Echo);
        else net.UnregisterMessageHandler<T>(Echo);
    }

    private static void Bind(INetGameService? net, bool add)
    {
        if (net is INetHostGameService)
        {
            if (add) net.RegisterMessageHandler<SeatActionMessage>(Receive);
            else net.UnregisterMessageHandler<SeatActionMessage>(Receive);
        }
        else if (net is INetClientGameService)
        {
            foreach (var codec in Allowed) codec.Listen?.Invoke(net, add);
            Listen<ActionEnqueuedMessage>(net, add);
        }
    }

    private static void Receive(SeatActionMessage message, ulong sender)
    {
        if (message.Peer == sender && message.Kind < Allowed.Length && message.Payload != null &&
            LocalPlayers.IsSeat(message.Seat) && SeatControl.Sends(message.Seat, sender))
            Inbox.Enqueue(message);
    }

    private static bool AllowedFor(ulong id, INetMessage message) => message switch
    {
        RequestEnqueueActionMessage { action: NetPlayCardAction play } =>
            play.card.ToCardModelOrNull() is { } card && card.Owner?.NetId == id && card.Id == play.modelId,
        RequestEnqueueActionMessage { action: NetDiscardPotionGameAction discard, location: var location } =>
            active?.GetPlayer(id) is { CanUseOrRemovePotions: true } player &&
            location == RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation &&
            discard.wasEnqueuedInCombat == CombatManager.Instance.IsInProgress &&
            discard.potionSlotIndex < 16 && discard.potionSlotIndex < player.PotionSlots.Count &&
            player.PotionSlots[(int)discard.potionSlotIndex] is { IsQueued: false } potion && potion.Owner == player,
        PlayerChoiceMessage choice =>
            (choice.result.mutableCardOwner == null || choice.result.mutableCardOwner == id) &&
            (choice.result.combatCards == null || choice.result.combatCards.All(c => c.ToCardModelOrNull()?.Owner?.NetId == id)),
        // Only the immediate curse in the crystal sphere event uses this route.
        RewardObtainedMessage reward => reward is { rewardType: RewardType.Card, cardModel: Doubt, wasSkipped: false },
        OptionIndexChosenMessage option => option.type is OptionIndexType.Event or OptionIndexType.RestSite,
        _ => true
    };

    public static void Tick(RunState? run)
    {
        var net = run == null || LocalPlayers.Count == 0 ? null : RunManager.Instance.NetService;
        if (net?.IsConnected != true) net = null;
        if (service != net || active != run)
        {
            Bind(service, false);
            Inbox.Clear();
            Waiting.Clear();
            service = net;
            active = run;
            Bind(service, true);
            SeatControl.Bind(service, active);
        }
        if (QuickReload.Loading) { Inbox.Clear(); return; }
        if (Waiting.Count>0)
        {
            long now=Environment.TickCount64;
            foreach (var (id,pending) in Waiting.ToArray())
            {
                if (pending.Until>now) continue;
                Waiting.Remove(id);
                foreach (var type in pending.Types) TimedOut?.Invoke(id,type);
                Crew.Fail(LocalPlayers.Slot(id),"未收到房主确认");
            }
        }
        // Sending from inside a message handler would invalidate the bus's
        // shared handler list. Dispatch on the next frame, preserving FIFO.
        if (run == null || service == null) return;
        if (service is INetHostGameService host) PublishActions(host, run);
        // Reliable seat actions preceding a handoff must be published before
        // the host changes the seat's sender and broadcasts its decision.
        SeatControl.Tick();
    }

    private static void PublishActions(INetHostGameService host, RunState run)
    {
        while (Inbox.TryDequeue(out var packet))
        {
            var seat = packet.Seat;
            if (packet.Peer is not ulong peer || peer == host.NetId || LocalPlayers.IsSeat(peer) ||
                run.GetPlayer(peer) == null || run.GetPlayer(seat) == null || !SeatControl.Sends(seat, peer) ||
                !host.ConnectedPeers.Any(p => p.peerId == peer && p.readyForBroadcasting)) continue;
            var reader = new PacketReader();
            reader.Reset(packet.Payload!);
            INetMessage message;
            try
            {
                message = Allowed[packet.Kind].Read(reader);
                if ((reader.BitPosition + 7) / 8 != packet.Payload!.Length || !AllowedFor(seat, message)) continue;
            }
            catch (Exception) { continue; } // Reject incomplete or invalid native payloads.
            LocalPlayers.SendAs(seat, message);
        }
    }
}
