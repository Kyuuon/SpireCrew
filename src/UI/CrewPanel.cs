using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireCrew;

[HarmonyPatch]
internal static partial class CrewPanel
{
    internal static UiPreferences Prefs { get; private set; } = new();
    public static bool Hidden { get; private set; }
    public static bool Danmaku => Prefs.Danmaku;
    public static bool Bubbles => Prefs.Bubbles;
    public static bool Speak => Prefs.Speak;
    public static int FontSize => Prefs.Size;
    private static Control root = null!;
    private static PanelContainer panel = null!, chat = null!;
    private static Font regular = null!, titleFont = null!;
    internal static Font ChatFont { get; private set; } = null!;
    private static bool transient, dirty = true;
    private static int total = -1, selected = 1;
    private static bool editable, ownerWas;
    private static string lastRoster = "";

    internal static T Add<T>(Node parent, T child, bool expand = false) where T : Control
    {
        if (expand) child.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        parent.AddChild(child);
        return child;
    }
    internal static HBoxContainer Row(Node parent, int gap = 9)
    {
        var row = Add(parent, new HBoxContainer());
        row.AddThemeConstantOverride("separation", gap);
        return row;
    }
    private static Label Text(Node parent, string text, Color color, int size=18, bool fill=false)
    {
        var label = Add(parent, new Label { Text=text, ClipText=fill, MouseFilter=Control.MouseFilterEnum.Ignore }, fill);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", size);
        return label;
    }
    internal static Button Btn(Node parent, string label, Action action)
    {
        var b = Add(parent, new Button {Text=label, FocusMode=Control.FocusModeEnum.None, MouseDefaultCursorShape=Control.CursorShape.PointingHand});
        b.Pressed += () => {try { action(); } catch (Exception ex) { SpireCrewMod.Warn("面板",ex); }};
        return b;
    }
    internal static OptionButton Pick(Node parent, Action<int> action)
    {
        var picker = Add(parent,new OptionButton { FitToLongestItem=false, ClipText=true, FocusMode=Control.FocusModeEnum.None },true);
        picker.ItemSelected += i => {try {action((int)i);} catch(Exception ex){SpireCrewMod.Warn("配置",ex);}};
        return picker;
    }
    private static void LoadOptions(OptionButton picker, IEnumerable<string> items, int index)
    {
        picker.Clear();
        foreach (var item in items) picker.AddItem(item);
        picker.Disabled = picker.ItemCount == 0;
        picker.Select(index>=0 && index<picker.ItemCount ? index : -1);
    }
    private static LineEdit Edit(Node parent, string placeholder, int length)
    {
        return Add(parent,new LineEdit { PlaceholderText=placeholder, MaxLength=length, ClearButtonEnabled=true,
            CustomMinimumSize=new(90,36) },true);
    }

    private static void Build()
    {
        Prefs=UiPreferences.Load(Faces.Length);
        var canvas = new CanvasLayer { Name="SpireCrew", Layer=115, ProcessMode=Node.ProcessModeEnum.Always };
        NGame.Instance!.AddChild(canvas);
        regular = FontManager.GetSubstituteFont("zhs", FontType.Regular) ?? new SystemFont { FontNames=["Microsoft YaHei UI","Microsoft YaHei"] };
        titleFont = FontManager.GetSubstituteFont("zhs",FontType.Bold) ?? regular;
        root = Add(canvas,new Control { Name="Overlay", Theme=GlassTheme(), MouseFilter=Control.MouseFilterEnum.Ignore });
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        CrewEffects.Build(root);
        BuildChat();
        BuildSettings();
        ApplyFont();
        ApplyOpacity(Prefs.Opacity);
        Changed();
    }

    private static readonly string[] Faces = ["尖塔 · 黑体", "尖塔 · 宋体", "微软雅黑", "楷体"];
    private static void ApplyFont()
    {
        ChatFont = Prefs.Face switch {
            1 => titleFont,
            2 => new SystemFont { FontNames=["Microsoft YaHei UI","Microsoft YaHei"] },
            3 => new SystemFont { FontNames=["KaiTi","STKaiti","Microsoft YaHei"] },
            _ => regular
        };
        input.AddThemeFontOverride("font",ChatFont);
        input.AddThemeFontSizeOverride("font_size",Math.Clamp(FontSize,15,24));
        foreach (var label in recent.Append(history).Append(CrewColors.Sample))
        {
            label.AddThemeFontOverride("normal_font",ChatFont);
            label.AddThemeFontSizeOverride("normal_font_size",FontSize);
        }
        Repaint();
    }

