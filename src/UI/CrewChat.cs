using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace SpireCrew;

internal static partial class CrewPanel
{
    private record Message(ulong? Speaker,string Name,string Text,ulong At);
    private static readonly Queue<Message> lines = new(), records=new();
#if CREW_SMOKE
    internal static string Transcript => string.Join("\n",lines.Select(line=>line.Text));
#endif
    private static readonly List<RichTextLabel> recent=[];
    private static RichTextLabel history = null!;
    private static Control resize=null!;
    private static Control stream=null!, scrollback=null!;
    private static HBoxContainer compose=null!;
    private static Button gear=null!, handBack=null!, channel=null!;
    private static bool events;
    private static LineEdit input=null!;
    private static int colorVersion;
    private static ulong hoverUntil;
    private static Vector2 beforeDrag;
    private static Message? voiceMessage;
    internal static RichTextLabel LogArea(Node parent)
    {
        var item=Add(parent,new RichTextLabel { BbcodeEnabled=false,ScrollActive=false,MouseFilter=Control.MouseFilterEnum.Ignore,
            AutowrapMode=TextServer.AutowrapMode.WordSmart });
        item.AddThemeConstantOverride("line_separation",0);
        CrewColors.Outline(item);
        item.AddThemeStyleboxOverride("normal",new StyleBoxEmpty());
        return item;
    }
    private static void BuildChat()
    {
        chat=Add(root,new PanelContainer { Name="TeamChat",Visible=false });
        chat.AddThemeStyleboxOverride("panel",new StyleBoxEmpty());
        var col=Add(chat,new VBoxContainer { MouseFilter=Control.MouseFilterEnum.Ignore });
        col.AddThemeConstantOverride("separation",2);
        stream=Add(col,new Control { ClipContents=true,SizeFlagsVertical=Control.SizeFlags.ExpandFill,MouseFilter=Control.MouseFilterEnum.Ignore });
        for(int i=0;i<4;i++) recent.Add(LogArea(stream));
        scrollback=Add(col,new Control { Visible=false,SizeFlagsVertical=Control.SizeFlags.ExpandFill,MouseFilter=Control.MouseFilterEnum.Ignore });
        history=LogArea(scrollback);
        history.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        history.Name="History";
        history.AddThemeStyleboxOverride("normal",SpeechGlass);
        history.ScrollActive=history.ScrollFollowing=history.SelectionEnabled=true;
        history.MouseFilter=Control.MouseFilterEnum.Stop;
        compose=Row(col,0);
        compose.MouseFilter=Control.MouseFilterEnum.Ignore;
        channel=Btn(compose,"队伍",()=>{
            events=!events;
            channel.Text=events ? "记录" : "队伍";
            RepaintHistory();
            FocusChat();
        });
        channel.TooltipText="切换队伍对话和战局记录";
        channel.AddThemeFontSizeOverride("font_size",16);
        channel.Visible=false;
        handBack=Btn(compose,"",()=>Transfer(Manual.Slot));
        handBack.AddThemeStyleboxOverride("normal",SpeechGlass);
        handBack.AddThemeColorOverride("font_color",Amber);
        handBack.AddThemeFontSizeOverride("font_size",16);
        handBack.Visible=false;
        input=Edit(compose,"",300);
        input.Name="Message";
        input.PlaceholderText=ChatHint;
        CrewColors.Outline(input);
        var clear=Wash("00000000");
        foreach(var state in new[]{"normal","focus","hover"}) input.AddThemeStyleboxOverride(state,clear);
        compose.Draw+=()=>
        {
            if(!input.Visible) return;
            compose.DrawStyleBox(SpeechGlass,new Rect2(Vector2.Zero,compose.Size));
            if(input.HasFocus()) compose.DrawLine(new(1,compose.Size.Y-1),compose.Size-Vector2.One,Amber,1.5f,true);
        };
        input.FocusEntered+=compose.QueueRedraw;
        input.FocusExited+=compose.QueueRedraw;
        input.VisibilityChanged+=compose.QueueRedraw;
        input.TextSubmitted+=_=>Submit();
        input.FocusExited+=()=>{ transient=false; hoverUntil=0; };
        gear=IconButton(compose,"设置",36,()=>{ if (beforeDrag.DistanceTo(chat.Position)<4 || !gear.IsHovered()) Toggle(); });
        gear.Name="Settings";
        gear.Alignment=HorizontalAlignment.Right;
        gear.ButtonDown+=()=>beforeDrag=chat.Position;
        gear.Draw+=DrawGear;
        gear.AddThemeColorOverride("font_color",Ink);
        gear.AddThemeConstantOverride("outline_size",4);
        gear.AddThemeColorOverride("font_outline_color",TextOutline);
        resize=Add(compose,new Control {Name="Resize",CustomMinimumSize=new(18,0)});
        resize.Draw+=()=>
        {
            var corner=resize.Size-new Vector2(4,5);
            foreach(int d in new[]{6,12}) resize.DrawLine(corner-new Vector2(d,0),corner-new Vector2(0,d),Slate,1.4f,true);
        };
        resize.TooltipText="拖动缩放";
        CrewWindows.Bind("chat",chat,gear,resize,()=>new(0,editable ? .985f : .70f),new(275,125),new(462,196));
        chat.MouseFilter=Control.MouseFilterEnum.Ignore;
    }

