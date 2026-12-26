using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

namespace SpireCrew;

internal static class TeamChat
{
    public static INetGameService? Net => TeamWire.Net;
    public static bool Available => Net is { IsConnected:true };

    public static string Name(ulong id) => Net?.NetId==id ? "我" : PlayerName(id);

    public static string PlayerName(ulong id)
    {
        if (Net is not {} net) return "玩家";
        string name=PlatformUtil.GetPlayerNameRaw(net.Platform,id);
        return string.IsNullOrWhiteSpace(name) ? "玩家" : SpireCrewMod.Clip(name.ReplaceLineEndings(" "),48);
    }

    public static void Send(string text)
    {
        if (Net is not {IsConnected:true} net) return;
        bool share=CrewPanel.Prefs.ShareChat;
        TeamWire.Send(net.NetId,text.Trim(),share:share);
        if (!share) Crew.Hear(net.NetId,text.Trim(),commandsOnly:true);
    }

    public static void Display(ulong id,string text)
    {
        var name=Name(id);
        CrewPanel.OnLine(id,name,text);
        if (CrewPanel.Speak && id!=Net?.NetId) Voice.Speak(name,text,CrewColors.Slot(id));
    }

    public static void Clear()
    {
        Voice.Reset();
        CrewPanel.Clear();
    }
}
