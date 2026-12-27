using System.Text.Json.Serialization;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace SpireCrew;

internal static class CrewKeys
{
    internal enum Slot { Panel, Voice, Hide, Chat, Transfer, Expand }
    internal readonly record struct Chord(Key Code, bool Ctrl = false, bool Shift = false, bool Alt = false, bool Meta = false)
    {
        [JsonIgnore]
        public string Label => (Ctrl ? "Ctrl+" : "") + (Alt ? "Alt+" : "") +
            (Shift ? "Shift+" : "") + (Meta ? "Meta+" : "") + OS.GetKeycodeString(Code);
    }
    private static readonly string[] Titles = ["队友设置", "听写输入", "隐藏界面", "队伍聊天", "接管 / 交还", "展开队伍"];
    private static readonly Chord[] Defaults = [new(Key.F7), new(Key.F9), new(Key.F7, Ctrl:true), new(Key.Enter), new(Key.F6, Ctrl:true), new(Key.F8)];
    private static readonly Chord[] Keys = [..Defaults];
    private static readonly Button[] Buttons = new Button[Keys.Length];
    private static readonly HashSet<Key> Consumed = [];
    private static Label hint = null!;
    private static Button reset = null!;
    private static int listening = -1;
    private static SceneTree tree = null!;
    public static string SwitchKey => Keys[(int)Slot.Transfer].Label;
    public static string ExpandKey => Keys[(int)Slot.Expand].Label;
    public static string PanelKey => Keys[(int)Slot.Panel].Label;

