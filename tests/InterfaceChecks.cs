using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireCrew;

// The hidden sandbox can lose OS focus between frames. Only while dispatching
// a synthetic key, model a foreground game without focusing the user's window.
[HarmonyPatch(typeof(NGame),nameof(NGame.IsGameFocusedWindow))]
internal static class TestKeyboard
{
    [ThreadStatic] private static bool injecting;

    private static void Postfix(ref bool __result)
    {
        if (injecting) __result=true;
    }

    public static void Press(Key key, uint unicode=0,bool ctrl=false)
    {
        var viewport=NGame.Instance!.GetViewport();
        if (!NGame.IsGameFocusedWindow()) GD.Print($"[CrewTest] Simulated foreground for {key}");
        injecting=true;
        try
        {
            foreach (bool down in new[]{true,false})
                viewport.PushInput(new InputEventKey{ Keycode=key,PhysicalKeycode=key,CtrlPressed=ctrl,Pressed=down,Unicode=down ? unicode : 0 },true);
        }
        finally { injecting=false; }
    }
}

internal static partial class CrewPanel
{
    // Sandbox-only controls, excluded from the distribution.
    internal static async Task CheckInterface()
    {
        static void Check(bool ok,string what)
        {
            if (!ok) throw new InvalidOperationException(what);
            GD.Print("[CrewTest] PASS "+what);
        }
        static async Task Shot(string name)
        {
            await Task.Delay(270);
            var image=root.GetViewport().GetTexture().GetImage();
            image.SavePng("user://"+name+".png");
        }
        static void Tap(Button b) { b.EmitSignal(BaseButton.SignalName.ButtonDown); b.EmitSignal(BaseButton.SignalName.Pressed); }
        static void Click(Button b)
        {
            // Exercise hit testing through the glass sheet, its children and the icon rail.
            var v=b.GetViewport();
            var point=b.GetGlobalTransformWithCanvas()*(b.Size/2);
            v.PushInput(new InputEventMouseMotion { Position=point,GlobalPosition=point },true);
            foreach (bool down in new[]{true,false})
                v.PushInput(new InputEventMouseButton { Position=point,GlobalPosition=point,
                    ButtonIndex=MouseButton.Left,Pressed=down },true);
        }
        static void Drag(Control handle,int dx,int dy)
        {
            var from = new Vector2(4,5);
            void Send(InputEvent ev) => handle.EmitSignal(Control.SignalName.GuiInput,ev);
            Send(new InputEventMouseButton { ButtonIndex=MouseButton.Left,Pressed=true,Position=from });
            Send(new InputEventMouseMotion { ButtonMask=MouseButtonMask.Left,Position=from+new Vector2(dx,dy) });
            Send(new InputEventMouseButton { ButtonIndex=MouseButton.Left,Pressed=false,Position=from });
        }
        await Task.Delay(950);
        Check(chat.Visible && !panel.Visible,"lobby chat");
        var marker=ProjectSettings.GlobalizePath("user://SpireCrew/position-test");
        bool restored=File.Exists(marker);
        if(restored)
        {
            Check(Math.Abs(chat.Size.X-510)<1 && Math.Abs(chat.Position.X-47)<2 && Prefs.ChatLocked,"saved size, position and lock restored");
            Check(Prefs.DanmakuHeight==27 && Prefs.BubbleOffsets.ContainsKey(1) && Prefs.Colors.ContainsKey("self"),"shared UI profile restored");
            pages[1].GetChildren().OfType<HBoxContainer>().SelectMany(row=>row.GetChildren()).OfType<HSlider>().Last().Value=13;
            Prefs.BubbleOffsets.Clear();
            Prefs.Colors.Clear();
        }
        Tap(gear);
        Check(panel.Visible,"gear opens settings");
        if(restored)
        {
            await Task.Delay(250);
            Check(panel.Position.X<1300,"settings position restored");
            File.Delete(marker);
        }
        CrewWindows.Reset();
        await Task.Delay(500);
        ApplyOpacity(new UiPreferences().Opacity);
        await Shot("team");
        var tabPosition=tabs[0].GlobalPosition;
        Click(seats[0]);
        Check(pages[4].Visible,"open agent by pointer");
        Check(Current!=null && !options.Visible,"fixed model options hidden");
        var single=Crew.Models;
        Crew.Models=[single[0] with { Efforts=["low","high"], Tiers=["default","fast"] }];
        Changed(); Update();
        Check(strength.IsVisibleInTree() && tier.IsVisibleInTree(),"selectable effort and fast tier visible");
        Check(character.Visible==(LocalPlayers.Characters.Length>1) && !wait.Visible,"only available lobby controls");
        var randomName=Crew.Name(1);
        Check(!randomName.StartsWith("Agent ") && Crew.Name(2)!=randomName,"distinct random names");
        nickname.GrabFocus();
        nickname.Text="小鹿";
        nickname.EmitSignal(LineEdit.SignalName.TextSubmitted,nickname.Text);
        Tap(follow[Follow.Route]);
        Tap(follow[Follow.Event]);
        await Task.Delay(350);
        Check(Crew.Name(1)=="小鹿" && TeamChat.Name(LocalPlayers.Id(1))=="小鹿" && header.Text.Contains("@1"),"lobby nickname");
        Check(Crew.Config(1).Follow==(Follow.Route|Follow.Event) && Crew.Config(2).Follow==Follow.None,"per-seat voting preferences");
        Click(viewHands);
        Click(hearTeam);
        startDelay.EmitSignal(OptionButton.SignalName.ItemSelected,3);
        playDelay.EmitSignal(OptionButton.SignalName.ItemSelected,1);
        Check(Crew.Config(1) is {ViewHands:true,HearTeam:false,StartDelayMs:5000,PlayDelayMs:300}
            && Crew.Config(2) is {ViewHands:false,HearTeam:true,StartDelayMs:3000,PlayDelayMs:600},"per-seat context and pacing");
        await Shot("agent");
        Crew.Save(1,Crew.Config(1) with {ViewHands=false,HearTeam=true,StartDelayMs=3000,PlayDelayMs=600});
        Changed(); Update();
        Tap(follow[Follow.Route]);
        Tap(follow[Follow.Event]);
        nickname.GrabFocus();
        nickname.Text="";
        nickname.EmitSignal(LineEdit.SignalName.TextSubmitted,nickname.Text);
        Check(Crew.Name(1)!=randomName && Crew.Name(1)!="小鹿" && Crew.Config(1).Name=="" && Crew.Config(1).Follow==Follow.None,"default name and voting restored");
        tier.ShowPopup();
        await Shot("tiers");
        Check(tier.GetPopup().Visible,"tier popup");
        tier.GetPopup().Hide();
        Crew.Models=single;
        Changed(); Update();
        var original=Crew.Config(1).Style;
        style.GrabFocus();
        style.Text="留一张防御";
        style.EmitSignal(LineEdit.SignalName.TextSubmitted,style.Text);
        Check(Crew.Config(1).Style=="留一张防御","strategy saved on Enter");
        style.GrabFocus();
        style.Text=original;
        await Task.Delay(200);
        Click(pageBack);
        await Task.Delay(250);
        Check(Crew.Config(1).Style==original,"strategy saved on leaving page");
        Check(pages[0].Visible,"return by pointer");
        Click(batch);
        await Task.Delay(300);
        Check(bulk && !nickname.IsVisibleInTree() && !style.IsVisibleInTree(),"bulk settings exclude personal preferences");
        var first=Crew.Config(1);
        var other=Crew.Config(2);
        playDelay.EmitSignal(OptionButton.SignalName.ItemSelected,3);
        Check(Crew.Config(1)==(first with {PlayDelayMs=1000}) && Crew.Config(2)==(other with {PlayDelayMs=1000}),
            "only changed fields copied");
        preset.EmitSignal(OptionButton.SignalName.ItemSelected,2);
        Check(Selection.All(c=>c is {Map:MapView.Full,ViewHands:true,Highlights:true,Respond:true}),"immersive team preset");
        await Task.Delay(200);
        await Shot("batch");
        preset.EmitSignal(OptionButton.SignalName.ItemSelected,1);
        playDelay.EmitSignal(OptionButton.SignalName.ItemSelected,2);
        Click(pageBack);
        Check(!bulk && Crew.Config(1)==first && Crew.Config(2)==other,"team preset leaves personal configuration intact");
        for (int i=1;i<=3;i++)
        {
            Click(tabs[i]);
            await Shot("settings-"+i);
            Check(pages[i].Visible,"page "+i);
            Check(tabs[0].GlobalPosition.DistanceTo(tabPosition)<1,"stationary tabs "+i);
        }
        var key=pages[3].GetChild<VBoxContainer>(0).GetChild<HBoxContainer>(0).GetChild<Button>(1);
        var previous=CrewKeys.PanelKey;
        Tap(key);
        TestKeyboard.Press(Key.F9);
        var status=pages[3].GetChild<VBoxContainer>(0).GetChild<HBoxContainer>(5).GetChild<Label>(0);
        Check(CrewKeys.PanelKey==previous && key.TooltipText==previous && status.Text.Contains("F9"),"conflicting key rejected");
        await Shot("warning");
        Tap(key);
        TestKeyboard.Press(Key.F7);
        Check(CrewKeys.PanelKey=="F7","rebind panel");
        Tap(tabs[1]);
        
        for (int mask=0;mask<8;mask++)
        {
            for (int j=0;j<3;j++) channels.GetChild<Button>(j).ButtonPressed=(mask&(1<<j))!=0;
            Update();
            Check(chat.Visible==((mask&1)!=0) && Danmaku==((mask&2)!=0) && Bubbles==((mask&4)!=0),"channels "+mask);
        }
        await Shot("channels");
        CrewWindows.Reset();
        Check(!Prefs.ChatLocked,"reset");
        await Task.Delay(200);
        Tap(chatLock);
        Check(Prefs.ChatLocked,"lock");
        var old=chat.Position;
        Drag(gear,35,-65);
        Check(chat.Position.DistanceTo(old)<1,"chat locked in place");
        Tap(chatLock);
        Check(!Prefs.ChatLocked,"unlock");
        Drag(gear,35,-65);
        Check(chat.Position.DistanceTo(old+new Vector2(35,-65))<2,"chat moved");
        old=panel.Position;
        Drag(header,-100,40);
        Check(panel.Position.DistanceTo(old+new Vector2(-100,40))<2,"settings moved");
        HideAll();
        Check(Hidden && !chat.Visible && !panel.Visible,"hide all");
        HideAll();
        FocusChat();
        Check(chat.Visible && input.HasFocus(),"focus chat");
        old=chat.Size;
        Drag(resize,48,35);
        Check(chat.Size.DistanceTo(old+new Vector2(48,35))<2,"resize");
        input.Text="@2 /wait";
        input.EmitSignal(LineEdit.SignalName.TextSubmitted,input.Text);
        Check(Crew.Paused(2) && !Crew.Paused(1),"targeted input");
        TeamChat.Send("@2 /go");
        if (restored) CrewWindows.Reset();
        Clear();
        TeamChat.Display(LocalPlayers.Id(1),"路线你来选，我投营火。");
        FocusChat();
        input.Text="好，先去营火";
        await Shot("typing");
        if (restored) Check(compose.GlobalPosition.Y>root.Size.Y*.80f,"lobby input clears back button");
        input.ReleaseFocus();
        transient=false;
        ShowPage(0);
        for (int i=1;i<3;i++) channels.GetChild<Button>(i).ButtonPressed=false;
        if (!restored)
        {
            Prefs.DanmakuHeight=27;
            Prefs.BubbleOffsets[1]=[.01f,0];
            Prefs.Colors["self"]=new("fde8ab");
            CrewWindows.ToggleChatLock();
            File.WriteAllText(marker,"1");
        }
        Clear();
    }

