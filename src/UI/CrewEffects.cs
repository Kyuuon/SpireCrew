using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static class CrewEffects
{
    private const Control.MouseFilterEnum PassThrough = Control.MouseFilterEnum.Ignore;
    private const int Lanes = 3;
    private sealed class Message(ulong playerId, Control box, Label name, Label body)
    {
        public readonly ulong PlayerId = playerId;
        public int Slot => CrewColors.Slot(PlayerId);
        public readonly Control Box = box;
        public readonly Label Name = name, Body = body;
        public Polygon2D? Tail;
        public Font? Face;
        public int Revision = -1;
        public int Lane, Font;
        public float Age, Lifetime, Width;
        public Control? Hitbox;
        public NCombatRoom? Room;
        public bool Above;
    }

    private static readonly List<Message> ribbons = [], bubbles = [];
    private static readonly List<Rect2> occupied = [];
    private static Control canvas = null!;
    private static Message? dragging;
    private static Vector2 grab;

    public static void Build(Control root)
    {
        Clear();
        canvas = new Control { Name = "TeamSpeech", MouseFilter = PassThrough, ClipContents = true };
        root.AddChild(canvas);
        canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }

    private static Label Text(Control parent, string text)
    {
        var label = new Label { Text = text, MouseFilter = PassThrough };
        parent.AddChild(label);
        return label;
    }

    private static Message Create(ulong playerId, string name, string text, bool bubble)
    {
        Control box = bubble ? new Panel() : new Control();
        box.MouseFilter = PassThrough;
        box.Visible = false;
        canvas.AddChild(box);
        var m = new Message(playerId, box, Text(box,name), Text(box,text));
        m.Name.ClipText = true;
        m.Name.MaxLinesVisible = 1;
        m.Name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        if (bubble)
        {
            box.AddThemeStyleboxOverride("panel",CrewPanel.SpeechGlass);
            m.Tail = new Polygon2D { Polygon = [new(-9,-1), new(9,-1), new(0,10)] };
            box.AddChild(m.Tail);
            m.Body.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            m.Body.MaxLinesVisible = 3;
            m.Body.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            m.Body.ClipText = true;
            m.Lifetime = Math.Clamp(3.8f + text.Length * .093f, 4.5f, 10f);
            box.MouseDefaultCursorShape = Control.CursorShape.Move;
            box.GuiInput += e => {
                if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true, AltPressed: true }) return;
                dragging = m;
                grab = canvas.GetLocalMousePosition() - box.Position;
                box.AcceptEvent();
            };
        }
        Layout(m);
        return m;
    }

    private static void Layout(Message m)
    {
        m.Font = CrewPanel.FontSize;
        m.Width = canvas.Size.X;
        m.Face = CrewPanel.ChatFont;
        m.Name.AddThemeFontOverride("font",m.Face);
        m.Body.AddThemeFontOverride("font",m.Face);
        m.Name.AddThemeFontSizeOverride("font_size",m.Font);
        m.Body.AddThemeFontSizeOverride("font_size",m.Font);
        var font = m.Face;
        var name = font.GetStringSize(m.Name.Text,fontSize:m.Font);
        float maxWidth = Math.Min(Math.Max(150,m.Width-54),Math.Max(150,17*m.Font));
        float nameWidth = Math.Min(Math.Min(12*m.Font,maxWidth),MathF.Ceiling(name.X)+4);
        m.Name.Size = new(nameWidth,MathF.Ceiling(Math.Max(font.GetHeight(m.Font),name.Y)));
        if (m.Tail == null)
        {
            m.Body.ResetSize();
            m.Body.Position = new(m.Name.Size.X + 14, 0);
            m.Box.Size = new(m.Body.Position.X + m.Body.Size.X, Math.Max(m.Name.Size.Y,m.Body.Size.Y));
            return;
        }
        float width = Math.Clamp(font.GetStringSize(m.Body.Text,fontSize:m.Font).X + 4,
            Math.Max(148,nameWidth),maxWidth);
        m.Name.Position = new(14,7);
        m.Body.Position = new(14,8 + m.Name.Size.Y);
        // A clipped, wrapping Godot Label may report just one pixel of minimum
        // height. Shape against the actual width before reserving up to 3 lines.
        m.Body.Size = new(width,1);
        var lines = Math.Clamp(m.Body.GetLineCount(),1,m.Body.MaxLinesVisible);
        var height = Math.Max(font.GetHeight(m.Font),m.Body.GetLineHeight());
        m.Body.Size = new(width,MathF.Ceiling(height*lines + m.Body.GetThemeConstant("line_spacing")*(lines-1)+3));
        m.Box.Size = new(width+28, m.Body.Position.Y + m.Body.Size.Y + 11);
    }

    public static void Display(ulong playerId,string name,string text)
    {
        if (CrewPanel.Hidden || !GodotObject.IsInstanceValid(canvas)) return;
        name = name.ReplaceLineEndings(" ").Trim();
        if (name.Length > 48) name = SpireCrewMod.Clip(name,47) + "…";
        text = text.ReplaceLineEndings(" ").Trim();
        if (text.Length == 0) return;
        if (CrewPanel.Danmaku)
        {
            var m = Create(playerId,name,text,false);
            Span<float> next = stackalloc float[Lanes];
            next.Fill(canvas.Size.X+6);
            foreach (var other in ribbons)
                next[other.Lane] = Math.Max(next[other.Lane],other.Box.Position.X + other.Box.Size.X + 90);
            for (int i=1; i<Lanes; i++) if (next[i] < next[m.Lane]) m.Lane = i;
            m.Box.Position = new(next[m.Lane],0);
            if (next[m.Lane] > canvas.Size.X * 2.1f || ribbons.Count >= 15) m.Box.QueueFree();
            else ribbons.Add(m);
        }
        if (!CrewPanel.Bubbles) return;
        var old = bubbles.FindIndex(m => m.PlayerId == playerId);
        if (old >= 0) Remove(bubbles,old);
        if (bubbles.Count >= 5) Remove(bubbles,0);
        bubbles.Add(Create(playerId,name,text,true));
    }

    private static Vector2 Anchor(Message m)
    {
        var room = NRun.Instance is { } scene && scene.IsNodeReady() ? scene.CombatRoom : null;
        if (room != m.Room || !GodotObject.IsInstanceValid(m.Hitbox) || !m.Hitbox!.IsVisibleInTree())
        {
            m.Room = room;
            var player = RunManager.Instance.DebugOnlyGetState()?.GetPlayer(m.PlayerId);
            m.Hitbox = room?.GetCreatureNode(player?.Creature)?.Hitbox;
            m.Above = m.Hitbox?.IsVisibleInTree() == true;
            if (!m.Above && player != null && NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is { } team)
                for (int i=0; i<team.GetChildCount(); i++)
                    if (team.GetChild(i) is NMultiplayerPlayerState row && row.Player == player)
                    {
                        m.Hitbox = row.Hitbox;
                        break;
                    }
        }
        if (m.Hitbox is { } hit && hit.IsVisibleInTree())
        {
            var point = hit.Size * (m.Above ? new Vector2(.5f,-.38f) : new Vector2(1,.5f));
            return canvas.GetGlobalTransformWithCanvas().AffineInverse() * (hit.GetGlobalTransformWithCanvas() * point);
        }
        m.Above = false;
        return new(12,canvas.Size.Y * (.2f + (m.PlayerId%5)*.12f));
    }

    private static Vector2 Separate(Vector2 pos, Vector2 size, Vector2 max)
    {
        var best = pos;
        float score = float.PositiveInfinity;
        void Consider(Vector2 candidate)
        {
            candidate = candidate.Clamp(Vector2.One*10,max);
            float cost = candidate.DistanceSquaredTo(pos);
            if (cost >= score) return;
            var box = new Rect2(candidate,size);
            foreach (var other in occupied) cost += box.Intersection(other.Grow(6)).Area*100;
            if (cost < score) { score = cost; best = candidate; }
        }
        Consider(pos);
        if (score == 0) return pos;
        foreach (var r in occupied)
        {
            Consider(new(pos.X,r.Position.Y-size.Y-8));
            Consider(new(pos.X,r.End.Y+8));
            Consider(new(r.End.X+8,pos.Y));
            Consider(new(r.Position.X-size.X-8,pos.Y));
        }
        return best;
    }

    private static void Place(Message m, Vector2 area, float dt, bool alt)
    {
        var box = m.Box;
        var size = box.Size;
        var tip = Anchor(m);
        var origin = tip + (m.Above ? new Vector2(-size.X/2, -size.Y-17) : new Vector2(20,-size.Y/2));
        var offset = CrewPanel.Prefs.BubbleOffsets.GetValueOrDefault(m.Slot);
        var target = origin + (offset is [var x,var y] ? new Vector2(x,y)*area : Vector2.Zero);
        var max = (area-size-Vector2.One*10).Max(Vector2.One*10);
        if (dragging == m)
        {
            target = (canvas.GetLocalMousePosition()-grab).Clamp(Vector2.One*10,max);
            if (!Input.IsMouseButtonPressed(MouseButton.Left))
            {
                var v = (target-origin)/area;
                CrewPanel.Prefs.BubbleOffsets[m.Slot] = [v.X,v.Y];
                dragging = null;
                CrewPanel.Prefs.Save();
            }
        }
        else target = Separate(target.Clamp(Vector2.One*10,max),size,max);
        occupied.Add(new Rect2(target,size));
        box.MouseFilter = alt || dragging == m ? Control.MouseFilterEnum.Stop : PassThrough;
        if (dragging != m && box.Visible && box.Position.DistanceSquaredTo(target) < 240*240)
            target = box.Position.Lerp(target,1-MathF.Exp(-16*dt));
        box.Position = target;
        var local = tip-box.Position;
        m.Tail!.Visible = m.Above
            ? local.X > -18 && local.X < size.X+18 && local.Y >= size.Y && local.Y-size.Y < 75
            : local.Y > -18 && local.Y < size.Y+18 && local.X < 0 && local.X > -75;
        m.Tail.Position = m.Above ? new(Math.Clamp(local.X,22,size.X-22),size.Y) : new(0,Math.Clamp(local.Y,18,size.Y-18));
        m.Tail.Rotation = m.Above ? 0 : Mathf.Pi/2;
    }

    public static void Tick()
    {
        if (ribbons.Count + bubbles.Count == 0) return;
        if (CrewPanel.Hidden || !GodotObject.IsInstanceValid(canvas)) { Clear(); return; }
        var area = canvas.Size;
        if (area.X <= 0 || area.Y <= 0) return;
        var dt = Math.Clamp((float)canvas.GetProcessDeltaTime(),0,.1f);
        var alt = Input.IsKeyPressed(Key.Alt);
        occupied.Clear();
        Animate(ribbons,area,dt,alt);
        Animate(bubbles,area,dt,alt);
    }

    private static void Animate(List<Message> list,Vector2 area,float dt,bool alt)
    {
        for (int i=list.Count-1; i>=0; i--)
        {
            var m = list[i];
            var box = m.Box;
            var bubble = m.Tail != null;
            if (!(bubble ? CrewPanel.Bubbles : CrewPanel.Danmaku)) { Remove(list,i); continue; }
            if (m.Font != CrewPanel.FontSize || m.Width != area.X || m.Face != CrewPanel.ChatFont) Layout(m);
            if (dragging != m) m.Age += dt;
            float opacity = Math.Min(1,m.Age/.16f);
            if (bubble)
            {
                if (m.Age >= m.Lifetime) { Remove(list,i); continue; }
                Place(m,area,dt,alt);
                opacity = Math.Min(opacity,(m.Lifetime-m.Age)/.35f);
            }
            else
            {
                var left = box.Position.X - dt * Math.Max(145,area.X/6.8f);
                if (left + box.Size.X < -8) { Remove(list,i); continue; }
                var step = 1.6f*m.Font+6;
                box.Position = new(left,Math.Min(area.Y-Lanes*step,area.Y*CrewPanel.Prefs.DanmakuHeight/100)+m.Lane*step);
            }
            box.Modulate = new Color(1,1,1,opacity);
            if (m.Tail != null) m.Tail.Color=CrewPanel.SpeechGlass.BgColor;
            if (m.Revision != CrewColors.Revision)
            {
                m.Revision = CrewColors.Revision;
                CrewColors.Outline(m.Name);
                CrewColors.Outline(m.Body);
                m.Name.AddThemeColorOverride("font_color",CrewColors.Name(m.Slot));
                m.Body.AddThemeColorOverride("font_color",CrewColors.Body(m.Slot));
            }
            box.Visible = true;
        }
    }

    private static void Remove(List<Message> list,int index)
    {
        var m = list[index];
        if (dragging == m) dragging = null;
        if (GodotObject.IsInstanceValid(m.Box)) m.Box.QueueFree();
        list.RemoveAt(index);
    }

    public static void Clear()
    {
        while (ribbons.Count > 0) Remove(ribbons,0);
        while (bubbles.Count > 0) Remove(bubbles,0);
    }
}
