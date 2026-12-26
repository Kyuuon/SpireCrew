using Godot;

namespace SpireCrew;

internal static partial class CrewPanel
{
    private static Label header=null!, info=null!, note=null!, empty=null!;
    private static Button take=null!, wait=null!, chatLock=null!, pageBack=null!, resume=null!;
    private static VBoxContainer config=null!, team=null!;
    private static HBoxContainer roster=null!, character=null!, channels=null!, options=null!;
    private static OptionButton model=null!, strength=null!, tier=null!, hero=null!;
    private static OptionButton startDelay=null!, playDelay=null!, grant=null!;
    private static Button hearTeam=null!, viewHands=null!, highlights=null!, respond=null!, batch=null!, retry=null!;
    private static OptionButton preset=null!, mapView=null!;
    private static bool bulk;
    private static string[] efforts=[], tiers=[];
    private static IEnumerable<SeatSettings> Selection => bulk
        ? Enumerable.Range(1,LocalPlayers.Count).Where(LocalPlayers.Owns).Select(Crew.Config) : [Crew.Config(selected)];
    private static ulong[] teammates=[];
    private static readonly int[] StartTimes=[0,1500,3000,5000,8000], PlayTimes=[0,300,600,1000,1500];
    private static LineEdit count=null!, style=null!, nickname=null!;
    private static readonly Dictionary<Follow,Button> follow=[];
    private static readonly List<VBoxContainer> pages=[];
    private static readonly List<Button> tabs=[], seats=[];
    private static ScrollContainer scroll=null!;
    private static ModelSpec? Current => Crew.Models.FirstOrDefault(m=>m.Id==Crew.Config(selected).Model);

    private static Button Flat(Node parent,string text,Action click)
    {
        var b=Btn(parent,text,click);
        b.AddThemeStyleboxOverride("normal",Wash("00000000",5));
        b.AddThemeStyleboxOverride("hover",Wash("fff4cf22",5));
        b.AddThemeStyleboxOverride("pressed",Wash("ffc46532",5));
        return b;
    }
    private static void ShowPage(int index)
    {
        if (index!=4) bulk=false;
        selectedTab = index >= 4 ? 0 : index;
        for (int i=0; i<pages.Count; i++) pages[i].Visible=i==index;
        foreach (var button in tabs) button.QueueRedraw();
        pageBack.Visible=index>=4;
        header.Text=index==4 ? bulk ? "批量调整" : $"{Crew.Name(selected)}  @{selected}" : PageTitles[index];
        header.AddThemeColorOverride("font_color",index==4 && !bulk ? CrewColors.Name(selected) : Ink);
        scroll.ScrollVertical=0;
        note.Visible=false;
        if (panel.Visible)
        {
            FitSheet();
            RevealSheet();
        }
    }
    private static void BuildSettings()
    {
        panel=Add(root,new PanelContainer { Name="Settings", Visible=false, CustomMinimumSize=new(510,0) });
        panel.AddThemeStyleboxOverride("panel",new StyleBoxEmpty());
        var layout=Row(panel,13);
        layout.MouseFilter=Control.MouseFilterEnum.Ignore;
        var nav=Add(layout,new VBoxContainer { SizeFlagsVertical=Control.SizeFlags.ShrinkBegin, MouseFilter=Control.MouseFilterEnum.Ignore });
        nav.AddThemeConstantOverride("separation",8);
        for (int i=0;i<4;i++) tabs.Add(Tab(nav,i));

        sheet=Add(layout,new PanelContainer { SizeFlagsVertical=Control.SizeFlags.ShrinkBegin },true);
        var frame=Wash("00000000",15,0);
        frame.ContentMarginBottom=14;
        frame.ShadowSize=7;
        frame.ShadowColor=new Color("0c152338");
        frame.ShadowOffset=new(1,4);
        sheet.AddThemeStyleboxOverride("panel",frame);
        sheet.Draw+=DrawGlass;
        var col=Add(sheet,new VBoxContainer());
        col.AddThemeConstantOverride("separation",10);
        var bar=Row(col,0);
        bar.CustomMinimumSize=new(0,46);
        var left=Add(bar,new Control { CustomMinimumSize=new(30,0), MouseFilter=Control.MouseFilterEnum.Ignore });
        pageBack=RoundAction(left,"返回","back",()=>ShowPage(0));
        pageBack.Position=new(0,8);
        header=Text(bar,"队友",Ink,21,true);
        header.Name="Drag";
        header.HorizontalAlignment=HorizontalAlignment.Center;
        header.VerticalAlignment=VerticalAlignment.Center;
        header.TooltipText="拖动窗口";
        RoundAction(bar,"关闭","x",Toggle);
        scroll=Add(col,new ScrollContainer {HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled});
        for (int i=0;i<5;i++)
        {
            var pane=Add(scroll,new VBoxContainer { Name="Page"+i,Visible=false },true);
            pane.AddThemeConstantOverride("separation",9);
            pages.Add(pane);
        }
        BuildTeam(pages[0],pages[4]);
        BuildAppearance(pages[1]);
        CrewColors.Build(pages[2]);
        CrewKeys.Build(pages[3]);
        note=Text(col,"",Warning,16,true);
        note.MouseFilter=Control.MouseFilterEnum.Pass;
        ShowPage(0);
        CrewWindows.Bind("settings",panel,header,null,()=>new(.955f,.119f),Vector2.Zero,Vector2.Zero);
        panel.MouseFilter=Control.MouseFilterEnum.Ignore;
        sheet.MouseFilter=Control.MouseFilterEnum.Stop;
        sheet.MouseForcePassScrollEvents=false;
    }

