using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace SpireCrew;

internal static class CrewWindows
{
    private const float Margin = 12;
    private static readonly Vector2 Edge = Vector2.One * Margin;
    private static readonly Dictionary<string, Floating> windows = [];
    private static Floating? active;
    private static bool leftDown;

    // Keep chat within its available space. Anchor the settings title independently of page height.
    // Logical width/height retain the user's preference when a smaller display forces a fit.
    internal readonly record struct Layout(float X, float Y, float Width, float Height);
    private static UiPreferences Prefs => CrewPanel.Prefs;

    public static void Bind(string id, Control window, Control handle, Control? resize, Func<Vector2> origin,
        Vector2 minSize, Vector2 initialSize)
    {
        if (windows.TryGetValue(id, out var old)) old.Detach();
        var item = windows[id] = new Floating(id, window, handle, resize, origin, minSize, initialSize);
        item.Attach();
    }

    public static void ToggleChatLock()
    {
        var item=windows["chat"];
        item.Finish();
        Prefs.ChatLocked=!Prefs.ChatLocked;
        if(Prefs.ChatLocked) Prefs.Windows["chat"]=item.Current;
        item.RefreshCursor();
        Prefs.Save();
    }

    public static void Reset()
    {
        active?.EndGesture();
        Prefs.Windows.Clear();
        Prefs.ChatLocked=false;
        foreach (var item in windows.Values)
        {
            if (!GodotObject.IsInstanceValid(item.Window)) continue;
            item.RefreshCursor();
            if (item.Window.IsInsideTree()) item.Arrange();
        }
        Prefs.Save();
    }

    public static void Tick()
    {
        bool pressed = Input.IsMouseButtonPressed(MouseButton.Left);
        bool clicked = pressed && !leftDown;
        leftDown = pressed;
        foreach (var item in windows.Values)
        {
            var window = item.Window;
            if (!GodotObject.IsInstanceValid(window) || !window.IsVisibleInTree())
            {
                item.WasVisible = false;
                item.Finish();
                continue;
            }
            // Buttons and text fields consume their own GuiInput.
            if (!item.WasVisible || (clicked && window.GetViewport().GuiGetHoveredControl() is { } hovered &&
                (hovered == window || window.IsAncestorOf(hovered)))) item.Raise();
            item.WasVisible = true;
            item.Arrange();
        }
    }

    private static Vector2 Fit(Vector2 requested, Vector2 minimum, Vector2 available, Vector2 scale)
        => requested.Min(available / scale).Max(minimum);

    private static float Ratio(float delta, float room, float prior)
        => room > 0 ? Math.Clamp(delta / room, 0, 1) : prior;

