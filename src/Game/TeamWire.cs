using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// The same player identity is used from character select to the end of a run.
// Speech contains only the player ID and text. The seat update contains only a nickname and cumulative usage.
internal struct PlayerMessage : INetMessage
{
    internal ulong Player;
    internal (long Total,bool Partial,string Name)? Usage;
    internal string Text;
    internal ulong? Peer;
    internal bool Ready;
    internal bool HumansOnly;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => true;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Player);
        if (Ready) { writer.WriteByte(3); return; }
        if (Usage is {} usage)
        {
            writer.WriteByte((byte)(usage.Partial?2:1));
            writer.WriteULong((ulong)usage.Total);
            var name=Encoding.UTF8.GetBytes(usage.Name);
            writer.WriteByte((byte)name.Length);
            writer.WriteBytes(name,name.Length);
            return;
        }
        writer.WriteByte(HumansOnly ? (byte)4 : (byte)0);
        var bytes=Encoding.UTF8.GetBytes(Text);
        writer.WriteUShort(checked((ushort)bytes.Length));
        writer.WriteBytes(bytes,bytes.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        this=default;
        var remaining=reader.Buffer.Length-(reader.BitPosition+7)/8;
        if (remaining<9) return;
        Player=reader.ReadULong();
        Peer=SeatPeer.Current;
        byte kind=reader.ReadByte();
        if (kind==3) { Ready=true; return; }
        HumansOnly=kind==4;
        if (kind!=0 && !HumansOnly)
        {
            if (kind>2 || remaining<18) return;
            var total=reader.ReadULong();
            int size=reader.ReadByte();
            if (size>48 || size>remaining-18 || total>long.MaxValue) return;
            var name=new byte[size];
            reader.ReadBytes(name,size);
            Usage=((long)total,kind==2,Crew.CleanName(Encoding.UTF8.GetString(name)));
            return;
        }
        if (remaining<11) return;
        int n=reader.ReadUShort();
        if (n>remaining-11 || n>960) return;
        var bytes=new byte[n];
        reader.ReadBytes(bytes,n);
        Text=Encoding.UTF8.GetString(bytes);
    }
}

[HarmonyPatch]
internal static class TeamWire
{
    // A peer can receive native lobby packets before its mod handler exists.
    private static readonly HashSet<ulong> ready=[];
    [HarmonyPrefix,HarmonyPatch(typeof(MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.StartRunLobby),"OnDisconnectedFromClientAsHost")]
    private static void Forget(ulong __0) => ready.Remove(__0);

    public static INetGameService? Net { get; private set; }
    public static event Action<ulong,string>? Spoken;
    public static event Action<ulong,long,bool,string>? SeatReceived;
    public static event Action? Left;

    public static void Bind(INetGameService? net)
    {
        if (net is not (INetHostGameService or INetClientGameService) || !net.IsConnected) net=null;
        if (net==Net) return;
        if (Net!=null)
        {
            Net.UnregisterMessageHandler<PlayerMessage>(Receive);
            Left?.Invoke();
        }
        ready.Clear();
        Net=net;
        Net?.RegisterMessageHandler<PlayerMessage>(Receive);
        if (net is INetClientGameService && LocalPlayers.CurrentLobby!=null)
            net.SendMessage(new PlayerMessage {Player=net.NetId,Ready=true});
    }

    public static void Send(ulong player,string text,(long Total,bool Partial,string Name)? usage=null,bool share=true)
    {
        if (Net is not {IsConnected:true} net || (usage==null && string.IsNullOrWhiteSpace(text))) return;
        if (player!=net.NetId && !LocalPlayers.Owns(LocalPlayers.Slot(player))) return;
        var message=new PlayerMessage { Player=player,Text=SpireCrewMod.Clip(text.ReplaceLineEndings(" "),320),Usage=usage,HumansOnly=!share };
        if (net is INetHostGameService host) Relay(host,message,host.NetId);
        else net.SendMessage(message);
        if (usage==null) Display(message);
    }

    private static void Display(PlayerMessage message)
    {
        var text=message.Text.ReplaceLineEndings(" ");
        if (message.HumansOnly) TeamChat.Display(message.Player,text);
        else Spoken?.Invoke(message.Player,text);
    }

    private static void Relay(INetHostGameService host,PlayerMessage msg,ulong sender)
    {
        foreach (var peer in host.ConnectedPeers)
            if (peer.readyForBroadcasting && peer.peerId!=sender && (LocalPlayers.CurrentLobby==null || ready.Contains(peer.peerId))) host.SendMessage(msg,peer.peerId);
    }

    private static void Receive(PlayerMessage msg,ulong sender)
    {
        if (Net is not {IsConnected:true} net || (!msg.Ready && msg.Usage==null && (string.IsNullOrWhiteSpace(msg.Text) || msg.Text.Length>320))) return;
        var roster=LocalPlayers.CurrentLobby;
        bool known=roster!=null ? roster.Players.Any(p=>p.id==msg.Player) :
            RunManager.Instance.DebugOnlyGetState()?.GetPlayer(msg.Player)!=null;
        if (!known || (msg.Usage!=null && !LocalPlayers.IsSeat(msg.Player))) return;
        if (net is INetHostGameService host)
        {
            if (sender!=msg.Peer || !host.ConnectedPeers.Any(p=>p.peerId==sender && p.readyForBroadcasting) ||
                (msg.Player!=sender && !LocalPlayers.BelongsTo(msg.Player,sender))) return;
            if (msg.Ready)
            {
                if (roster==null || sender!=msg.Player || !ready.Add(sender)) return;
                for (int slot=1;slot<=LocalPlayers.Count;slot++)
                {
                    var seat=Crew.Get(slot);
                    if (LocalPlayers.BelongsTo(seat.Id,sender)) continue;
                    host.SendMessage(new PlayerMessage {Player=seat.Id,Usage=(seat.Tokens,seat.Unknown>0,Crew.Name(slot))},sender);
                }
                return;
            }
            Relay(host,msg,sender);
        }
        else if (msg.Ready || net is not INetClientGameService client || sender!=client.NetClient?.HostNetId ||
            msg.Player==net.NetId || LocalPlayers.Owns(LocalPlayers.Slot(msg.Player))) return;
        if (msg.Usage is {} usage) SeatReceived?.Invoke(msg.Player,usage.Total,usage.Partial,usage.Name);
        else Display(msg);
    }
}

// Launch drains the game's buffered packets before the first scene frame.
[HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
internal static class RegisterPlayers
{
    [HarmonyPrefix]
    private static void Register(RunManager __instance)
    {
        if (LocalPlayers.Count>0) QuickReload.Install();
        SeatActions.Tick(__instance.DebugOnlyGetState());
        TeamWire.Bind(__instance.NetService);
    }
}