    internal static void SampleSpeech()
    {
        TestKeyboard.Press(Key.Enter);
        if (!input.HasFocus()) throw new Exception("Enter did not open chat");
        TestKeyboard.Press(Key.Key1,'1');
        TestKeyboard.Press(Key.E,'e');
        if(input.Text!="1e") throw new Exception("Typing test got "+input.Text);
        input.Clear();
        TestKeyboard.Press(Key.Escape);
        if(input.HasFocus()) throw new Exception("Escape did not close chat");
        GD.Print("[CrewTest] PASS Enter, typing, Escape");
        Clear();
        TeamChat.Display(LocalPlayers.Id(2),"我来叠甲，这轮不用担心我。");
        TeamChat.Display(LocalPlayers.Id(1),"先集火右边，留一张防御。");
    }

    internal static async Task CheckRetryButton()
    {
        Toggle();
        seats[0].EmitSignal(BaseButton.SignalName.Pressed);
        await Task.Delay(350);
        if (!retry.IsVisibleInTree() || retry.Disabled || !take.Visible || !wait.Visible)
            throw new Exception("Retry hidden during a pending request");
        root.GetViewport().GetTexture().GetImage().SavePng("user://retry.png");
        retry.EmitSignal(BaseButton.SignalName.Pressed);
        Toggle();
    }

    internal static void SampleEffects(bool enabled)
    {
        Prefs.Danmaku=Prefs.Bubbles=enabled;
        if (enabled) TeamChat.Display(LocalPlayers.Id(1),"这轮我来补伤害。");
        else CrewEffects.Clear();
    }
}