    private static void DrawGear()
    {
        var c=new Vector2(18,gear.Size.Y/2);
        var ink=gear.IsHovered()?Amber:Ink;
        for(int i=0;i<8;i++)
        {
            var d=Vector2.Right.Rotated(i*Mathf.Pi/4);
            gear.DrawLine(c+6*d,c+9*d,ink,3.1f,true);
        }
        gear.DrawCircle(c,5.6f,ink,false,3.6f,true);
    }

    private static void Submit()
    {
        if (!TeamChat.Available) return;
        if (input.Text.Trim().Length!=0) TeamChat.Send(input.Text);
        input.Clear();
        input.ReleaseFocus();
        transient=false;
        hoverUntil=0;
    }

    public static void FocusChat()
    {
        if (!TeamChat.Available) return;
        input.PlaceholderText=ChatHint;
        Hidden=false;
        transient=true;
        UpdateChat();
        chat.MoveToFront();
        input.GrabFocus();
    }

    public static void Toast(string line)
    {
        voiceMessage=new(null,"",SpireCrewMod.Clip(line,110),Time.GetTicksMsec());
        if (root!=null) PaintStream();
    }

    internal static void SystemLine(string text)
    {
        if (records.Count>=80) records.Dequeue();
        records.Enqueue(new(null,"",text,Time.GetTicksMsec()));
        if (root!=null && scrollback.Visible && events) RepaintHistory();
    }

    public static void OnLine(ulong speaker,string name,string text)
    {
        if (lines.Count>=80) lines.Dequeue();
        lines.Enqueue(new(speaker,name,text,Time.GetTicksMsec()));
        if (root==null || Hidden) return;
        voiceMessage=null;
        PaintStream();
        if (scrollback.Visible) RepaintHistory();
        CrewEffects.Display(speaker,name,text);
    }

