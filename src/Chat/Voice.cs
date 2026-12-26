using Godot;
using System.Security;

namespace SpireCrew;

// The game's DisplayServer owns synthesis and playback. Call on the Godot thread.
internal static class Voice
{
    private static readonly Dictionary<string, string[]> Voices = new();
    private static bool queued, notified;

    public static void Speak(string name,string text, int slot)
    {
        text = text.Trim().ReplaceLineEndings(" ");
        if (text.Length == 0) return;

        try
        {
            if (!DisplayServer.HasFeature(DisplayServer.Feature.TextToSpeech))
            {
                Notify("当前系统不支持游戏内播报");
                return;
            }
            bool chinese = text.Any(c => c is >= '\u3400' and <= '\u9fff');
            string language = chinese ? "zh" : "en";
            if (!Voices.TryGetValue(language, out var voices))
                Voices[language] = voices = DisplayServer.TtsGetVoicesForLanguage(language);
            if (voices.Length == 0)
            {
                Notify(chinese ? "未找到中文播报语音，请检查系统语音包" : "未找到英文播报语音，请检查系统语音包");
                return;
            }
            // Godot 4.5's Windows backend inserts this string into a speech XML
            // document. Chat, including messages from peers, is literal text.
            var line=name+"，"+text;
            if (OperatingSystem.IsWindows()) line=SecurityElement.Escape(line);
            DisplayServer.TtsSpeak(line,voices[Math.Abs(slot)%voices.Length],70,1f,1.1f,Math.Abs(slot),false);
            queued=true;
        }
        catch (Exception) { Notify("系统语音播报不可用"); }
    }

    private static void Notify(string text)
    {
        if (notified) return;
        notified = true;
        CrewPanel.Toast(text);
    }

    public static void Stop()
    {
        if (!queued) return;
        queued = false;
        try { DisplayServer.TtsStop(); }
        catch (Exception) { Notify("无法停止系统语音播报"); }
    }

    public static void Reset()
    {
        Stop();
        Voices.Clear();
        notified = false;
    }
}
