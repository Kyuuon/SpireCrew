using Godot;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireCrew;

internal sealed class UiPreferences
{
    public bool Chat { get; set; } = true;
    public bool TeamStatus { get; set; } = true;
    public bool Danmaku { get; set; }
    public bool Bubbles { get; set; }
    public bool ShareChat { get; set; } = true;
    public bool Speak { get; set; }
    public int Size { get; set; } = 20;
    public int Opacity { get; set; } = 44;
    public int Face { get; set; }
    public bool ChatLocked { get; set; }
    public int DanmakuHeight { get; set; } = 13;
    public Dictionary<int,float[]> BubbleOffsets { get; set; } = [];
    public Dictionary<string,CrewWindows.Layout> Windows { get; set; } = [];
    public Dictionary<string,CrewColors.Ink> Colors { get; set; } = [];
    public Dictionary<CrewKeys.Slot,CrewKeys.Chord> Keys { get; set; } = [];

    private static readonly string Path = ProjectSettings.GlobalizePath("user://SpireCrew/ui-0.8.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static UiPreferences Load(int fontCount)
    {
        string source = File.Exists(Path) ? Path : ProjectSettings.GlobalizePath("user://SpireCrew/ui.json");
        if (!File.Exists(source)) return new();
        try
        {
            var ui = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(source),Json) ?? new();
            ui.Face = Math.Clamp(ui.Face,0,fontCount-1);
            ui.Size = Math.Clamp(ui.Size,14,36);
            ui.Opacity = Math.Clamp(ui.Opacity,0,100);
            ui.DanmakuHeight = Math.Clamp(ui.DanmakuHeight,2,80);
            return ui;
        }
        catch (Exception e) { SpireCrewMod.Warn("读取界面设置",e); return new(); }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(Path+".tmp",JsonSerializer.Serialize(this,Json));
            File.Move(Path+".tmp",Path,true);
        }
        catch (Exception e) { SpireCrewMod.Warn("界面设置仅本次生效",e); }
    }
}
