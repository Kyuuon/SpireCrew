using Godot;

namespace SpireCrew;

internal static partial class CrewPanel
{
    internal static readonly Color Ink = new("fff7e7"), Slate = new("d1d5d7"), Amber = new("ffc465"), Warning = new("ffb282");
    private static readonly Color Rim = new("fff3d781"), Shadow = new("131b24");
    private static readonly string[] PageTitles = ["队友", "显示", "配色", "按键"];
    private static int selectedTab;
    private static PanelContainer sheet = null!;
    private static Tween? reveal;

    private static void RevealSheet()
    {
        reveal?.Kill();
        sheet.Modulate = new Color(1,1,1,.54f);
        reveal = sheet.CreateTween().SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Quad);
        reveal.TweenProperty(sheet, "modulate:a", 1f, .13);
    }

    private static StyleBoxFlat Wash(string color, int px = 8, int py = 5, int radius = 2)
    {
        var box = new StyleBoxFlat {
            BgColor = new(color), ContentMarginLeft = px, ContentMarginRight = px,
            ContentMarginTop = py, ContentMarginBottom = py
        };
        box.SetCornerRadiusAll(radius);
        return box;
    }

    private static Texture2D Dial(int size)
    {
        return new GradientTexture2D {
            Width = size, Height = size, Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new(.5f,.5f), FillTo = new(1,.5f),
            Gradient = new Gradient {
                Offsets = [0,.48f,.56f,.76f,.86f,1],
                Colors = [Amber,Amber,Shadow,Ink,Ink,Colors.Transparent]
            }
        };
    }

    internal static StyleBoxFlat SpeechGlass { get; private set; } = null!;
    internal static readonly Color TextOutline = new("14202cfa");

    private static Theme GlassTheme()
    {
        SpeechGlass=Wash("131b24",9,6,3);
        SpeechGlass.SetBorderWidthAll(1);
        SpeechGlass.ShadowSize=4;
        SpeechGlass.ShadowOffset=new(0,2);
        var ui = new Theme { DefaultFont=regular, DefaultFontSize=18 };
        foreach (string type in new[]{"Button","OptionButton","LineEdit","PopupMenu","Label","TooltipLabel"})
        {
            ui.SetColor("font_color",type,Ink);
            ui.SetColor("font_hover_color",type,Amber);
            ui.SetColor("font_focus_color",type,Ink);
            ui.SetColor("font_pressed_color",type,Amber);
            ui.SetColor("font_hover_pressed_color",type,Amber);
            ui.SetColor("font_disabled_color",type,new Color("bdc2c5ac"));
            ui.SetColor("font_placeholder_color",type,Slate);
            ui.SetColor("font_outline_color",type,new Color("0b1016ae"));
            ui.SetConstant("outline_size",type,2);
        }
        foreach (string type in new[]{"Button","OptionButton","LineEdit"})
        {
            var normal=Wash("c7d7ec17");
            var active=Wash("ffc46520");
            active.BorderWidthBottom=2;
            active.BorderColor=Amber;
            ui.SetStylebox("normal",type,normal);
            ui.SetStylebox("disabled",type,Wash("ffffff09"));
            ui.SetStylebox("read_only",type,normal);
            ui.SetStylebox("hover",type,Wash("fff4cf22"));
            ui.SetStylebox("pressed",type,active);
            ui.SetStylebox("hover_pressed",type,active);
            ui.SetStylebox("focus",type,active);
        }
        ui.SetColor("caret_color","LineEdit",Amber);
        ui.SetColor("selection_color","LineEdit",new("e8993d72"));
        ui.SetColor("clear_button_color","LineEdit",Slate);
        ui.SetColor("clear_button_color_pressed","LineEdit",Amber);
        ui.SetConstant("modulate_arrow","OptionButton",1);
        ui.SetConstant("arrow_margin","OptionButton",7);
        var popup = Wash("161f29ec",8,6);
        popup.SetBorderWidthAll(1);
        popup.BorderColor=Rim;
        popup.ShadowColor=new("07111e49");
        popup.ShadowSize=6;
        foreach(string type in new[]{"PopupMenu","PopupPanel","TooltipPanel"}) ui.SetStylebox("panel",type,popup);
        ui.SetFontSize("font_size","TooltipLabel",16);
        ui.SetStylebox("hover","PopupMenu",Wash("ffc46528"));
        ui.SetConstant("v_separation","PopupMenu",9);
        ui.SetStylebox("slider","HSlider",Wash("dce8ee58",1,2));
        ui.SetStylebox("grabber_area","HSlider",Wash("ffc465",1,2));
        ui.SetStylebox("grabber_area_highlight","HSlider",Wash("ffd68d",1,2));
        ui.SetIcon("grabber","HSlider",Dial(17));
        ui.SetIcon("grabber_highlight","HSlider",Dial(19));
        ui.SetStylebox("scroll","VScrollBar",Wash("1d2a360c",4,0));
        ui.SetStylebox("grabber","VScrollBar",Wash("fff4d978",4,3));
        ui.SetStylebox("grabber_highlight","VScrollBar",Wash("ffc465cf",4,3));
        return ui;
    }

    private static void DrawGlass()
    {
        // Only the window's own geometry is blended. No full-screen overlay or scene capture.
        float w=sheet.Size.X,h=sheet.Size.Y;
        if (w<20 || h<20) return;
        Vector2[] outline=[new(0,8),new(8,0),new(w,0),new(w,h-8),new(w-8,h),new(0,h)];
        var top=new Color("273342",.46f+Prefs.Opacity*.005f);
        var bottom=new Color("0f151e",.39f+Prefs.Opacity*.005f);
        sheet.DrawPolygon(outline,[top,top,top,bottom,bottom,bottom]);
        sheet.DrawPolyline([..outline,outline[0]],Rim,1.15f,true);
        sheet.DrawLine(new(15,46),new(w-15,46),new Color("fff4db52"),1,true);
        sheet.DrawLine(new(w/2-19,46),new(w/2+19,46),Amber,2.3f,true);
    }

    private static Color DrawDial(Button b,Vector2 c,float radius,bool active=false)
    {
        var edge=active || b.IsHovered() ? Amber : Rim;
        b.DrawCircle(c,radius,active ? new("ed9e32f2") : new("18222cd4"),true,-1,true);
        b.DrawCircle(c,radius,edge,false,1.5f,true);
        if (active) b.DrawCircle(c,radius-3,new("fff4d4c9"),false,1,true);
        return active ? Shadow : b.IsHovered() ? Amber : Ink;
    }

    private static Button IconButton(Node parent, string name, int size, Action click)
    {
        var b=Btn(parent,"",click);
        b.TooltipText=name;
        b.CustomMinimumSize=new(size,size);
        b.SizeFlagsHorizontal=b.SizeFlagsVertical=Control.SizeFlags.ShrinkCenter;
        var clear=new StyleBoxEmpty();
        foreach (string state in new[]{"normal","hover","pressed","hover_pressed","focus"})
            b.AddThemeStyleboxOverride(state,clear);
        b.MouseEntered+=b.QueueRedraw;
        b.MouseExited+=b.QueueRedraw;
        return b;
    }

    private static Button Tab(Node parent,int index)
    {
        var b=IconButton(parent,PageTitles[index],48,()=>ShowPage(index));
        b.Draw+=()=>
        {
            bool current=selectedTab==index;
            var c=b.Size/2f;
            var color=DrawDial(b,c,21,current);
            if (index>0) b.DrawLine(c+new Vector2(0,-29),c+new Vector2(0,-22),Rim,1.2f,true);
            if (index<3) b.DrawLine(c+new Vector2(0,22),c+new Vector2(0,29),Rim,1.2f,true);
            if (current)
                b.DrawColoredPolygon([c+new Vector2(29,0),c+new Vector2(37,-6),c+new Vector2(37,6)],Amber);
            void Line(params Vector2[] offsets) => b.DrawPolyline(offsets.Select(p=>c+p).ToArray(),color,2.1f,true);
            void Dot(float x,float y,float r) => b.DrawCircle(c+new Vector2(x,y),r,color,true,-1,true);
            switch(index)
            {
                case 0:
                    Dot(-3,-5,4.2f);
                    Dot(6,-4,3.2f);
                    b.DrawColoredPolygon([c+new Vector2(-11,8),c+new Vector2(-10,4),c+new Vector2(-7,1),
                        c+new Vector2(1,1),c+new Vector2(4,4),c+new Vector2(5,8)],color);
                    Line(new(5,1),new(8,2),new(10,5),new(10,7),new(7,7));
                    break;
                case 1:
                    Line(new(-11,0),new(-6,-5),new(0,-7),new(6,-5),new(11,0),new(6,5),new(0,7),new(-6,5),new(-11,0));
                    Dot(0,0,3.5f);
                    break;
                case 2:
                    b.DrawArc(c,10,Mathf.Pi*.48f,Mathf.Tau+.17f,36,color,2,true);
                    Line(new(10,1),new(9,3),new(5,3),new(3,5),new(3,9),new(1,10),new(-1,10));
                    Dot(-5,3,1.7f); Dot(-5,-3,1.7f); Dot(0,-6,1.7f); Dot(5,-3,1.7f);
                    break;
                case 3:
                    Line(new(-11,-7),new(11,-7),new(11,7),new(-11,7),new(-11,-7));
                    for(int x=-7;x<=7;x+=5) { Dot(x,-3,1.1f); Dot(x,0,1.1f); }
                    Line(new(-5,4),new(5,4));
                    break;
            }
        };
        return b;
    }

    private static Button RoundAction(Node parent,string hint,string symbol,Action action)
    {
        var b=IconButton(parent,hint,30,action);
        b.Draw+=()=>
        {
            var c=b.Size/2f;
            var fg=DrawDial(b,c,12.8f);
            void Segment(float x,float y) => b.DrawLine(c-new Vector2(x,y),c+new Vector2(x,y),fg,1.9f,true);
            if (symbol=="x") { Segment(4.6f,4.6f); Segment(4.6f,-4.6f); }
            else if (symbol=="back") b.DrawPolyline([c+new Vector2(2,-5),c-new Vector2(3,0),c+new Vector2(2,5)],fg,2,true);
            else { Segment(5.6f,0); if (symbol=="+") Segment(0,5.6f); }
        };
        return b;
    }
}