    private sealed class Floating(string id, Control window, Control handle, Control? resize,
        Func<Vector2> origin, Vector2 minimum, Vector2 initial)
    {
        public Control Window => window;
        public bool WasVisible;
        private bool Locked => resize!=null && Prefs.ChatLocked;
        public Layout Current
        {
            get
            {
                if (Prefs.Windows.TryGetValue(id,out var savedLayout)) return savedLayout;
                var anchor=origin();
                return new(anchor.X,anchor.Y,initial.X,initial.Y);
            }
        }
        private bool resizing, changed;
        private Vector2 startMouse, mouse, startPosition, startSize;
        private Window? focusWindow;

        public void Attach()
        {
            window.MouseFilter = handle.MouseFilter = Control.MouseFilterEnum.Stop;
            window.MouseForcePassScrollEvents = false;
            handle.GuiInput += MoveInput;
            if (resize != null)
            {
                resize.MouseFilter = Control.MouseFilterEnum.Stop;
                resize.GuiInput += ResizeInput;
            }
            RefreshCursor();
            if (window.IsInsideTree()) Arrange();
        }

        public void Detach()
        {
            Finish();
            if (GodotObject.IsInstanceValid(handle)) handle.GuiInput -= MoveInput;
            if (resize != null && GodotObject.IsInstanceValid(resize)) resize.GuiInput -= ResizeInput;
        }

        public void RefreshCursor()
        {
            handle.MouseDefaultCursorShape = Locked ? Control.CursorShape.Arrow : Control.CursorShape.Move;
            if (resize != null)
                resize.MouseDefaultCursorShape = Locked ? Control.CursorShape.Arrow : Control.CursorShape.Fdiagsize;
        }

        public void Raise()
        {
            var parent = window.GetParent();
            if (window.GetIndex() < parent.GetChildCount() - 1) parent.MoveChild(window, -1);
        }

        private void MoveInput(InputEvent ev) => Gesture(handle, false, ev);
        private void ResizeInput(InputEvent ev) => Gesture(resize!, true, ev);

        private Vector2 Pointer(Control source, InputEventMouse ev)
        {
            // GuiInput is local to a grip that moves along with the pointer.
            var canvas = source.GetGlobalTransformWithCanvas() * ev.Position;
            return window.GetParent<Control>().GetGlobalTransformWithCanvas().AffineInverse() * canvas;
        }

        private void Gesture(Control source, bool sizing, InputEvent ev)
        {
            if (ev is InputEventMouseMotion motion && active == this && resizing == sizing)
            {
                if (source is not BaseButton) source.AcceptEvent();
                Arrange(Pointer(source, motion));
                return;
            }
            if (ev is not InputEventMouseButton { ButtonIndex: MouseButton.Left } button) return;
            // A button may also open settings on a click. Its Stop filter blocks the game.
            if (source is not BaseButton) source.AcceptEvent();
            if (!button.Pressed)
            {
                Finish();
                return;
            }
            Raise();
            active?.Finish();
            if (Locked) return;
            resizing = sizing;
            changed = false;
            startMouse = mouse = Pointer(source, button);
            startPosition = window.Position;
            startSize = window.Size;
            active = this;
            focusWindow = window.GetWindow();
            focusWindow.FocusExited += Finish;
        }

        public void Finish()
        {
            if (active != this) return;
            EndGesture();
            if (changed) Prefs.Save();
        }

        public void EndGesture()
        {
            active = null;
            if (GodotObject.IsInstanceValid(focusWindow)) focusWindow.FocusExited -= Finish;
            focusWindow = null;
        }

        public void Arrange(Vector2? pointer = null)
        {
            if (pointer.HasValue) mouse = pointer.Value;
            var root = window.GetParent<Control>();
            var scale = window.Scale;
            if (scale.X <= 0 || scale.Y <= 0 || root.Size.X <= 0 || root.Size.Y <= 0) return;
            var available = (root.Size - Edge * 2).Max(Vector2.Zero);
            var pivot = window.PivotOffset * (Vector2.One - scale);
            var state = Current;
            bool dragging = active == this;
            var delta = dragging ? mouse - startMouse : Vector2.Zero;
            bool sizing = dragging && resizing;
            if (resize != null)
            {
                var preferred = sizing ? startSize + delta / scale : new Vector2(state.Width, state.Height);
                var limit = sizing ? available - (startPosition + pivot - Edge) : available;
                var target = Fit(preferred, minimum.Max(window.GetCombinedMinimumSize()), limit, scale);
                if (window.Size != target) window.Size = target;
            }
            var limitPosition = (available - window.Size * scale).Max(Vector2.Zero);
            // Keep the settings title and tabs stationary as the page grows downwards.
            var room = resize==null ? new Vector2(limitPosition.X,available.Y) : limitPosition;
            var ratio = new Vector2(state.X, state.Y).Clamp(Vector2.Zero, Vector2.One);
            if (dragging)
            {
                var offset = startPosition + pivot - Edge + (sizing ? Vector2.Zero : delta);
                ratio = new(Ratio(offset.X, room.X, ratio.X), Ratio(offset.Y, room.Y, ratio.Y));
                if (changed || !delta.IsZeroApprox())
                {
                    changed = true;
                    Prefs.Windows[id] = new(ratio.X, ratio.Y, sizing ? window.Size.X : state.Width,
                        sizing ? window.Size.Y : state.Height);
                }
            }
            var position = Edge + (ratio * room).Min(limitPosition) - pivot;
            if (id=="chat" && !dragging)
            {
                var local=root.GetGlobalTransformWithCanvas().AffineInverse();
                if (NMapScreen.Instance is {IsOpen:true} map)
                {
                    Avoid(map.GetNodeOrNull<Control>("%DrawButton"),45);
                    Avoid(map.GetNodeOrNull<Control>("Back"),60);
                }
                else Avoid(NCombatRoom.Instance?.Ui?.EnergyCounterContainer,90);

                void Avoid(Control? control,float gap)
                {
                    if (control==null || !control.IsVisibleInTree()) return;
                    var rect=local*control.GetGlobalTransformWithCanvas()*new Rect2(Vector2.Zero,control.Size);
                    if (rect.Grow(gap).Intersects(new Rect2(position,window.Size)))
                        position.Y=Math.Max(Margin,rect.Position.Y-window.Size.Y-gap);
                }
            }
            if (!window.Position.IsEqualApprox(position)) window.Position = position;
        }
    }
}