    public static void Build(VBoxContainer parent)
    {
        tree = (SceneTree)Engine.GetMainLoop();
        var section = CrewPanel.Add(parent,new VBoxContainer());
        section.AddThemeConstantOverride("separation", 7);
        for (int i = 0; i < Keys.Length; i++)
        {
            int index = i;
            var row = CrewPanel.Row(section,10);
            CrewPanel.Add(row,new Label { Text=Titles[i], CustomMinimumSize=new(100,0) });
            Buttons[i] = CrewPanel.Btn(row, "", () => Listen(index));
            Buttons[i].SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            Buttons[i].ClipText = true;
        }
        var bottom = CrewPanel.Row(section,12);
        hint = CrewPanel.Add(bottom,new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new(0,36) },true);
        reset=CrewPanel.Btn(bottom, "恢复默认", () =>
        {
            Defaults.CopyTo(Keys, 0);
            Save();
        });
        section.VisibilityChanged += () => { listening = -1; if (section.IsVisibleInTree()) Refresh(); };
        tree.Root.FocusExited += LostFocus;
        var manager = NInputManager.Instance;
        if (manager != null) manager.InputRebound += Refresh;
        section.TreeExiting += () =>
        {
            LostFocus();
            tree.Root.FocusExited -= LostFocus;
            if (GodotObject.IsInstanceValid(manager)) manager!.InputRebound -= Refresh;
        };
        var values = Enum.GetValues<Slot>().Select(s => CrewPanel.Prefs.Keys.GetValueOrDefault(s, Defaults[(int)s])).ToArray();
        if (values.Distinct().Count()!=Keys.Length || values.Any(v=>!Enum.IsDefined(v.Code) ||
            v.Code is Key.None or Key.Escape || Modifier(v.Code)))
        {
            Show("按键无效，已用默认键。",true);
            return;
        }
        values.CopyTo(Keys,0);
        Refresh();
    }

    private static void Save()
    {
        CrewPanel.Prefs.Keys=Enum.GetValues<Slot>().Where(s=>Keys[(int)s]!=Defaults[(int)s]).ToDictionary(s=>s,s=>Keys[(int)s]);
        CrewPanel.Prefs.Save();
        Refresh();
    }

    private static void Show(string message, bool warning = false)
    {
        for (int i = 0; i < Keys.Length; i++)
            Buttons[i].TooltipText = Buttons[i].Text = i == listening ? "请按新键…" : Keys[i].Label;
        reset.Visible=!Keys.SequenceEqual(Defaults);
        hint.GetParent<Control>().Visible=message.Length>0 || reset.Visible;
        hint.Text = hint.TooltipText = message;
        hint.AddThemeColorOverride("font_color", warning ? CrewPanel.Warning : CrewPanel.Slate);
    }

    private static void Refresh()
    {
        listening = -1;
        for (int i = 0; i < Keys.Length; i++)
            if (Conflict(i, Keys[i]) is { } reason)
            {
                Show($"{Keys[i].Label} 已用于{reason}，此快捷键暂不可用。", true);
                return;
            }
        Show("");
    }

    private static void Listen(int index)
    {
        if (listening == index) { Refresh(); return; }
        tree.Root.GuiReleaseFocus();
        listening = index;
        Show("按下组合键，Esc 取消");
    }

    private static void Rebind(int index, Chord key, Key physical = Key.None)
    {
        listening = -1;
        if (Conflict(index, key, physical) is { } reason)
        {
            Show($"{key.Label} 已用于{reason}，请换一个键", true);
            return;
        }
        Keys[index] = key;
        Save();
    }

    private static bool Modifier(Key key) => key is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta;

    private static string? Conflict(int index, Chord key, Key physical = Key.None)
    {
        for (int i = 0; i < Keys.Length; i++)
            if (i != index && Keys[i] == key) return $"「{Titles[i]}」";
        Key code = key.Code;
        if (code == Key.F2) return "游戏反馈";
        if (code is Key.Apostrophe or Key.Asterisk or Key.Asciicircum or Key.Quoteleft ||
            (key.Shift && code == Key.Key8)) return "游戏控制台";
        if (key.Alt && code == Key.Enter) return "切换全屏";
        if (key.Alt && code is Key.F4 or Key.Tab) return "系统窗口操作";
        if (NGame.IsTrailerMode && code is Key.F1 or >= Key.F3 and <= Key.F7 or Key.F9 or Key.F10
            or Key.U or Key.Minus or Key.Equal or >= Key.Key0 and <= Key.Key9) return "游戏演示模式";

        // The game compares the base key even for modified presses (e.g. Ctrl+E).
        if (NInputManager.Instance is { } manager)
        {
            var names = manager.ControllerManager.InputType == InputType.KeyboardOnlyMode
                ? NInputManager.remappableKbOnlyInputs : NInputManager.remappableMKbInputs;
            foreach (var name in names)
                if (manager.GetCurrentHotkey(name) == code) return "游戏" + ActionLabel(name.ToString());
            if (manager.IsKbOnlyDirectionalKey(code)) return "键盘方向控制";
        }

        // Include live Godot actions registered by other mods. Editing-specific bindings
        // run only in focused text controls, where Handle always yields to Godot.
        foreach (var action in InputMap.GetActions())
        {
            string name = action.ToString();
            if (name.StartsWith("ui_text_", StringComparison.Ordinal) ||
                (name == "ui_accept" && index == (int)Slot.Chat && code == Key.Enter)) continue;
            foreach (var e in InputMap.ActionGetEvents(action))
            {
                if (e is not InputEventKey binding || (binding.Keycode != code &&
                    binding.PhysicalKeycode != (physical == Key.None ? code : physical))) continue;
                if ((!binding.CtrlPressed || key.Ctrl) && (!binding.AltPressed || key.Alt) &&
                    (!binding.ShiftPressed || key.Shift) && (!binding.MetaPressed || key.Meta))
                    return "操作「" + name + "」";
            }
        }
        return null;
    }

    private static string ActionLabel(string name) => "「" + (name switch
    {
        "ui_end_turn" => "结束回合", "ui_confirm" => "确认", "ui_cancel" => "取消",
        "ui_select" => "选择", "mega_view_map" => "查看地图", "mega_peek" => "查看战场",
        "mega_view_draw_pile" => "查看抽牌堆", "mega_view_discard_pile" => "查看弃牌堆",
        "mega_view_deck_and_tab_left" => "查看牌组", "mega_view_exhaust_pile_and_tab_right" => "查看消耗堆",
        "ui_up" or "ui_down" or "ui_left" or "ui_right" => "方向控制",
        _ when name.StartsWith("mega_select_card_") => "选择卡牌 " + name[17..],
        _ => name
    }) + "」";

    private static void LostFocus()
    {
        Consumed.Clear();
        CrewPanel.Expanded=false;
        CrewPanel.TeamPointer=null;
        if (listening >= 0) Refresh();
    }

    public static bool Handle(InputEventKey k)
    {
        if (tree == null) return false;
        Key code = k.Keycode == Key.None ? k.PhysicalKeycode : k.Keycode;
        if (code == Key.None) return false;
        if (!k.Pressed)
        {
            if (code==Keys[(int)Slot.Expand].Code) CrewPanel.Expanded=false;
            return Consumed.Remove(code);
        }
        if (k.Echo) return Consumed.Contains(code);
        var chord = new Chord(code, k.CtrlPressed, k.ShiftPressed, k.AltPressed, k.MetaPressed);
        int index = Array.IndexOf(Keys, chord);
        if (index < 0 && listening < 0) return false;
        var focus = tree.Root.GuiGetFocusOwner();
        if (!NGame.IsGameFocusedWindow() || NDevConsole.IsConsoleVisible || focus is LineEdit or TextEdit ||
            NGame.Instance is not { } game || game.Transition.InTransition || game.FeedbackScreen?.Visible == true ||
            NModalContainer.Instance?.OpenModal != null || NCapstoneContainer.Instance?.InUse == true)
        {
            if (listening >= 0) Refresh();
            return false;
        }
        if (listening >= 0 && hint.IsVisibleInTree())
        {
            Consumed.Add(code);
            if (code == Key.Escape) Refresh();
            else if (!Modifier(code)) Rebind(listening, chord, k.PhysicalKeycode);
            return true;
        }
        if (index < 0) return false;
        var slot = (Slot)index;
        if (slot==Slot.Expand && (!TeamChat.Available || CrewPanel.Hidden || !CrewPanel.Prefs.TeamStatus ||
            NRun.Instance==null || NOverlayStack.Instance?.ScreenCount>0)) return false;
        if (slot is Slot.Voice or Slot.Chat && !TeamChat.Available) return false;
        if (slot == Slot.Chat && (NOverlayStack.Instance?.ScreenCount > 0 ||
            (code == Key.Enter && focus != null))) return false;
        if (Conflict(index, chord, k.PhysicalKeycode) != null) return false;
        if (slot==Slot.Transfer && !CrewPanel.ToggleControl()) return false;
        Consumed.Add(code);
        switch (slot)
        {
            case Slot.Expand: CrewPanel.Expanded=true; break;
            case Slot.Panel: CrewPanel.Toggle(); break;
            case Slot.Hide: CrewPanel.HideAll(); break;
            case Slot.Chat: CrewPanel.FocusChat(); break;
            case Slot.Voice: CrewPanel.Dictate(); break;
        }
        return true;
    }
}
