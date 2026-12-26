using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static class CrewColors
{
    public const int SystemSlot = -1;
    public static int Revision { get; private set; }

    private sealed record Entry(int Slot, string Key, string Label, Color Tint);
    internal sealed record Ink(string? Name = null, string? Body = null);
    private static readonly Color Text = new("e4ecf4"), Muted = new("b5c6d3"), Mint = new("88ddd0");
    private static readonly Entry Self = new(0, "self", "我", Mint);
    private static readonly Entry SystemLine = new(SystemSlot, "system", "系统", new("efcc88"));
    private static readonly Dictionary<ulong,int> humans = new();
    private static INetGameService? network;
    private static Dictionary<int, Entry> people = new() { [0] = Self, [SystemSlot] = SystemLine };
    private static Dictionary<string,Ink> Saved => CrewPanel.Prefs.Colors;
    private static int selected;
    private static bool editingBody;
    private static OptionButton selector = null!;
    private static Button nameButton = null!, bodyButton = null!;
    private static LineEdit hex = null!;
    internal static RichTextLabel Sample { get; private set; } = null!;
    private static ColorRect sample = null!;

    public static Color Name(int slot) => Readable(Raw(slot,false));
    public static Color Body(int slot) => Readable(Raw(slot,true));

    public static void Outline(Control text)
    {
        text.AddThemeConstantOverride("outline_size",5);
        text.AddThemeColorOverride("font_outline_color",CrewPanel.TextOutline);
    }

    // Names can change or collide. Keep a distinct colour slot for each peer
    // even when someone else leaves the lobby and the display order changes.
    public static int Slot(ulong playerId)
    {
        if (LocalPlayers.IsSeat(playerId))
        {
            var slot = LocalPlayers.Slot(playerId);
            return slot > 0 ? slot : SystemSlot;
        }
        if (TeamChat.Net is { IsConnected:true } net && playerId == net.NetId) return 0;
        if (playerId == 0) return SystemSlot;
        if (!humans.TryGetValue(playerId,out var index))
            humans[playerId] = index = -2 - humans.Count;
        return index;
    }

    private static Color Raw(int slot, bool body)
    {
        var person = people.GetValueOrDefault(slot, Self);
        var ink = Saved.GetValueOrDefault(person.Key);
        if (Parse(body ? ink?.Body : ink?.Name, out var color)) return color;
        return body ? (slot == SystemSlot ? Muted : Text) : person.Tint;
    }

    private static bool Parse(string? value, out Color color)
    {
        color = default;
        if (value?.Length != 6 || !value.All(Uri.IsHexDigit)) return false;
        color = new Color(value);
        return true;
    }

    private static Color Readable(Color color)
    {
        color.A = 1;
        if (color.SrgbToLinear().Luminance >= .26f) return color;
        float low = 0, high = 1;
        for (int i = 0; i < 9; i++)
        {
            var t = (low + high) / 2;
            if (color.Lerp(Colors.White, t).SrgbToLinear().Luminance < .26f) low = t;
            else high = t;
        }
        return color.Lerp(Colors.White, high);
    }

    private static Color Variant(Color basis, int rank)
    {
        if (rank == 0) return basis;
        // Eight hue offsets on either side of the hero's color, four saturation
        // and four brightness steps. A coprime stride spreads adjacent seats out.
        int i = (rank - 1) * 101 % 256;
        float hue = basis.H + (i % 2 == 0 ? 1 : -1) * (.022f + .006f * (i / 2 % 8) + .0015f * (i / 16 % 4));
        float saturation = Math.Clamp(basis.S, .38f, .76f) + (i / 16 % 4 - 1) * .11f;
        return Color.FromHsv(hue - MathF.Floor(hue), saturation, 1 - .05f * (i / 64));
    }

    public static void Refresh()
    {
        if (network != TeamChat.Net)
        {
            network = TeamChat.Net;
            humans.Clear();
            if (selected < SystemSlot) selected = 0;
        }
        var roster = new Dictionary<int, Entry> { [0] = Self, [SystemSlot] = SystemLine };
        var ranks = new Dictionary<string, int>();
        Color Next(string id, Color basis)
        {
            int rank = ranks.GetValueOrDefault(id);
            ranks[id] = rank + 1;
            return Variant(basis, rank);
        }
        void HumanSeat(ulong id, CharacterModel? hero)
        {
            if (LocalPlayers.IsSeat(id)) return;
            int index = Slot(id);
            if (index == SystemSlot) return;
            var name = TeamChat.Name(id);
            var tint = Next(hero?.Id.Entry ?? "", hero?.NameColor ?? Mint);
            roster[index] = index == 0 ? Self with { Label = name, Tint = tint }
                : new(index, $"human-{id}", name, tint);
        }
        if (LocalPlayers.CurrentLobby is { } lobby)
            foreach (var p in lobby.Players) HumanSeat(p.id, p.character);
        else if (RunManager.Instance.DebugOnlyGetState() is { } run && network is { IsConnected: true })
            foreach (var p in run.Players) HumanSeat(p.NetId, p.Character);

        int count = LocalPlayers.Count;
        for (int slot = 1; slot <= count; slot++)
        {
            var id = LocalPlayers.Character(slot);
            var hero = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry == id);
            var tint = Next(id, hero?.NameColor ?? Mint);
            var label = id == "" ? "待选角" : LocalPlayers.CharacterLabel(id);
            var name = TeamChat.Name(LocalPlayers.Id(slot));
            roster[slot] = new(slot, $"agent-{slot}", $"{name} · {label}", tint);
        }
        bool changed = !roster.SequenceEqual(people);
        if (changed) { people = roster; Revision++; }
        if (!GodotObject.IsInstanceValid(selector) || (!changed && selector.ItemCount > 0)) return;
        if (!people.ContainsKey(selected)) selected = 0;
        selector.Clear();
        foreach (var person in people.Values)
        {
            selector.AddItem(person.Label);
            if (person.Slot == selected) selector.Select(selector.ItemCount - 1);
        }
        Preview();
    }

    private static void Change(string? rgb)
    {
        string key = people[selected].Key;
        var ink = Saved.GetValueOrDefault(key) ?? new Ink();
        ink = editingBody ? ink with { Body = rgb } : ink with { Name = rgb };
        if (ink.Body == null && ink.Name == null) Saved.Remove(key);
        else Saved[key] = ink;
        Revision++;
        Preview();
        CrewPanel.Prefs.Save();
    }

    private static void Preview()
    {
        nameButton.SetPressedNoSignal(!editingBody);
        bodyButton.SetPressedNoSignal(editingBody);
        var color = Raw(selected, editingBody);
        sample.Color = color;
        hex.Text = "#" + color.ToHtml(false).ToUpperInvariant();
        PreviewLine("先打左边，我来防守。");
    }

    private static void PreviewLine(string text)
    {
        Sample.Clear();
        CrewPanel.WriteMessage(Sample,selected,people[selected].Label,text);
    }

    private static void Commit()
    {
        string input = hex.Text.Trim().TrimStart('#');
        if (!Parse(input, out var color))
        {
            PreviewLine("请输入六位色值，如 #80DFFF");
            return;
        }
        if (color.ToHtml(false) != Raw(selected, editingBody).ToHtml(false)) Change(color.ToHtml(false));
    }

    public static void Build(VBoxContainer parent)
    {
        static Button Btn(HBoxContainer row, string title, Action click, bool toggle = false)
        {
            var button = CrewPanel.Btn(row,title,()=>{ hex.ReleaseFocus(); click(); });
            button.ToggleMode = toggle;
            if (toggle) button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            return button;
        }

        var row = CrewPanel.Row(parent,8);

        selector = CrewPanel.Pick(row,index => { selected = people.Values.ElementAt(index).Slot; Preview(); });
        Btn(row, "重置", () => Change(null));
        row = CrewPanel.Row(parent,8);
        nameButton = Btn(row, "昵称", () => { editingBody = false; Preview(); }, true);
        bodyButton = Btn(row, "正文", () => { editingBody = true; Preview(); }, true);
        sample = CrewPanel.Add(row, new ColorRect { CustomMinimumSize = new(34, 32) });
        hex = CrewPanel.Add(row, new LineEdit { MaxLength = 7, CustomMinimumSize = new(102, 36), TooltipText = "输入 #RRGGBB 色值，按回车应用", SelectAllOnFocus = true });
        hex.TextSubmitted += _ => hex.ReleaseFocus();
        hex.FocusExited += Commit;

        // Inline swatches stay aligned with a scaled HUD and never open a second window.
        row = CrewPanel.Row(parent,8);
        foreach (var rgb in new[] { "ff7070", "ffab56", "ffdf79", "a7f778", "66dfbe", "6adfff", "90b4ff", "c4a0ff", "ff99d1", "ffffff" })
        {
            var button = Btn(row, "", () => Change(rgb));
            button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            button.CustomMinimumSize = new(24, 31);
            button.TooltipText = "#" + rgb.ToUpperInvariant();
            var box = new StyleBoxFlat { BgColor = new Color(rgb) };
            box.SetCornerRadiusAll(2);
            button.AddThemeStyleboxOverride("normal", box);
            var hovered = (StyleBoxFlat)box.Duplicate();
            hovered.BorderColor = CrewPanel.Amber;
            hovered.SetBorderWidthAll(3);
            button.AddThemeStyleboxOverride("hover", hovered);
            button.AddThemeStyleboxOverride("pressed", hovered);
        }
        Sample=CrewPanel.LogArea(parent);
        Sample.AddThemeStyleboxOverride("normal",CrewPanel.SpeechGlass);
        Sample.FitContent=true;
        Refresh();
    }
}