    private static void FitSheet()
    {
        var page=pages.First(p=>p.Visible);
        int height=(int)Math.Min(490,Math.Ceiling(page.GetCombinedMinimumSize().Y)+2);
        if(scroll.CustomMinimumSize.Y==height && panel.Size==panel.GetCombinedMinimumSize()) return;
        scroll.CustomMinimumSize=new(0,height);
        panel.ResetSize();
    }

    private static void BuildTeam(VBoxContainer list,VBoxContainer detail)
    {
        var tools=Row(list,7);
        roster=Row(tools,7);
        roster.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        batch=Btn(tools,"批量调整",()=>{
            selected=Enumerable.Range(1,LocalPlayers.Count).First(LocalPlayers.Owns);
            bulk=true;
            Changed(); ShowPage(4); Update();
        });
        batch.TooltipText="只修改你点选的项目，对自己创建的所有队友生效";
        Text(roster,"我的队友",Ink,18,true);
        RoundAction(roster,"减少","-",()=>Roster(LocalPlayers.MyCount-1));
        count=Edit(roster,"0",3);
        count.SizeFlagsHorizontal=Control.SizeFlags.ShrinkCenter;
        count.CustomMinimumSize=new(66,32);
        count.ClearButtonEnabled=false;
        count.Alignment=HorizontalAlignment.Center;
        count.TextSubmitted+=_=>SetCount();
        count.FocusExited+=()=>{if (count.Text!=LocalPlayers.MyCount.ToString() && LocalPlayers.Editable) SetCount();};
        RoundAction(roster,"增加","+",()=>Roster(LocalPlayers.MyCount+1));
        empty=Text(list,"在多人选角时添加队友",Slate,17,true);
        resume=Btn(list,"本局接入我的 Agent",Crew.AllowResume);
        team=Add(list,new VBoxContainer());
        team.AddThemeConstantOverride("separation",1);
        var actions=Row(detail,6);
        info=Text(actions,"",Slate,17,true);
        info.MouseFilter=Control.MouseFilterEnum.Pass;
        retry=Btn(actions,"重试",()=>Crew.Retry(selected));
        retry.TooltipText="取消尚未完成的决定，按当前局面重新请求";
        take=Btn(actions,"接管",()=>Transfer(selected));
        wait=Btn(actions,"暂停",()=>SeatControl.Pause(selected,!SeatControl.IsPaused(selected)));
        config=Add(detail,new VBoxContainer());
        config.AddThemeConstantOverride("separation",8);
        var identity=Row(config);
        Text(identity,"名字",Slate);
        nickname=Edit(identity,"",12);
        nickname.TooltipText="回车保存，清空随机取名";
        nickname.FocusEntered+=()=>editingId=LocalPlayers.Id(selected);
        nickname.TextSubmitted+=_=>nickname.ReleaseFocus();
        nickname.FocusExited+=()=>{
            int slot=LocalPlayers.Slot(editingId);
            editingId=0;
            if (!LocalPlayers.Owns(slot)) return;
            Crew.Rename(slot,nickname.Text);
            nickname.Text=Crew.Name(slot);
        };
        character=Row(identity);
        character.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        Text(character,"角色",Slate);
        hero=Pick(character,i=>{Crew.Notice=LocalPlayers.SetCharacter(selected,LocalPlayers.Characters[i]);dirty=true;});
        var row=Row(config);
        Text(row,"模型",Slate);
        model=Pick(row,i=>Change(s=>{
            var choice=Crew.Models[i];
            var defaults=Crew.WithModel(s,choice);
            return defaults with {
                Effort=choice.Efforts.Contains(s.Effort) ? s.Effort : defaults.Effort,
                Tier=choice.Tiers.Contains(s.Tier) ? s.Tier : defaults.Tier
            };
        }));
        Flat(row,"刷新",AgentLink.Refresh);
        options=Row(config);
        strength=ModelOption("推理",i=>Change(s=>s with {Effort=efforts[i]}));
        tier=ModelOption("速度",i=>Change(s=>s with {Tier=tiers[i]}));
        tier.TooltipText="Fast 会更快消耗额度";
        row=Row(config);
        style=Edit(row,"个人策略",180);
        style.FocusEntered+=()=>editingSlot=selected;
        style.TextSubmitted+=_=>style.ReleaseFocus();
        style.FocusExited+=SaveStyle;
        var votes=Row(config,4);
        Text(votes,"跟随真人",Slate,17);
        void FollowButton(Follow flag,string label,string hint)
        {
            var b=Btn(votes,label,()=> {
                bool on=!Selection.All(s=>s.Follow.HasFlag(flag));
                Change(s=>s with { Follow=on ? s.Follow|flag : s.Follow&~flag });
            });
            b.ToggleMode=true;
            b.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
            b.TooltipText=hint;
            follow[flag]=b;
        }
        FollowButton(Follow.Route,"路线","等真人投完，跟随最高票路线");
        FollowButton(Follow.Event,"公共事件","只跟随公共事件的真人最高票，个人事件仍自主选择");
        FollowButton(Follow.Relic,"遗物","等真人先挑宝箱，按席位分剩余遗物");
        row=Row(config);
        Text(row,"回合等待",Slate,17);
        startDelay=Pick(row,i=>Change(s=>s with {StartDelayMs=StartTimes[i]}));
        Text(row,"出牌间隔",Slate,17);
        playDelay=Pick(row,i=>Change(s=>s with {PlayDelayMs=PlayTimes[i]}));
        row=Row(config);
        Text(row,"用量",Slate,17);
        preset=Pick(row,i=>{if (i<3) Change(s=>s.Preset(i));});
        preset.TooltipText="节省只看近路，标准增加路线摘要，沉浸开启全图、队友手牌、主动回应和精彩点评。消息权限独立";
        Text(row,"地图",Slate,17);
        mapView=Pick(row,i=>Change(s=>s with {Map=(MapView)i}));
        mapView.TooltipText="近路看下一步，路线摘要列出各条路到商店、营火、精英、宝箱的最短步数";
        row=Row(config,5);
        Button Feature(string title,string hint,Func<SeatSettings,bool,SeatSettings> set)
        {
            Button b=null!;
            b=Btn(row,title,()=>Change(s=>set(s,b.ButtonPressed)));
            b.ToggleMode=true;
            b.TooltipText=hint;
            b.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
            return b;
        }
        viewHands=Feature("队友手牌","提供手牌、费用与可用状态",(s,v)=>s with {ViewHands=v});
        highlights=Feature("精彩点评","随战斗决策提供近期队友的高伤害操作，不单独请求",(s,v)=>s with {Highlights=v});
        respond=Feature("主动回应","允许主动发言，创建者普通发言也会立即请求回答。关闭时留到下一次决策阅读，点名仍直接对话",(s,v)=>s with {Respond=v});
        hearTeam=Feature("队伍消息","允许读取其他真人分享的队伍消息和点名",(s,v)=>s with {HearTeam=v});
        row=Row(config);
        Text(row,"允许接管",Slate);
        grant=Pick(row,i=>{ SeatControl.Grant(selected,i==0 ? 0 : teammates[i-1]); Changed(); });
        grant.TooltipText="本局中允许这名真人暂停、接管或交还此席位。选回仅自己可收回权限";
    }
    internal static bool Transfer(int slot)
    {
        bool returning=Manual.Slot==slot;
        if (slot==0 || !Manual.Switch(returning ? 0 : slot)) return false;
        if (panel.Visible) Toggle();
        if (returning) Toast("已切回自己");
        return true;
    }
    private static OptionButton ModelOption(string title,Action<int> change)
    {
        var field=Row(options);
        field.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        Text(field,title,Slate);
        return Pick(field,change);
    }
    private static Button Check(Node parent,string text,bool on,Action<bool> action)
    {
        var box=Add(parent,new Button {Text=text,ToggleMode=true,ButtonPressed=on,FocusMode=Control.FocusModeEnum.None,MouseDefaultCursorShape=Control.CursorShape.PointingHand},true);
        box.Toggled+=value=>{action(value);Prefs.Save();};
        return box;
    }
    private static HSlider Slider(Node parent,string label,int min,int max,int value,string suffix,Action<int> action)
    {
        var row=Row(parent);
        Text(row,label,Slate).CustomMinimumSize=new(72,0);
        var bar=Add(row,new HSlider {MinValue=min,MaxValue=max,Value=value,Step=1,FocusMode=Control.FocusModeEnum.None,
            SizeFlagsVertical=Control.SizeFlags.ShrinkCenter,CustomMinimumSize=new(115,26)},true);
        var number=Text(row,value+suffix,Ink);
        number.CustomMinimumSize=new(48,0);
        number.HorizontalAlignment=HorizontalAlignment.Right;
        bar.ValueChanged+=v=>
        {
            number.Text=(int)v+suffix;
            action((int)v);
            if (!Input.IsMouseButtonPressed(MouseButton.Left)) Prefs.Save();
        };
        bar.DragEnded+=changed=>{if(changed) Prefs.Save();};
        return bar;
    }
    private static void BuildAppearance(VBoxContainer col)
    {
        channels=Row(col,3);
        Check(channels,"聊天",Prefs.Chat,v=>{Prefs.Chat=v;transient=false;});
        var ribbon=Check(channels,"弹幕",Prefs.Danmaku,v=>Prefs.Danmaku=v);
        Check(channels,"气泡",Prefs.Bubbles,v=>Prefs.Bubbles=v);
        Check(channels,"播报",Prefs.Speak,v=>{Prefs.Speak=v;if (!v) Voice.Stop();});
        Check(col,"在队伍血条旁显示状态",Prefs.ShowPowers,v=>Prefs.ShowPowers=v);
        Check(col,"允许 Agent 读取我发的队伍消息",Prefs.ShareChat,v=>{Prefs.ShareChat=v;input.PlaceholderText=ChatHint;})
            .TooltipText="关闭后，消息仅显示给真人，仍可用 /wait 和 /go 操作有权限的席位";
        var row=Row(col);
        Text(row,"字体",Slate).CustomMinimumSize=new(72,0);
        var face=Pick(row,i=>{Prefs.Face=i;ApplyFont();Prefs.Save();});
        LoadOptions(face,Faces,Prefs.Face);
        Slider(col,"字号",14,36,Prefs.Size,"",v=>{Prefs.Size=v;ApplyFont();});
        Slider(col,"不透明度",0,100,Prefs.Opacity,"%",ApplyOpacity);
        var height=Slider(col,"弹幕高度",2,80,Prefs.DanmakuHeight,"%",v=>Prefs.DanmakuHeight=v);
        var effects=height.GetParent<Control>();
        effects.Visible=Prefs.Danmaku;
        ribbon.Toggled+=on=>effects.Visible=on;
        row=Row(col,5);
        chatLock=Flat(row,"锁定聊天",CrewWindows.ToggleChatLock);
        Flat(row,"复位布局",()=>{height.Value=13;Prefs.BubbleOffsets.Clear();CrewWindows.Reset();}).TooltipText="恢复浮窗、气泡和弹幕的位置";
        foreach (Button button in row.GetChildren()) button.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        var build=Text(col,"SpireCrew  "+BuildInfo.Display,Slate,15);
        build.MouseFilter=Control.MouseFilterEnum.Pass;
        build.TooltipText="已加载的 DLL  "+BuildInfo.Full;
    }
    private static int editingSlot;
    private static ulong editingId;
    private static void SaveStyle()
    {
        if(editingSlot==0) return;
        var s=Crew.Config(editingSlot);
        if (s.Style!=style.Text.Trim()) Crew.Save(editingSlot,s with {Style=style.Text.Trim()});
        editingSlot=0;
    }
    private static void Change(Func<SeatSettings,SeatSettings> change)
    {
        if (bulk) Crew.ChangeTeam(change);
        else Crew.Save(selected,change(Crew.Config(selected)));
        dirty=true;
    }
    private static void SetCount()
    {
        if (int.TryParse(count.Text,out int n)) Roster(n);
        else count.Text=LocalPlayers.MyCount.ToString();
    }
    private static string rosterWarning="";
    private static void Roster(int n)
    {
        string message=LocalPlayers.SetCount(n);
        rosterWarning=n>=0 && n<=LocalPlayers.Capacity ? "" : message;
        count.Text=LocalPlayers.MyCount.ToString();
        count.ReleaseFocus();
        Changed();
    }
    private static void RefreshSeats(bool owner,int n)
    {
        if (!count.HasFocus()) count.Text=LocalPlayers.MyCount.ToString();
        count.TooltipText=$"0–{LocalPlayers.Capacity}，超过 4 人为实验功能";
        roster.Visible=editable;
        batch.Visible=LocalPlayers.MyCount>1;
        roster.GetParent<Control>().Visible=editable || batch.Visible;
        empty.Visible=!editable && n==0;
        team.Visible=n>0;
        bool allowed=SeatControl.CanControl(selected);
        if((!allowed || bulk && (!owner || !batch.Visible)) && pages[4].Visible) ShowPage(0);
        take.Visible=!bulk && allowed && LocalPlayers.CurrentLobby==null && (SeatControl.Driver(selected)==0 || Manual.Slot==selected);
        wait.Visible=take.Visible && Manual.Slot!=selected;
        retry.Visible=owner && wait.Visible;
        config.Visible=owner && n>0;
        nickname.GetParent<Control>().Visible=style.GetParent<Control>().Visible=!bulk;
        var characters=LocalPlayers.Characters;
        character.Visible=editable && characters.Length>1;
        while (seats.Count>n)
        {
            var button=seats[^1];
            seats.RemoveAt(seats.Count-1);
            team.RemoveChild(button);
            button.QueueFree();
        }
        while (seats.Count<n)
        {
            int slot=seats.Count+1;
            var b=Flat(team,"",()=>{selected=slot;Changed();ShowPage(4);Update();});
            b.Alignment=HorizontalAlignment.Left;
            b.CustomMinimumSize=new(0,38);
            b.ClipText=true;
            var row=Add(b,new HBoxContainer {MouseFilter=Control.MouseFilterEnum.Ignore});
            row.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            b.Draw+=()=>b.DrawLine(new(0,0),new(b.Size.X,0),new Color("fff4d523"),1,true);
            var name=Text(row,"",CrewColors.Name(slot));
            name.ClipText=true;
            name.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
            name.CustomMinimumSize=new(150,0);
            Text(row,LocalPlayers.CharacterLabel(LocalPlayers.Character(slot)),Slate,17,true);
            Text(row,"",Slate,17);
            Text(row,"  › ",Ink,19);
            Flat(row,"重试",()=>Crew.Retry(slot)).Visible=false;
            seats.Add(b);
        }
        for (int i=0;i<seats.Count;i++)
        {
            bool control=SeatControl.CanControl(i+1);
            seats[i].Disabled=!control;
            seats[i].GetChild<HBoxContainer>(0).GetChild<Label>(3).Text=control ? "  › " : "     ";
        }
        if (!owner || n==0) return;
        var s=Crew.Config(selected);
        if (pages[4].Visible) header.Text=bulk ? $"批量调整 · 我的 {LocalPlayers.MyCount} 位队友" : $"{Crew.Name(selected)}  @{selected}";
        nickname.PlaceholderText="随机取名";
        if (!nickname.HasFocus()) nickname.Text=Crew.Name(selected);
        var group=Selection.ToArray();
        void ToggleValue(Button b,Func<SeatSettings,bool> read)
        {
            bool all=group.All(read);
            b.SetPressedNoSignal(all);
            b.Text=(!all && group.Any(read) ? "·" : "")+b.Text.TrimStart('·');
        }
        void Select(OptionButton b,IEnumerable<string> labels,Func<SeatSettings,int> read)
        {
            int first=read(s);
            bool mixed=group.Any(c=>read(c)!=first);
            LoadOptions(b,labels,mixed ? -1 : first);
            if (mixed) b.Text="各不相同";
        }
        foreach (var (flag,b) in follow) ToggleValue(b,c=>c.Follow.HasFlag(flag));
        ToggleValue(hearTeam,c=>c.HearTeam);
        ToggleValue(viewHands,c=>c.ViewHands);
        ToggleValue(highlights,c=>c.Highlights);
        ToggleValue(respond,c=>c.Respond);
        Select(preset,["节省","标准","沉浸","自定义"],c=>c.Profile);
        preset.SetItemDisabled(3,true);
        Select(mapView,["近路","路线摘要","本幕全图"],c=>(int)c.Map);
        static string Seconds(int ms) => $"{ms/1000.0:0.##} 秒";
        Select(startDelay,StartTimes.Select(Seconds),c=>Array.IndexOf(StartTimes,c.StartDelayMs));
        Select(playDelay,PlayTimes.Select(Seconds),c=>Array.IndexOf(PlayTimes,c.PlayDelayMs));
        teammates=SeatControl.Teammates;
        grant.GetParent<Control>().Visible=!bulk && teammates.Length>0;
        LoadOptions(grant,teammates.Select((id,i)=>$"{i+1} · {TeamChat.Name(id)}").Prepend("仅自己"),
            Array.IndexOf(teammates,SeatControl.Granted(selected))+1);
        if (character.Visible) LoadOptions(hero,characters.Select(LocalPlayers.CharacterLabel),Array.IndexOf(characters,LocalPlayers.Character(selected)));
        Select(model,Crew.Models.Select(m=>m.Label),c=>Array.FindIndex(Crew.Models,m=>m.Id==c.Model));
        var m=Current;
        var models=group.Select(c=>Crew.Models.FirstOrDefault(candidate=>candidate.Id==c.Model)).Distinct().ToArray();
        efforts=m?.Efforts.Where(e=>models.All(a=>a?.Efforts.Contains(e)==true)).ToArray() ?? [];
        tiers=m?.Tiers.Where(t=>models.All(a=>a?.Tiers.Contains(t)==true)).ToArray() ?? [];
        Select(strength,efforts.Select(e=>e switch { "none"=>"关闭", "minimal"=>"最低", "low"=>"低", "medium"=>"中", "high"=>"高", "xhigh"=>"极高", _=>e }),c=>Array.IndexOf(efforts,c.Effort));
        Select(tier,tiers.Select(t=>m!.TierLabels.GetValueOrDefault(t,t=="default" ? "标准" : t)),c=>Array.IndexOf(tiers,c.Tier));
        // Keep a single choice reachable when it can repair a stale saved value.
        static bool Selectable(OptionButton b) => b.ItemCount>1 || (b.ItemCount==1 && b.Selected<0);
        strength.GetParent<Control>().Visible=Selectable(strength);
        tier.GetParent<Control>().Visible=Selectable(tier);
        options.Visible=Selectable(strength) || Selectable(tier);
        if (!style.HasFocus()) style.Text=s.Style;
    }
    private static int nameRevision=-1;
    private static void UpdateSettings(bool owner,int n)
    {
        chatLock.Text=Prefs.ChatLocked?"解锁聊天":"锁定聊天";
        if (nameRevision!=CrewColors.Revision)
        {
            nameRevision=CrewColors.Revision;
            for(int i=0;i<seats.Count;i++) seats[i].GetChild<HBoxContainer>(0).GetChild<Label>(0).AddThemeColorOverride("font_color",CrewColors.Name(i+1));
        }
        if(pages[0].Visible)
            for(int i=1;i<=n;i++)
            {
                var b=seats[i-1];
                var row=b.GetChild<HBoxContainer>(0);
                var member=Crew.Get(i);
                row.GetChild<Label>(0).Text="  "+Crew.Name(i);
                row.GetChild<Label>(1).Text=Manual.Slot==i ? "手动操作" : SeatControl.Driver(i)!=0 ? "队友接管" :
                    SeatControl.IsPaused(i) ? "已暂停" : member.Error!="" ? "重试中" :
                    (LocalPlayers.Owns(i) && n!=LocalPlayers.MyCount ? "我的 · " : "")+LocalPlayers.CharacterLabel(LocalPlayers.Character(i));
                var quick=row.GetChild<Button>(4);
                quick.Visible=Crew.CanRetry(i) && (member.Error!="" || member.Status=="服务端重试中");
                row.GetChild<Label>(2).Text=quick.Visible || member.Tokens==0 ? "" : Crew.TokenText(i);
                row.GetChild<Label>(1).TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
                b.TooltipText=$"{Crew.Name(i)}  @{i}  ·  {Crew.Snapshot(i)}";
            }
        resume.Visible=Crew.NeedsApproval && Crew.Models.Length>0;
        var a=Crew.Get(selected);
        take.Text=Manual.Slot==selected ? "交还" : "接管";
        take.TooltipText=$"{CrewKeys.SwitchKey} 切换操作";
        wait.Text=SeatControl.IsPaused(selected) ? "继续" : "暂停";
        retry.Disabled=!Crew.CanRetry(selected);
        info.GetParent<Control>().Visible=!bulk && (!owner || take.Visible || a.Tokens>0 || a.Unknown>0 || a.Paused);
        info.Text=info.TooltipText=SeatControl.Driver(selected) is >0 and var driver ? $"{TeamChat.Name(driver)} 正在接管" :
            owner ? Crew.Snapshot(selected) : "已获接管权限";
        if (owner) info.TooltipText+=$"\n输入 {a.Input:N0}   输出 {a.Output:N0}\n缓存 {a.Cached:N0}   推理 {a.Reasoning:N0}   未报 {a.Unknown}";
        info.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        if (owner && SeatControl.Driver(selected)==0) info.Text=Crew.Activity(selected);
        note.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        note.Text=note.TooltipText=pages[0].Visible ? rosterWarning!="" ? rosterWarning : LocalPlayers.HasLocal && Crew.Models.Length==0 ? AgentLink.Connecting ? "正在连接…" : Crew.Notice : "" :
            pages[4].Visible && !bulk ? a.Error!="" ? a.Error : owner && Crew.Models.Length==0 ? Crew.Notice : "" : "";
        note.Visible=note.Text.Length>0;
        FitSheet();
    }
}