    // Never parse user or model text as BBCode.
    private static void Render(RichTextLabel view,Message message)
    {
        int slot=message.Speaker is {} id ? CrewColors.Slot(id) : CrewColors.SystemSlot;
        WriteMessage(view,slot,message.Name,message.Text);
    }
    internal static void WriteMessage(RichTextLabel view,int slot,string name,string text)
    {
        if (name!="")
        {
            view.PushColor(CrewColors.Name(slot));
            view.AddText(name+"：");
            view.Pop();
        }
        view.PushColor(CrewColors.Body(slot));
        view.AddText(text);
        view.Pop();
    }
    private static void PaintStream()
    {
        colorVersion=CrewColors.Revision;
        int i=0;
        if (voiceMessage!=null) Paint(voiceMessage);
        foreach (var message in lines.Reverse().Take(recent.Count-i)) Paint(message);
        for (;i<recent.Count;i++) recent[i].Visible=false;
        void Paint(Message m)
        {
            var label=recent[i++];
            label.Clear();
            label.SetMeta("at",(long)m.At);
            Render(label,m);
            label.Visible=true;
        }
        LayoutStream();
    }
    private static void LayoutStream()
    {
        if (scrollback.IsVisibleInTree())
        {
            history.OffsetTop=Math.Max(0,scrollback.Size.Y-history.GetContentHeight()-SpeechGlass.GetMinimumSize().Y-2);
            return;
        }
        if (!stream.IsVisibleInTree() || stream.Size.X<=0) return;
        // Leave room for the map's left-hand controls. Move the live text,
        // not the saved window or its handle.
        float left=NMapScreen.Instance is { IsOpen:true } ? Math.Max(0,68-stream.GlobalPosition.X) : 0;
        float width=Math.Max(1,stream.Size.X-left);
        float y=stream.Size.Y-4;
        float floor=Math.Max(0,y-(FontSize*1.55f+4)*recent.Count);
        long now=(long)Time.GetTicksMsec();
        foreach (var v in recent)
        {
            if (!v.Visible) continue;
            long age=now-v.GetMeta("at").AsInt64();
            if (age>10000) { v.Visible=false; continue; }
            if (y<=floor) { v.Position=new(0,-v.Size.Y-10); continue; }
            if (v.Size.X!=width) v.Size=new(width,2);
            float h=v.GetContentHeight()+Math.Max(5,FontSize*.25f);
            v.Size=new(width,h);
            if(y-h < floor-6 && y<stream.Size.Y-4) { v.Position=new(0,-v.Size.Y-10); y=0; continue; }
            y-=h;
            v.Position=new(left,y);
            float alpha=Math.Clamp((10000-age)/750f,0,1);
            v.Modulate=new Color(1,1,1,alpha);
        }
    }
    private static void Repaint()
    {
        PaintStream();
        if (scrollback.Visible) RepaintHistory();
    }
    private static void RepaintHistory()
    {
        var bar=history.GetVScrollBar();
        bool follow=bar.Value+bar.Page>=bar.MaxValue-3;
        double position=bar.Value;
        history.Clear();
        bool first=true;
        foreach (var message in events ? records : lines)
        {
            if (!first) history.Newline();
            first=false;
            Render(history,message);
        }
        if (follow) history.ScrollToLine(Math.Max(0,history.GetLineCount()-1));
        else bar.Value=position;
    }

    private static void UpdateChat()
    {
        if (!TeamChat.Available) transient=false;
        chat.Visible=!Hidden && TeamChat.Available && (Prefs.Chat || transient);
        if (!chat.Visible) return;
        ulong now=Time.GetTicksMsec();
        var mouse=chat.GetLocalMousePosition();
        if (mouse.X>=0 && mouse.X<chat.Size.X && mouse.Y>=chat.Size.Y-38 && mouse.Y<chat.Size.Y)
            hoverUntil=now+460;
        bool open=transient || input.HasFocus();
        bool hud=editable || open || now<hoverUntil;
        int slot=Manual.Slot;
        handBack.Visible=slot!=0 && !open;
        if (handBack.Visible)
        {
            handBack.Text=$"{Crew.Name(slot)} · 交还";
            handBack.TooltipText=$"切回自己  {CrewKeys.SwitchKey}";
        }
        input.Visible=gear.Visible=hud;
        channel.Visible=open && Prefs.Chat;
        compose.Visible=hud || handBack.Visible;
        compose.CustomMinimumSize=new(0,36);
        resize.Visible=open && !Prefs.ChatLocked;
        bool showLog=Prefs.Chat && open && (lines.Count>0 || records.Count>0);
        if (showLog && !scrollback.Visible) RepaintHistory();
        scrollback.Visible=showLog;
        stream.Visible=!showLog;
        if (colorVersion!=CrewColors.Revision) Repaint();
        gear.TooltipText=$"设置  {CrewKeys.PanelKey}    拖动移动";
    }
    private static string ChatHint => Prefs.ShareChat ? "队伍 · 真人和 Agent 可见" : "队伍 · 仅真人可见";
}