    private static void ApplyOpacity(int value)
    {
        Prefs.Opacity=value;
        float opacity=value/100f;
        SpeechGlass.BgColor=new Color(Shadow,opacity);
        SpeechGlass.BorderColor=new Color(Rim,opacity*.55f);
        SpeechGlass.ShadowColor=new Color("0c1523",opacity*.22f);
        sheet.QueueRedraw();
        compose.QueueRedraw();
    }

    public static void Changed() => dirty=true;

    public static void Toggle()
    {
        Hidden=false;
        panel.Visible=!panel.Visible;
        if (panel.Visible)
        {
            ShowPage(TeamChat.Available && !LocalPlayers.Editable && LocalPlayers.Count==0 ? 1 : 0);
            panel.MoveToFront();
            Changed();
        }
        else { nickname.ReleaseFocus(); style.ReleaseFocus(); count.ReleaseFocus(); }
        Update();
    }

    public static bool ToggleControl() => Transfer(Manual.Slot!=0 ? Manual.Slot :
        SeatControl.CanControl(selected) ? selected : Enumerable.Range(1,LocalPlayers.Count).FirstOrDefault(SeatControl.CanControl));

    public static void HideAll()
    {
        Hidden=!Hidden;
        if (Hidden)
        {
            Expanded=false;
            panel.Visible=false;
            transient=false;
            CrewEffects.Clear();
            input.ReleaseFocus();
        }
        Update();
    }

    public static void Dictate()
    {
        Voice.Stop();
        FocusChat();
        input.PlaceholderText=Prefs.ShareChat ? "Win + H 听写 · 全队及 Agent 可见" : "Win + H 听写 · 仅真人可见";
    }

    public static void Clear()
    {
        Expanded=false;
        lines.Clear();
        voiceMessage=null;
        if (root==null) return;
        history.Clear(); PaintStream();
        input.Clear();
        CrewEffects.Clear();
        transient=false;
        dirty=true;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(NGame),nameof(NGame._Input))]
    private static bool Hotkeys(NGame __instance,InputEvent inputEvent)
    {
        if (teamVisible && inputEvent is InputEventMouseMotion motion) TeamPointer=motion.Position;
        if (root==null || inputEvent is not InputEventKey k) return true;
        if (!CrewKeys.Handle(k))
        {
            if (k.Keycode!=Key.Escape || !k.Pressed || k.Echo) return true;
            if (input.HasFocus()) { input.ReleaseFocus(); transient=false; }
            else if (panel.Visible) Toggle();
            else return true;
        }
        __instance.GetViewport().SetInputAsHandled();
        return false;
    }

    public static void Tick()
    {
        if (root==null) return;
        CrewWindows.Tick();
        LayoutStream();
        if (!Hidden) CrewEffects.Tick();
    }

    public static void Update()
    {
        if (root==null) Build();
        int n=LocalPlayers.Count;
        bool owner=LocalPlayers.Owns(selected);
        if (total!=n || editable!=LocalPlayers.Editable || ownerWas!=owner)
        {
            ownerWas=owner;
            total=n; editable=LocalPlayers.Editable;
            selected=Math.Clamp(selected,1,Math.Max(n,1));
            Changed();
        }
        if (LocalPlayers.CurrentLobby is { } lobby)
        {
            string rosterState=string.Join(",",lobby.Players.Select(p=>$"{p.id}/{p.character?.Id.Entry}"));
            if (lastRoster!=rosterState) { dirty=true; lastRoster=rosterState; }
        }
        else if (lastRoster.Length>0) { dirty=true; lastRoster=""; }
        var size=root!.GetViewportRect().Size;
        float scale=Math.Min(1f,Math.Min(size.Y/528f,size.X/482f));
        panel.Scale=new(scale,scale);
        if (dirty)
        {
            dirty=false;
            RefreshSeats(LocalPlayers.Owns(selected),n);
            CrewColors.Refresh();
            Repaint();
        }
        UpdateChat();
        if (panel.Visible) UpdateSettings(LocalPlayers.Owns(selected),n);
        UpdateTeamHud();
    }
}
