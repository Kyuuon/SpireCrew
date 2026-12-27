using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Saves;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace SpireCrew;

// Live runs use the external player. Other suites use deterministic peers or fixtures.
internal static partial class Smoke
{
    private static readonly bool ui = System.Environment.GetEnvironmentVariable("CREW_UI") == "1";
    private static readonly bool rooms = System.Environment.GetEnvironmentVariable("CREW_ROOMS") == "1";
    private static readonly bool liveRooms=rooms && System.Environment.GetEnvironmentVariable("CREW_LIVE")=="1";
    public static bool Fixture => ui || rooms && !liveRooms || control || QuickReloadTest.Enabled;
    private static readonly Dictionary<string,string> Goals=[];
    private static readonly HashSet<string> Observed=[];
    private static int supportAttempt;
    private static Task? hudTest;
    private static async Task CheckTeamHud(CombatState state)
    {
        var caster=state.Players[1];
        var context=new ThrowingPlayerChoiceContext();
        foreach (var player in state.Players)
        {
            var creature=player.Creature;
            await PowerCmd.Apply<StrengthPower>(context,creature,3,creature,null,true);
            await PowerCmd.Apply<DexterityPower>(context,creature,2,creature,null,true);
        }
        var source=state.CreateCard<MegaCrit.Sts2.Core.Models.Cards.Underworld>(caster);
        await PowerCmd.Apply<UnderworldPower>(context,caster.Creature,1,caster.Creature,source,true);
        var ally=state.Players[2];
        var target=ally.Creature;
        await PowerCmd.Apply<ThornsPower>(context,target,1,target,null,true);
        await PowerCmd.Apply<WeakPower>(context,target,2,target,null,true);
        await PowerCmd.Apply<VulnerablePower>(context,target,2,target,null,true);
        await PowerCmd.Apply<FrailPower>(context,target,2,target,null,true);
        await PowerCmd.Apply<RegenPower>(context,target,3,target,null,true);
        await Task.Delay(350);
        var rows=NRun.Instance!.GlobalUi.MultiplayerPlayerContainer.GetChildren()
            .OfType<NMultiplayerPlayerState>().ToArray();
        HBoxContainer Icons(NMultiplayerPlayerState r)=>r.GetNode<HBoxContainer>("CrewPowers");
        var owner=rows.Single(r=>r.Player==caster);
        var icons=Icons(owner);
        var many=Icons(rows.Single(r=>r.Player==ally));
        Check(many.GetChildCount()==6 && many.GetChild(5).GetChild<Label>(0).Text=="+2",
            "seven status effects collapse to five and a count");
        Check(rows.Length==state.Players.Count && rows.All(r=>Icons(r).Visible && Icons(r).GetChildCount()>=2),
            "visible status for every player");
        Check(rows.All(r=>r.GetNode<HBoxContainer>("TopInfoContainer").GetChildren().OfType<Control>()
            .Where(c=>c.Visible).All(c=>c.GetGlobalRect().End.X<Icons(r).GlobalPosition.X)),
            "status icons clear long name and native counters");
        var rects=rows.Select(r=>Icons(r).GetGlobalRect()).OrderBy(rect=>rect.Position.Y).ToArray();
        Check(rects.Zip(rects.Skip(1)).All(pair=>pair.First.End.Y<pair.Second.Position.Y),
            "adjacent status rows do not overlap");
        Log($"team rows={rows.Length} icon height={rects[0].Size.Y} from={rects[0].Position.Y} to={rects[^1].End.Y}");
        Check(rows.All(r=>!r.GetNode<Label>("CrewVote").Visible),"no stale map votes in combat");
        Check(icons.GetChildCount()==3 && icons.GetChild<Control>(0).GetChild<TextureRect>(0).Texture==
            caster.Creature.Powers.OfType<UnderworldPower>().Single().Icon,"co-op buff sorted first");
        Check(icons.GetChildren().Cast<Control>().All(c=>c.MouseFilter==Control.MouseFilterEnum.Ignore),
            "icons leave original clicks untouched");
        var viewport=NGame.Instance!.GetViewport();
        void Move(Vector2 p)=>viewport.PushInput(new InputEventMouseMotion { Position=p,GlobalPosition=p },true);
        var icon=icons.GetChild<Control>(0);
        Move(icon.GetGlobalTransformWithCanvas()*(icon.Size/2));
        await Task.Delay(380);
        Log($"status hover {viewport.GetTexture().GetImage().SavePng("user://buffs.png")}");
        Move(new Vector2(750,190));
        var settings=Crew.Config(1);
        var expand=CrewPanel.Prefs.Keys.GetValueOrDefault(CrewKeys.Slot.Expand,new(Key.F8));
        TestKeyboard.Send(expand.Code,true,ctrl:expand.Ctrl);
        await Task.Delay(400);
        Check(CrewPanel.Expanded && icons.GetChildCount()==3+caster.PlayerCombatState!.Hand.Cards.Count &&
            icons.GetChildCount()>3 && Crew.Config(1)==settings && !settings.ViewHands,
            $"{expand.Label} hand view independent of agent permissions");
        Check(many.GetChildCount()==7+ally.PlayerCombatState!.Hand.Cards.Count,"expanded status includes folded effects");
        Log($"expanded {viewport.GetTexture().GetImage().SavePng("user://expand.png")}");
        TestKeyboard.Send(expand.Code,false,ctrl:expand.Ctrl);
        await Task.Delay(230);
        Check(!CrewPanel.Expanded && icons.GetChildCount()==3,$"{expand.Label} release collapses hand");
        CrewPanel.HideAll();
        Check(rows.All(r=>!Icons(r).Visible),"hide all clears status");
        CrewPanel.HideAll();
        CrewPanel.Prefs.TeamStatus=false;
        CrewPanel.Update();
        TestKeyboard.Send(expand.Code,true,ctrl:expand.Ctrl);
        Check(rows.All(r=>!Icons(r).Visible) && !CrewPanel.Expanded,"team status off");
        TestKeyboard.Send(expand.Code,false,ctrl:expand.Ctrl);
        CrewPanel.Prefs.TeamStatus=true;
        await PowerCmd.Apply<StrengthPower>(context,caster.Creature,1,caster.Creature,null,true);
        await Until(()=>icons.Visible && icons.GetChildren().OfType<Control>().Any(c=>
            c.GetChildren().OfType<Label>().Any(l=>l.Text=="4")),"stack value refreshed");
        var first=icons.GetChild(0);
        CrewPanel.Update();
        Check(icons.GetChild(0)==first,"unchanged status retained");
    }
    private static readonly TaskCompletionSource<string> delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static Task<string> FixtureReply(Observation request) =>
        control && !rooms && request.Kind=="combat" && request.Seat==1 && !delayed.Task.IsCompleted
            ? delayed.Task : Task.FromResult(FixtureSync(request));
    private static string FixtureSync(Observation request)
    {
        if (request.Kind=="chat") return ChatAnswer;
        if (probe?.Invoke(request) is {} answer) return answer;
        if (control && !rooms && request.Kind=="map" && request.Seat==1)
            return """{"action":[],"next":"wait","waitMs":500}""";
        if (request.Kind=="combat" && request.Options.Contains("已结束，可撤回") && supportAttempt<=0)
        {
            if (request.Seat==1 && supportAttempt==-1) supportAttempt=0;
            return """{"action":{"plays":[]},"next":"keep"}""";
        }
        if (request.Kind=="combat" && request.Message!=null && ui)
            return request.Message.Contains("先别打")
                ? """{"action":{"plays":[]},"next":"pause","say":"好，等你。"}"""
                : """{"action":{"plays":[]},"next":"end_turn"}""";
        if (invalidRemoval && request.Kind=="choice")
            return """{"action":[999],"next":"submit"}""";
        if (supportAttempt>0 && request.Kind=="combat" && request.Seat==1)
        {
            if (!request.Options.Contains("已结束，可撤回")) throw new Exception("Separate inference after undo");
            if (supportAttempt++==1) return """{"action":{"undoEnd":true,"plays":[[999,1]]},"next":"end_turn","sayAfter":"不应发送"}""";
            var play=Regex.Match(request.Options,@"(?m)^(\d+) (?:STRIKE|DEFEND)\w*\+? cost=1 [^\n]*?targets=(-?\d+)");
            if (!play.Success) throw new Exception("Expected a playable starter after support");
            return $"{{\"next\":\"end_turn\",\"action\":{{\"undoEnd\":true,\"plays\":[[{play.Groups[1].Value},{play.Groups[2].Value}]]}}}}";
        }
        if (request.Kind=="act")
            return request.Message==null ? """{"next":"wait","action":[]}""" : """{"next":"submit","action":[0]}""";
        if (request.Kind=="reward" && testGold && request.Options.Contains("GoldReward"))
        {
            goldRequests++;
            return "{\"next\":\"wait\",\"action\":"+Button(request.Options,"GoldReward")+"}";
        }
        if (request.Kind=="shop" && request.Message!=null && askedAboutCart)
        {
            if (request.Next?.Contains("keep")!=true || !request.Options.Contains("待执行："))
                throw new InvalidOperationException("Missing pending cart");
            keptCart=true;
            return """{"action":[],"next":"keep","say":"按刚才说的买。"}""";
        }
        if (request.Kind is "map" or "chest" or "event") sharedRequests++;
        if (request.Kind=="map" && rooms && !control)
            return """{"action":[],"next":"wait"}""";
        if (waitCheck!=null && request.Kind=="chest" && request.Seat==1) return waitCheck(request);
        if (watching==request.Kind && request.Seat==2)
        {
            if (request.Message?.EndsWith("看票")==true)
                return """{"action":[],"next":"watch"}""";
            if (request.Message!=null || !request.Next!.Contains("keep")) throw new Exception("Expected unattended vote update");
            if (watched==0 && !request.Results.Any(line=>line.StartsWith("@1 ") && line.Contains(request.Kind=="event" ? "公共事件" : "宝箱投票")))
                throw new Exception("Missing vote detail from seat 1");
            watched++;
            return """{"action":[],"next":"keep"}""";
        }
        if (rooms && !control && request.Kind is ("chest" or "event") && request.Message is {} message)
        {
            if (request.Next is not {} choices || !choices.Contains("keep") || !choices.Contains("submit"))
                throw new InvalidOperationException("Cannot keep or change an existing vote");
            int index=message.EndsWith("选1") ? 1 : 0;
            return $"{{\"next\":\"submit\",\"action\":[{index}]}}";
        }
        string prompt="\n"+request.Options;
        var action=FixtureAction(prompt);
        if (control && request.Kind=="rest") action=Button(prompt,"跳过营火");
        if (request.Kind=="reward" && action=="[]") action=Button(prompt,"放弃剩余奖励");
        if (rooms && !control)
        {
            int slot=request.Seat;
            if (request.Results.Any(e=>e.Contains("observed floor="))) Observed.Add(request.Session);
            if (request.Kind=="chest") Goals[request.Session]=$"seat-{slot} rest={slot%2}";
            if (request.Kind=="rest" && CheckedGoals.Add(slot))
            {
                var goal=Goals[request.Session];
                if (goal!=$"seat-{slot} rest={slot%2}" || !Observed.Contains(request.Session))
                    throw new Exception("Lost or crossed goals on slot "+slot);
                int count=int.Parse(Regex.Match(prompt,@"\nROOM rest slot=\d+ count=(\d+)").Groups[1].Value);
                int choice=int.Parse(goal.Split('=')[1]);
                action=count>choice ? $"[{choice}]" : "[]";
                Log($"persisted slot={slot} goal={goal} rest action={action}");
            }
        }
        string next=request.Kind switch
        {
            "combat"=>"end_turn", "sphere"=>"observe",
            _=>action=="[]" ? "skip" : "submit"
        };
        return "{\"next\":\""+next+"\",\"action\":"+action+"}";
    }
    private static readonly HashSet<int> CheckedGoals=[];
    private static readonly Dictionary<int,int> ShopSteps=[];
    private static bool askedAboutCart,keptCart;
    private static string Button(string prompt,string label)
    {
        var match=Regex.Match(prompt,@"(?m)^(\d+) "+label);
        if (!match.Success) throw new Exception("Missing "+label);
        return "["+match.Groups[1].Value+"]";
    }
    private static string ShopAction(int slot,string prompt)
    {
        int step=ShopSteps[slot]=ShopSteps.GetValueOrDefault(slot)+1;
        string Select(string pattern,int count)
        {
            var ids=Regex.Matches(prompt,@"(?m)^(\d+) "+pattern).Select(m=>m.Groups[1].Value).Take(count).ToArray();
            if(ids.Length!=count) throw new InvalidOperationException($"Missing shop options for slot {slot} step {step}");
            return "["+string.Join(',',ids)+"]";
        }
        return step switch
        {
            1 => Select("丢弃栏位 0 ",1),
            2 => Select(@"\d+金币 药水 ",1),
            3 => Select(@"\d+金币 卡牌 ",2),
            4 => Select(@"\d+金币 移除卡牌",1),
            5 => Button(prompt,"离开商店"),
            _ => throw new InvalidOperationException("Shop did not exit")
        };
    }
    private static string FixtureAction(string prompt)
    {
        if (prompt.Contains("combat actions:"))
        {
            Log("fixture combat plays=[]");
            return """{"plays":[]}""";
        }
        var room = Regex.Match(prompt, @"(?m)^ROOM (\w+) slot=(\d+) count=(\d+)");
        if (!room.Success)
        {
            var limits = Regex.Match(prompt, @"(?m)^Choose (\d+)\.\.(\d+) unique indexes");
            if (!limits.Success) throw new InvalidOperationException("Missing fixture for prompt");
            int picks = Math.Clamp(1, int.Parse(limits.Groups[1].Value), int.Parse(limits.Groups[2].Value));
            string selected = "[" + string.Join(',', Enumerable.Range(0, picks)) + "]";
            Log($"fixture {limits.Value} answer={selected}");
            return selected;
        }
        string kind = room.Groups[1].Value;
        int slot = int.Parse(room.Groups[2].Value), count = int.Parse(room.Groups[3].Value);
        string answer = kind switch
        {
            "map" => "[0]",
            "chest" => $"[{slot - 1}]",
            "rest" => count > 1 ? "[1]" : "[0]",
            "shop" => rooms ? ShopAction(slot,prompt) : Button(prompt,"离开商店"),
            "reward" when prompt.Contains("空药水栏=0") && prompt.Contains("PotionReward") =>
                "["+Regex.Match(prompt,@"(?m)^(\d+) 丢弃栏位 0 ").Groups[1].Value+"]",
            "reward" => "[" + string.Join(',', Regex.Matches(prompt, @"(?m)^(\d+) (GoldReward|CardReward|PotionReward)\b")
                .Select(match => match.Groups[1].Value).Take(1)) + "]",
            "event" => count > 1 && Regex.IsMatch(prompt, @"CRYSTAL_SPHERE|JUNGLE_MAZE_ADVENTURE|REACH_DEEPER_[12]\b")
                ? "[1]" : "[0]",
            "sphere" => count == 3 ? "[[2,3,2],[5,3,2],[8,3,2]]" :
                "[[2,3,2],[5,3,2],[8,3,2],[2,6,2],[5,6,2],[8,6,2]]",
            _ => throw new InvalidOperationException("Missing fixture for " + kind)
        };
        Log($"fixture {room.Value} answer={answer}");
        return answer;
    }

    private static string ChatAnswer = "{}";

    private sealed class TestHost(INetHostHandler handler) : AbstractTestNetHost(handler)
    {
        private bool connected;
        public override bool IsConnected => connected;
        public override ulong NetId => 1;
        public override IEnumerable<ulong> ConnectedPeerIds => Array.Empty<ulong>();
        public override Task<NetErrorInfo?> StartHost(int maxClients)
        {
            connected = true;
            return Task.FromResult<NetErrorInfo?>(null);
        }
        public override void Update() { }
        public override void SetHostIsClosed(bool isClosed) { }
        public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0) { }
        public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0) { }
        public override void DisconnectClient(ulong peerId, NetError reason, bool now = false, string? debugReason = null) { }
        public override void StopHost(NetError reason, bool now = false) => connected = false;
        public override string? GetRawLobbyIdentifier() => null;
    }

    private static NCharacterSelectScreen? screen;
    private static int requested, finished, round = -1;
    private static bool checkedPath, ready, stopped, submitted;
    private static ulong started, next, turnAt, statusAt;
    private static CombatState? combat;
    private static Task? checkingUi;
    private static bool sampledMap;
    private static int budget;
    private static string lastState = "";
    private static Task? selecting;
    private static readonly IScreenHandler[] SelectionHandlers = [
        new ChooseACardScreenHandler(), new ChooseABundleScreenHandler(), new ChooseARelicScreenHandler(),
        new DeckCardSelectScreenHandler(), new DeckUpgradeScreenHandler(), new DeckTransformScreenHandler(),
        new DeckEnchantScreenHandler(), new SimpleCardSelectScreenHandler(), new CardRewardScreenHandler()
    ];

    private static void Log(string text) => GD.Print($"[CrewTest] +{Time.GetTicksMsec() - started}ms {text}");

    public static void Tick()
    {
        if (stopped) return;
        if (!checkedPath)
        {
            var path = OS.GetUserDataDir().TrimEnd('/', '\\');
            if (!path.Replace('\\', '/').EndsWith(QuickReloadTest.Enabled ? "/SpireCrew085PeerQuickSL" : "/SpireCrew085Sandbox", StringComparison.OrdinalIgnoreCase))
            {
                stopped = true;
                GD.Print("[CrewTest] Disabled outside SpireCrew085Sandbox");
                return;
            }
            checkedPath = true;
            budget = int.TryParse(OS.GetEnvironment("CREW_HUMAN_MS"),out int b) ? b : 10000;
            started = Time.GetTicksMsec();
            requested = int.TryParse(OS.GetEnvironment("CREW_BOTS"), out var count) ? count : 2;
            Log($"sandbox={path} bots={requested}");
        }
        // Interrupt between actual submissions, even if the first purchase settles in a single frame.
        if (!askedAboutCart && ShopSteps.GetValueOrDefault(1)==3)
        {
            askedAboutCart=true;
            TeamChat.Send("@1 还准备买什么？");
        }
        var now = Time.GetTicksMsec();
        if (now < next) return;
        next = now + 100;
        try
        {
            if (finished >= 3) { Quit(0, "PASS three complete player phases"); return; }
            if (now - started > 180000) { Quit(1, $"timeout {lastState}"); return; }
            Step(now);
        }
        catch (Exception ex) { Quit(1, ex.ToString()); }
    }

    private static void Quit(int code, string reason)
    {
        stopped = true;
        Log($"exit={code} {reason}");
        ((SceneTree)Engine.GetMainLoop()).Quit(code);
    }

    private static void Step(ulong now)
    {
        if (NGame.Instance is not { RootSceneContainer: not null } game) return;
        var run = RunManager.Instance;
        var state = run.DebugOnlyGetState();
        var modal = NModalContainer.Instance?.OpenModal as Node;
        var overlay = NOverlayStack.Instance?.Peek() as Node;
        var status = $"scene={game.RootSceneContainer.CurrentScene?.Name} room={state?.CurrentRoom?.RoomType} " +
            $"modal={modal?.Name} overlay={overlay?.Name} map={NMapScreen.Instance?.IsOpen} " +
            $"phase={run.ActionQueueSynchronizer?.CombatState}";
        if (status != lastState || now >= statusAt)
        {
            Log(status);
            lastState = status;
            statusAt = now + 5000;
        }
        if (modal != null && UiHelper.FindAll<NFtueConfirmButton>(modal).FirstOrDefault(Active) is { } confirm)
        {
            Click(confirm, "tutorial");
            return;
        }
        if (!ready && screen == null)
        {
            if (game.MainMenu is not { SubmenuStack: not null } menu || !menu.IsVisibleInTree()) return;
            MegaCrit.Sts2.Core.Saves.SaveManager.Instance.Progress.EnableFtues = false;
            var version=PeerVersionInfo.LocalDefault();
            string loaded="SpireCrew-"+BuildInfo.Full;
            if (version.gameplayAffectingMods?.Contains(loaded)!=true)
                throw new Exception("Loaded assembly missing from native multiplayer handshake");
            var other=version;
            other.gameplayAffectingMods=version.gameplayAffectingMods.Select(m=>m==loaded ? m.Split('+')[0]+"+old" : m).ToList();
            var mismatch=new ConnectionFailureExtraInfo { localInfo=version, remoteInfo=other };
            if (!mismatch.GetMissingModsOnRemote(false).SequenceEqual([loaded]) || mismatch.GetMissingModsOnLocal(false).Count!=1)
                throw new Exception("Native version comparison accepted a different build of the same version");
            GD.Print("[CrewTest] PASS actual DLL in handshake, same-version mismatch detected "+BuildInfo.Display);
            var service = new NetHostGameService(version);
            var error = service.StartTestHost(new TestHost(service), 4).GetAwaiter().GetResult();
            if (error.HasValue) throw new InvalidOperationException($"StartTestHost {error}");
            screen = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
            screen.InitializeMultiplayerAsHost(service, 4);
            menu.SubmenuStack.Push(screen);
            Log("opened host lobby");
            next = now + 600;
            return;
        }
        if (!ready)
        {
            if (!screen!.IsVisibleInTree()) return;
            var button = UiHelper.FindAll<NCharacterSelectButton>(screen).First(b => !b.IsRandom && !b.IsLocked);
            button.Select();
            if (requested < 1) throw new InvalidOperationException("Multiplayer needs at least one teammate");
            foreach (var count in new[] { requested, requested - 1, requested })
            {
                var result = LocalPlayers.SetCount(count);
                Log($"setCount={count} {result} players={screen.Lobby.Players.Count}");
                if (LocalPlayers.Count != count || screen.Lobby.Players.Count != count + 1)
                    throw new InvalidOperationException("Wrong roster size");
            }
            if (screen.Lobby.Players.Any(p => LocalPlayers.IsSeat(p.id) && !p.isReady))
                throw new InvalidOperationException("Unready bot");
            Log($"models={Crew.Models.Length} {Crew.Notice}"); game.DebugSeedOverride = "SPIRECREW";
            var manager = CombatManager.Instance;
            manager.PlayerEndedTurn += (player, _) =>
                Log($"ended slot={LocalPlayers.Slot(player.NetId)} elapsed={Time.GetTicksMsec() - turnAt}ms");
            manager.AboutToSwitchToEnemyTurn += s =>
            {
                finished++;
                Log($"enemy transition #{finished} round={s.RoundNumber} elapsed={Time.GetTicksMsec() - turnAt}ms");
            };
            if (control || liveRooms) Crew.Pause(1,true);
            if (liveRooms && requested==2) Crew.Pause(2,true);
            ready = true;
            Log("host ready");
            if (ui) checkingUi=CrewPanel.CheckInterface();
            else screen.Lobby.SetReady(true);
            return;
        }
        if (checkingUi!=null)
        {
            if (!checkingUi.IsCompleted) return;
            checkingUi.GetAwaiter().GetResult();
            checkingUi=null;
            screen!.Lobby.SetReady(true);
        }
        if (state == null || run.IsChangingRooms) return;
        if (state.Players.Count != requested + 1) throw new InvalidOperationException("Wrong run size");
        if (selecting is { IsCompleted: false }) return;
        if (selecting is { IsFaulted: true }) throw selecting.Exception!;
        if (control)
        {
            if (selecting!=null) Quit(0,"PASS manual handover");
            else if (state.CurrentRoom is MapRoom && NMapScreen.Instance?.IsOpen==true)
                selecting=rooms ? ManualRooms(run,state) : ManualCombat(run,state);
            return;
        }
        if (overlay != null && SelectionHandlers.FirstOrDefault(h => h.ScreenType == overlay.GetType()) is { } handler)
        {
            Log($"host selection {overlay.GetType().Name}");
            selecting = handler.HandleAsync(new MegaCrit.Sts2.Core.Random.Rng(42), CancellationToken.None);
            next = now + 500;
            return;
        }
        if (rooms)
        {
            if (state.CurrentRoom is MapRoom && NMapScreen.Instance?.IsOpen == true && !startedRooms)
            {
                startedRooms = true;
                selecting = liveRooms ? LiveRooms(run,state) : Rooms(run,state);
            }
            if (startedRooms && selecting is { IsCompletedSuccessfully: true }) Quit(0,"PASS rooms");
            return;
        }
        var me = LocalContext.GetMe(state)!;
        if (CombatManager.Instance.IsInProgress)
        {
            if (run.ActionQueueSynchronizer?.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                CombatManager.Instance.DebugOnlyGetState() is not { CurrentSide: CombatSide.Player } fight) return;
            if (QuickReloadTest.Enabled && QuickReloadTest.Step(run,state)) return;
            if (combat != fight || round != fight.RoundNumber)
            {
                combat = fight;
                round = fight.RoundNumber;
                turnAt = now;
                if (ui && round == 1)
                {
                    Crew.Rename(1,"路过的七海不想上班");
                    ChatAnswer="{}";
                    TeamChat.Send("@2 我先打左边");
                    Crew.Tick(state);
                    if (Crew.Paused(2)) throw new Exception("plain speech changed pause");
                    ChatAnswer="""{"pause":true,"say":"好，等你。"}""";
                    TeamChat.Send("@2 你先别打，我看看牌");
                    Crew.Tick(state);
                    if (!Crew.Paused(2) || Crew.Paused(1)) throw new Exception("targeted pause failed");
                    ChatAnswer="""{"pause":false}""";
                    TeamChat.Send($"@{Crew.Name(2)} 可以出手啦");
                    if (Crew.Paused(2)) throw new Exception("resume failed");
                    CrewPanel.SampleSpeech();
                    Log("PASS natural dialogue controlled by model response");
                    ChatAnswer="""{"say":"我会先看一下对面的伤害。"}""";
                    TeamChat.Send("@1 这轮准备怎么打？");
                    hudTest=CheckTeamHud(fight);
                }
                if (ui && round == 2) CrewPanel.Toggle();
                if (ui && round == 3) CrewPanel.SampleEffects(true);
                submitted = false;
                Log($"turn={round} players={state.Players.Count} enemies={string.Join(",", fight.Enemies.Select(c => c.CurrentHp))}");
            }
            if (hudTest is { IsCompleted:false }) return;
            hudTest?.GetAwaiter().GetResult();
            if (!submitted && now - turnAt >= (ulong)budget && !CombatManager.Instance.IsPlayerReadyToEndTurn(me))
            {
                submitted = true;
                if (ui && round == 1) {
                    var view = game.GetViewport().GetTexture().GetImage();
                    Log($"dialogue {CrewPanel.Transcript} {view.SavePng("user://dialogue.png")}");
                }
                if (ui && round == 2)
                {
                    var view = game.GetViewport().GetTexture().GetImage();
                    Log($"team in combat {view.SavePng("user://ingame-team.png")}");
                    CrewPanel.Toggle();
                }
                if (ui && round == 3)
                {
                    var view = game.GetViewport().GetTexture().GetImage();
                    Log($"effects {view.SavePng("user://effects.png")}");
                    CrewPanel.SampleEffects(false);
                }
                Log($"human end turn={round} elapsed={now - turnAt}ms");
                foreach (var slot in Enumerable.Range(1, requested))
                    Log($"slot={slot} {Crew.Snapshot(slot)} error={Crew.Get(slot).Error}");
                run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, me.PlayerCombatState!.TurnNumber));
            }
            return;
        }
        if (overlay != null)
        {
            var proceed = UiHelper.FindAll<NProceedButton>(overlay).FirstOrDefault(Active);
            if (proceed != null) Click(proceed, "proceed");
            return;
        }
        if (NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } map)
        {
            if (run.MapSelectionSynchronizer.GetVote(me) != null) return;
            if (ui && !sampledMap)
            {
                sampledMap=true;
                selecting=CheckMapLabels();
                async Task CheckMapLabels()
                {
                    var rows=NRun.Instance!.GlobalUi.MultiplayerPlayerContainer.GetChildren()
                        .OfType<NMultiplayerPlayerState>().ToArray();
                    await Until(()=>rows.Count(r=>r.GetNodeOrNull<Label>("CrewVote")?.Visible==true)==requested,
                        "map shows only submitted votes");
                    Check(!rows.Single(r=>r.Player==me).GetNode<Label>("CrewVote").Visible,"no invented vote for host");
                    // Wait for the map opening animation before capturing the ballot.
                    await Task.Delay(5400);
                    Log($"vote view {game.GetViewport().GetTexture().GetImage().SavePng("user://votes.png")}");
                }
                return;
            }
            var point = UiHelper.FindAll<NMapPoint>(map).FirstOrDefault(p => p.State == MapPointState.Travelable && p.IsEnabled);
            if (point != null)
            {
                Log($"vote {point.Point.coord}");
                map.OnMapPointSelectedLocally(point);
                next = now + 500;
            }
            return;
        }
        if (NEventRoom.Instance is { } room)
        {
            var option = UiHelper.FindAll<NEventOptionButton>(room).FirstOrDefault(b => Active(b) && !b.Option.IsLocked);
            if (option != null) Click(option, $"event {option.Event.Id.Entry} proceed={option.Option.IsProceed}");
            else if (UiHelper.FindFirst<NAncientEventLayout>(room)?.GetNodeOrNull<NButton>("%DialogueHitbox") is { } dialogue &&
                Active(dialogue)) Click(dialogue, "dialogue");
        }
    }

    // Only slot 1 ever connects to Codex. Slot 2 can supply a message and
    // change its vote while the human holds the ballot open.
    private static async Task LiveRooms(RunManager run,RunState state)
    {
        var bot=state.GetPlayer(LocalPlayers.Id(1))!;
        var seat=Crew.Get(1);
        async Task Expect(Func<bool> condition,string label)
        {
            for (int i=0;i<410 && !condition();i++) await Task.Delay(100);
            Check(condition(),label+" · "+Crew.Snapshot(1));
        }
        void Tell(string message)
        {
            Log("human "+message);
            TeamChat.Send("@1 "+message);
        }
        var branch=state.Map.StartingMapPoint;
        while (branch.Children.Count==1) branch=branch.Children.First();
        await run.EnterMapCoordDebug(branch.coord,RoomType.Shop,showTransition:false);
        run.MapSelectionSynchronizer.OnLocationChanged(state.MapLocation);
        await Task.Delay(700);
        bot.Gold=1000;
        await PotionCmd.TryToProcure<FruitJuice>(bot);
        foreach (var empty in bot.PotionSlots.Where(p=>p==null).ToArray()) await PotionCmd.TryToProcure<BlockPotion>(bot);
        var routes=MapTravel.GetTravelablePointsFrom(state,branch).OrderBy(p=>p.coord.col).ToArray();
        Check(routes.Length>1,"branch has two routes");
        void Vote(MapPoint p)
        {
            var peer=state.GetPlayer(LocalPlayers.Id(2))!;
            CombatBots.Submit(run.ActionQueueSynchronizer,new VoteForMapCoordAction(peer,state.MapLocation,
                new MegaCrit.Sts2.Core.Multiplayer.Game.MapVote {coord=p.coord,mapGenerationCount=run.MapSelectionSynchronizer.MapGenerationCount}),peer.NetId);
        }
        var old=bot.Creature.MaxHp;
        var gold=bot.Gold;
        Check(!bot.HasOpenPotionSlots && bot.Potions.Any(p=>p is FruitJuice),"full belt with fruit juice");
        Crew.Pause(1,false);
        if (requested==2)
        {
            int before=bot.Deck.Cards.Count;
            bool announced=false,early=false;
            void Heard(ulong who,string text)
            {
                if (who!=bot.NetId || !text.Contains("到手")) return;
                announced=true;
                early=bot.Gold>=gold || bot.Deck.Cards.Count<=before;
            }
            TeamWire.Spoken+=Heard;
            Tell("先留在商店，观察我和2号的地图操作。我先标点，你看到时说一下谁标了几行几列、什么房间，继续留在店里观察2号。等2号投票了才根据他的路线买一张喜欢的卡牌，买成功后说‘到手了’并告诉我他投的列号。买完留在店里等他说话，听到他说出发就直接离店。");
            await Expect(()=>seat.Waiting is {Watch:true,Input.Kind:"shop"},"Codex watching routes inside shop");
            Check(bot.Deck.Cards.Count==before && bot.Gold==gold,"shop held before vote");
            var firstWatch=seat.Waiting!;
            run.FlavorSynchronizer.SendMapPing(routes[^1].coord);
            await Expect(()=>seat.Current?.Kind=="shop","map ping woke shopper without speech");
            Check(System.Environment.TickCount64-firstWatch.Started<firstWatch.DurationMs &&
                RoomBots.ConfirmedDestination(LocalContext.GetMe(state)!)==null,"ping was not counted as a vote or timeout");
            await Expect(()=>seat.Waiting?.Watch==true && seat.Waiting!=firstWatch,"Codex continued watching after the ping");
            Check(bot.Deck.Cards.Count==before && bot.Gold==gold,"no premature purchase on ping");
            var watch=seat.Waiting!;
            Vote(routes[0]);
            await Expect(()=>seat.Current?.Kind=="shop","shop woke for peer vote");
            Check(System.Environment.TickCount64-watch.Started<watch.DurationMs &&
                RoomBots.ConfirmedDestination(state.GetPlayer(LocalPlayers.Id(2))!)==routes[0],"route woke shopper before timeout");
            await Expect(()=>bot.Deck.Cards.Count==before+1 && seat.Waiting!=null,"bought a card then waited");
            TeamWire.Spoken-=Heard;
            Check(announced && !early,"success speech after native purchase");
            await Task.Delay(800);
            Check(seat.Current==null && seat.Waiting!=null,"no polling after purchase");
            TeamWire.Send(LocalPlayers.Id(2),"出发，离开商店啦！");
            await Expect(()=>seat.Current?.Kind=="shop","agent speech woke waiting shopper");
        }
        else
        {
            Tell("请你先喝掉果汁给自己加生命上限，然后买一瓶新药填满药水栏，买完就离开商店。这三个动作一起安排吧。");
            await Expect(()=>bot.Gold<gold && bot.Creature.MaxHp>old && !bot.HasOpenPotionSlots &&
                !bot.Potions.Any(p=>p is FruitJuice),"drank fruit juice and bought a replacement");
        }
        await Expect(()=>seat.Current?.Kind=="map" && !NMapScreen.Instance!.IsOpen,"agent planning route before host opens the map");
        var map=NMapScreen.Instance!;
        map.Open();
        map.SetTravelEnabled(true);
        Tell(requested==1
            ? "先别投票，问问我想走哪条路，等我 1.5 秒。如果没等到我回复，你就自己挑一条喜欢的路线投票。"
            : "先别投票，问问我想走哪条路，等我回答。");
        var beforeReply=CrewPanel.Transcript;
        await Expect(()=>seat.Waiting?.Input.Kind=="map" && RoomBots.ConfirmedDestination(bot)==null,"waited with no vote");
        var transcript=CrewPanel.Transcript;
        Check(transcript!=beforeReply && !string.IsNullOrWhiteSpace(transcript.Split('\n')[^1]),
            "reply reached team chat · "+transcript.Split('\n')[^1]);
        await Task.Delay(750);
        Check(seat.Current==null && RoomBots.ConfirmedDestination(bot)==null,"idle without polling");
        if (requested==2)
        {
            MapCoord? ping=null;
            run.FlavorSynchronizer.MapPingReceived+=(sender,where)=>{ if (sender==bot) ping=where; };
            Tell($"先在下一层第{routes[0].coord.col+1}列标点，然后投这列，保持观察2号票向。他改到第{routes[^1].coord.col+1}列时，你先喝果汁再跟他改票，等我发话。");
            await Expect(()=>RoomBots.ConfirmedDestination(bot)==routes[0] && seat.Waiting!=null,"voted then watching");
            Check(ping==routes[0].coord && seat.Waiting?.Watch==true,"marker sent and watch requested");
            await Task.Delay(800);
            Check(seat.Current==null && seat.Waiting!=null && bot.Creature.MaxHp==old,"own vote did not wake watch");
            Vote(routes[^1]);
            await Expect(()=>RoomBots.ConfirmedDestination(bot)==routes[^1] && bot.Creature.MaxHp>old,
                "peer revote woke Codex without mention, juice and revote confirmed");
        }
        else
        {
            var waiting=seat.Waiting!;
            Check(waiting.DurationMs==1500,"Codex selected a shorter 1500ms wait");
            await Expect(()=>seat.Current?.Kind=="map","no reply woke the waiting player");
            long elapsed=System.Environment.TickCount64-waiting.Started;
            Check(elapsed>=1500 && elapsed<2300,$"fresh request after {elapsed}ms, before model response");
            await Expect(()=>RoomBots.ConfirmedDestination(bot)!=null,"Codex chose its own route after timeout");
            var other=routes.First(p=>p!=RoomBots.ConfirmedDestination(bot));
            Tell($"我改主意了，麻烦改投第 {other.coord.col+1} 列。");
            await Expect(()=>RoomBots.ConfirmedDestination(bot)==other,"revote confirmed");
        }
        Check(run.MapSelectionSynchronizer.GetVote(LocalContext.GetMe(state)!)==null,"host never voted");
        Tell("请撤回这张票，回商店再买一张卡牌，买完离开。");
        var deck=bot.Deck.Cards.Count;
        await Expect(()=>bot.Deck.Cards.Count>deck,"returned to shop and bought a card");
        Crew.Pause(1,true);
        map.Close(false);
        if (requested==2)
        {
            await RelicCmd.Obtain<MegaCrit.Sts2.Core.Models.Relics.MiniatureTent>(bot);
            await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
            run.MapSelectionSynchronizer.OnLocationChanged(state.MapLocation);
            Crew.Pause(1,false);
            Tell("先在营火休息回血，即使满血也选休息。做完留在这里等我的消息，先别做其他操作。");
            var rest=run.RestSiteSynchronizer;
            await Expect(()=>seat.Waiting?.Input.Kind=="rest" && rest.GetOptionsForPlayer(bot).Count>0 &&
                rest.GetOptionsForPlayer(bot).All(o=>o.OptionId!="HEAL"),"Codex waited after actual HEAL with remaining options");
            await Task.Delay(450);
            Check(seat.Current==null && seat.Waiting?.Input.Kind=="rest","no automatic inference after tent rest");
            Tell("继续。看看现在还能做什么，告诉我还可以做哪几项，然后点跳过营火。");
            await Expect(()=>rest.GetOptionsForPlayer(bot).Count==0,"Codex skipped remaining campfire options after message");
            Crew.Pause(1,true);
        }
        await run.EnterMapCoordDebug(routes[0].coord,RoomType.Monster,MapPointType.Monster,showTransition:false);
        await Expect(()=>CombatBots.CurrentTurn(bot)!=null,"combat ready");
        Crew.Pause(1,false);
        if (requested==2)
        {
            int count=bot.Potions.Count();
            Tell("丢弃一瓶药水，注意是丢弃，不要使用。操作成功后等我消息，先不打牌，也不要结束回合。");
            await Expect(()=>bot.Potions.Count()==count-1 && seat.Waiting!=null,"discarded potion during combat and waited");
        }
        Tell("第一步只打一张能出的牌，打完先停下等我说继续，千万别结束回合。");
        var turn=CombatBots.CurrentTurn(bot)!;
        int prior=turn.Actions;
        await Expect(()=>turn.Actions==prior+1 && seat.Waiting!=null,"one play then wait");
        await Task.Delay(900);
        Check(!turn.Finished && turn.Actions==prior+1 && seat.Current==null,"no implicit end or additional play");
        Tell("继续。再打一张能出的牌，随后看一下最新局面再决定剩下的动作，最后结束本回合。");
        await Expect(()=>turn.Actions>=prior+2 && seat.Current?.Kind=="combat","observed after second play");
        await Expect(()=>turn.Finished,"explicit end turn");
        if (requested==2)
        {
            int played=turn.Actions;
            Tell("我们还没结束，请撤回结束，再打出一张牌，然后重新结束回合。这三件事一起安排。");
            await PlayerCmd.GainEnergy(3,bot);
            await Expect(()=>turn.Actions>played && turn.Finished,"undo, play and end confirmed");
        }
    }

    // Keep a real, already-submitted vote open. No polling, fake clock or
    // injected expiry signal: the seat must initiate each re-observation.
    private static Func<Observation,string>? waitCheck;
    private static async Task CheckWaitTiming(Player bot)
    {
        var seat=Crew.Get(1);
        var defaults=Crew.Config(1);
        var calls=new List<(Observation View,long At)>();
        bool Expired(int i)=>calls[i].View.Results.Count(x=>x.Contains("主动等待已到期"))==1;
        waitCheck=view=>
        {
            calls.Add((view,System.Environment.TickCount64));
            return calls.Count switch {
                1 => """{"action":[],"next":"wait"}""",
                2 => """{"action":[0],"next":"watch","waitMs":600}""",
                3 => """{"action":[],"next":"wait","waitMs":60000}""",
                4 or 6 => """{"action":[],"next":"watch","waitMs":500}""",
                _ => """{"action":[],"next":"keep"}"""
            };
        };
        TeamChat.Send("@1 等一下");
        async Task<PlayerSeat.Wait> Waiting(int call,int ms)
        {
            await Until(()=>calls.Count==call && seat.Waiting?.DurationMs==ms,$"wait {call} duration={ms}ms");
            return seat.Waiting!;
        }
        async Task Expiry(int call,PlayerSeat.Wait wait)
        {
            await Until(()=>calls.Count==call+1,$"wake once after wait {call}");
            var elapsed=calls[call].At-wait.Started;
            Check(Expired(call) && elapsed>=wait.DurationMs && elapsed<wait.DurationMs+750,
                $"wait {call} expired with current observation after {elapsed}ms");
        }
        var initial=await Waiting(1,5000);
        Check(calls[0].View.Settings.MaxWaitMs==5000,"default wait limit in observation");
        await Expiry(1,initial);
        var shortWait=await Waiting(2,600);
        Check(shortWait.Watch && RunManager.Instance.TreasureRoomRelicSynchronizer.GetPlayerVote(bot).index==0,
            "short watch begins after native vote");
        await Expiry(2,shortWait);
        Check(calls[2].View.Results.Any(x=>x.Contains("已执行")),"fresh results after watch expiry");
        var capped=await Waiting(3,5000);
        await Task.Delay(300);
        Crew.Save(1,defaults with {MaxWaitMs=1000});
        Check(capped==seat.Waiting && capped.DurationMs==1000,"live setting limits the original wait without resetting it");
        await Expiry(3,capped);
        await Waiting(4,500);
        Check(calls[3].View.Settings.MaxWaitMs==1000,"updated limit in observation");
        TeamChat.Send("@1 提前回复");
        await Until(()=>calls.Count==5 && seat.Waiting==null,"speech wakes early");
        await Task.Delay(700);
        Check(calls.Count==5 && !Expired(4) && calls[4].View.Message?.EndsWith("提前回复")==true,
            "early reply retired old deadline");
        TeamChat.Send("@1 再等等");
        await Waiting(6,500);
        TeamChat.Send("@1 /wait");
        await Task.Delay(700);
        Check(Crew.Paused(1) && seat.Waiting==null && calls.Count==6,"manual pause cancels expiry");
        TeamChat.Send("@1 /go");
        await Until(()=>calls.Count==7 && !Expired(6),"resume did not inherit expired timer");
        Crew.Save(1,defaults);
        waitCheck=null;
    }

    private static int sharedRequests,watched,goldRequests;
    private static bool testGold;
    private static string? watching;
    private static async Task CheckVoteWatch(string kind,string change,Func<bool> changed)
    {
        if (requested>=2)
        {
            watching=kind;
            watched=0;
            TeamChat.Send("@2 看票");
            await Until(()=>Crew.Get(2).Waiting?.Watch==true,kind+" watching");
            await Task.Delay(250);
            Check(watched==0,kind+" no new decision while unchanged");
        }
        TeamChat.Send("@1 "+change);
        await Until(changed,kind+" vote changed on request");
        if (requested>=2)
        {
            await Until(()=>watched==1,kind+" observer got actual vote change without mention");
            TeamChat.Send("@2 看票");
            await Until(()=>Crew.Get(2).Waiting?.Watch==true,kind+" waiting after vote");
            TeamChat.Send("@2 /go");
            await Until(()=>watched==2,kind+" /go reopened submitted vote");
            watching=null;
        }
    }
    private static Func<Observation,string?>? probe;
    private static bool startedRooms;
    private static async Task Rooms(RunManager run,RunState state)
    {
        var human=LocalContext.GetMe(state)!;
        var bots=state.Players.Where(p=>p!=human).ToList();
        void Check(bool ok,string msg) { if(!ok) throw new InvalidOperationException(msg);Log("PASS "+msg); }
        SaveManager.Instance.MarkFtueAsComplete("rest_site_ftue");
        SaveManager.Instance.MarkFtueAsComplete("obtain_relic_ftue");
        var before=state.Players.Select(p=>p.Relics.Count).ToArray();
        var gold=state.Players.Select(p=>p.Gold).ToArray();
        Log("entering treasure");
        await run.EnterMapCoordDebug(state.Map.StartingMapPoint.coord,RoomType.Treasure,showTransition:false);
        await Task.Delay(500);
        var chest=NRun.Instance!.TreasureRoom!;
        Log("opening chest");
        chest.GetNode<NClickableControl>("Chest").ForceClick();
        await Task.Delay(1700);
        var choices=UiHelper.FindAll<NTreasureRoomRelicHolder>(chest).Where(c=>c.IsVisibleInTree()&&c.IsEnabled).ToList();
        Log($"visible holders={choices.Count} catchment="+string.Join(",",choices.Select(c=>c.GetGlobalRect().ToString())));
        Check(choices.Count==state.Players.Count,"all holders visible");
        var sync=run.TreasureRoomRelicSynchronizer;
        var votes=bots.Select(p=>sync.GetPlayerVote(p).index).ToArray();
        Check(votes.Distinct().Count()==bots.Count&&!votes.Contains(null),"independent bot votes");
        await CheckVoteWatch("chest","改选1",()=>sync.GetPlayerVote(bots[0]).index==1);
        await CheckWaitTiming(bots[0]);
        Check(sync.GetPlayerVote(bots[0]).index==0,"treasure vote restored");
        var chosen=choices.First(c=>!votes.Contains(c.Index)); chosen.ForceClick();
        var end=Time.GetTicksMsec()+12000;
        while(!chest.ProceedButton.IsEnabled && Time.GetTicksMsec()<end) await Task.Delay(80);
        await Task.Delay(500);
        Check(chest.ProceedButton.IsEnabled,"treasure released human");
        Check(state.Players.Select((p,i)=>p.Gold>gold[i]&&p.Relics.Count>before[i]).All(b=>b),"all received gold and relic");
        Log("entering rest");
        await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
        await Task.Delay(2200);
        Check(NRestSiteRoom.Instance!.Characters.Count==state.Players.Count,"all rest characters");
        Check(CheckedGoals.Count==bots.Count,"isolated chest goals inform rest actions");
        Check(bots.All(p=>run.RestSiteSynchronizer.GetOptionsForPlayer(p).Count==0),"all agents rested");
        Check(run.RestSiteSynchronizer.GetOptionsForPlayer(human).Count>0 && !NMapScreen.Instance!.IsOpen &&
              bots.All(p=>Crew.Get(LocalPlayers.Slot(p.NetId)).Waiting?.Input.Kind=="map"),
              "agents see routes while the human still has a rest choice");
        if (bots.Count>=2)
        {
            int priorMessages=sharedRequests;
            TeamWire.Send(bots[0].NetId,"我好了。");
            await Until(()=>sharedRequests==priorMessages+bots.Count-1 &&
                bots.All(p=>Crew.Get(LocalPlayers.Slot(p.NetId)).Waiting?.Input.Kind=="map"),"waiting peers heard the agent");
            TeamWire.Send(bots[0].NetId,"@2 /wait");
            await Task.Delay(350);
            Check(sharedRequests==priorMessages+bots.Count-1 && !Crew.Paused(2) &&
                Crew.Get(2).Team.Any(x=>x.Contains("@2 /wait")),"agent speech kept as context, no echo loop or control");
        }
        foreach(var bot in bots)
        {
            bot.Gold=1000;
            foreach(var empty in bot.PotionSlots.Where(p=>p==null).ToArray()) await PotionCmd.TryToProcure<BlockPotion>(bot);
        }
        Check(bots.All(p=>!p.HasOpenPotionSlots),"full potion belts");
        var oldPotion=bots.Select(p=>p.PotionSlots[0]).ToArray();
        var oldDeck=bots.Select(p=>p.Deck.Cards.Count).ToArray();
        var price=bots.Select(p=>p.Gold).ToArray();
        Log("entering shop");
        var shopping=new List<Observation>();
        var maps=run.MapSelectionSynchronizer;
        probe=view=>{
            if (view.Kind!="shop" || view.Seat!=1) return null;
            shopping.Add(view);
            if (shopping.Count==1) return """{"action":[],"next":"wait"}""";
            return RoomBots.ConfirmedDestination(human)==null ? """{"action":[],"next":"watch"}""" : null;
        };
        await run.EnterRoomDebug(RoomType.Shop,showTransition:false);
        await Until(()=>Crew.Get(1).Waiting?.Input.Kind=="shop","shopper waiting inside merchant");
        maps.OnLocationChanged(state.MapLocation);
        var dest=MapTravel.GetTravelablePointsFrom(state,state.CurrentMapPoint!).First();
        string ping=$"创建者 · 地图标点 {dest.coord.row}行{dest.coord.col+1}列 {dest.PointType}";
        run.FlavorSynchronizer.SendMapPing(dest.coord);
        await Task.Delay(400);
        Check(shopping.Count==1 && Crew.Get(1).Results.Contains(ping),"wait retained the actual ping without waking");
        TeamChat.Send("@1 开始观察");
        await Until(()=>Crew.Get(1).Waiting?.Watch==true,"shopper watching");
        Check(shopping[^1].Results.Count(x=>x==ping)==1,"ping seen once on next observation");
        await Task.Delay(300);
        int beforePing=shopping.Count;
        run.FlavorSynchronizer.SendMapPing(dest.coord);
        await Until(()=>shopping.Count>beforePing && Crew.Get(1).Waiting?.Watch==true,"map ping woke shopper");
        Check(shopping[^1].Message==null && shopping[^1].Results.Count(x=>x==ping)==1 &&
            RoomBots.ConfirmedDestination(human)==null,"actual sender, coordinate and type, no invented vote");
        await Task.Delay(300);
        Check(shopping.Count==beforePing+1,"stationary shop did not repeatedly wake for the ping");
        maps.OnLocalPlayerVotedFor(dest.coord);
        await Until(()=>RoomBots.ConfirmedDestination(human)==dest,"human vote while agent still in shop");
        await Until(()=>shopping.Count>beforePing+1,"native vote woke shopper");
        var fresh=shopping[beforePing+1];
        Check(fresh.Message==null && fresh.Results.Count(x=>x.StartsWith("创建者 · 地图投票"))==1 &&
            !fresh.Results.Contains(ping) && System.Text.Json.JsonSerializer.SerializeToElement(fresh.State).TryGetProperty("votes",out var mapVotes) &&
            mapVotes.EnumerateArray().Any(v=>v.GetProperty("col").GetInt32()==dest.coord.col+1 && v.GetProperty("type").GetString()==dest.PointType.ToString()),
            "confirmed map vote woke the shopper with current route");
        probe=null;
        end=Time.GetTicksMsec()+10000;
        while(ShopSteps.Values.Count(i=>i==5)!=bots.Count && Time.GetTicksMsec()<end) await Task.Delay(80);
        await Task.Delay(250);
        Check(keptCart,"model kept pending purchases while replying");
        Check(bots.Select((p,i)=>p.Gold<price[i]).All(ok=>ok),"purchases");
        Check(bots.Select((p,i)=>!p.HasOpenPotionSlots && p.PotionSlots[0]!=oldPotion[i]).All(ok=>ok),"shop discard and replace");
        Check(ShopSteps.Values.Count(i=>i==5)==bots.Count && bots.Select((p,i)=>p.Deck.Cards.Count==oldDeck[i]+1 &&
            run.MerchantSynchronizer.GetInventoryFor(p).CardRemovalEntry!.Used).All(ok=>ok),
            "shop reopens after purchase, batches two cards, removes exactly one, exits explicitly");
        Log("leaving shop");
        maps.OnLocationChanged(state.MapLocation);
        foreach (var bot in bots.Take(2)) await RelicCmd.Obtain<MegaCrit.Sts2.Core.Models.Relics.MiniatureTent>(bot);
        int batched=0,upgrades=bots.Count>1 ? bots[1].Deck.Cards.Count(c=>c.IsUpgraded) : 0;
        var camp=new List<Observation>();
        probe=view=>{
            if (view.Kind!="rest") return null;
            if (view.Seat==2)
            {
                if (++batched==1) return "{\"next\":\"wait\",\"action\":["+
                    Button(view.Options,"HEAL ").Trim('[',']')+","+Button(view.Options,"SMITH ").Trim('[',']')+"]}";
                return "{\"next\":\"submit\",\"action\":"+Button(view.Options,"跳过营火")+"}";
            }
            if (view.Seat!=1) return null;
            camp.Add(view);
            if (camp.Count==1) return "{\"next\":\"wait\",\"action\":"+Button(view.Options,"HEAL ")+"}";
            if (view.Message==null) return """{"action":[],"next":"wait"}""";
            return "{\"next\":\"submit\",\"action\":"+Button(view.Options,"跳过营火")+"}";
        };
        await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
        Check(state.CurrentRoom is RestSiteRoom,"no exit deadlock");
        await Until(()=>Crew.Get(1).Waiting?.Input.Kind=="rest","campfire still open after heal");
        await Task.Delay(350);
        int remaining=run.RestSiteSynchronizer.GetOptionsForPlayer(bots[0]).Count;
        bool stillWaiting=camp.Count==1 && remaining>0;
        Log($"probe tent decisions={camp.Count} remaining={remaining} preservedWait={stillWaiting}");
        TeamChat.Send("@1 继续");
        await Until(()=>run.RestSiteSynchronizer.GetOptionsForPlayer(bots[0]).Count==0,"campfire release on message");
        if (bots.Count>1)
        {
            await Until(()=>Crew.Get(2).Waiting?.Input.Kind=="rest","wait after reindexed batch");
            Check(batched==1 && bots[1].Deck.Cards.Count(c=>c.IsUpgraded)==upgrades+1 &&
                run.RestSiteSynchronizer.GetOptionsForPlayer(bots[1]).All(o=>o.OptionId is not ("HEAL" or "SMITH")),
                "HEAL then SMITH used original actions despite new indexes, one campfire plan");
            TeamChat.Send("@2 继续");
            await Until(()=>run.RestSiteSynchronizer.GetOptionsForPlayer(bots[1]).Count==0,"campfire after batch");
        }
        probe=null;
        foreach (var bot in bots.Take(2))
            await RelicCmd.Remove(bot.Relics.OfType<MegaCrit.Sts2.Core.Models.Relics.MiniatureTent>().Single());
        Check(stillWaiting && camp.Count==2 && !camp[1].Options.Contains("HEAL ") && camp[1].Options.Contains("SMITH ") &&
            camp[1].Results.Any(x=>x.Contains("HEAL")),"wait survived reduced campfire menu, fresh options on wake");
        await Task.Delay(1000);
        var botGold=bots.Select(p=>p.Gold).ToArray();
        var botDeck=bots.Select(p=>p.Deck.Cards.Count).ToArray();
        Log("entering rewards");
        oldPotion=bots.Select(p=>p.PotionSlots[0]).ToArray();
        testGold=true;
        var claim=Task.WhenAll(bots.Select(p=>RewardsCmd.OfferCustom(p,[new GoldReward(7,p),new CardReward(CardCreationOptions.ForRoom(p,RoomType.Monster),3,p),
            new PotionReward(ModelDb.Potion<StrengthPotion>().ToMutable(),p)])));
        await Until(()=>bots.Select((p,i)=>p.Gold==botGold[i]+7 && Crew.Get(LocalPlayers.Slot(p.NetId)).Waiting!=null).All(x=>x),
            "gold confirmed before wait");
        await Task.Delay(350);
        Check(goldRequests==bots.Count && !claim.IsCompleted,"one decision per seat, rewards still open");
        testGold=false;
        TeamChat.Send("继续领奖");
        await claim;
        Check(bots.Select((p,i)=>p.PotionSlots[0] is StrengthPotion && p.PotionSlots[0]!=oldPotion[i]).All(ok=>ok),"reward discard and replace");
        Check(bots.Select((p,i)=>p.Gold>=botGold[i]+7 && p.Deck.Cards.Count>botDeck[i]).All(v=>v),"card and gold rewards");
        Log("entering shared event");
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<JungleMazeAdventure>(),showTransition:false);
        await Task.Delay(1200);
        var ev=run.EventSynchronizer;
        Check(bots.All(p=>ev.GetPlayerVote(p)==1),"shared event agent votes");
        await CheckVoteWatch("event","改选0",()=>ev.GetPlayerVote(bots[0])==0);
        TeamChat.Send("@1 改选1");
        await Until(()=>ev.GetPlayerVote(bots[0])==1,"shared event vote restored");
        ev.ChooseLocalOption(1);
        await Task.Delay(2800);
        Check(ev.Events.All(e=>e.IsFinished),"shared event all finish");
        Log("entering multi-page event");
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<ColossalFlower>(),showTransition:false);
        await Task.Delay(2700);
        Check(bots.All(p=>ev.GetEventForPlayer(p).IsFinished),"multi-page event agents finish");
        ev.ChooseLocalOption(0);
        await Task.Delay(700);
        Check(ev.Events.All(e=>e.IsFinished),"multi-page all finish");
        foreach(var p in bots) p.Gold=300;
        var original = run.RewardsSetSynchronizer.GetNextRewardIds().ToArray();
        Log("entering crystal sphere event");
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<CrystalSphere>(),showTransition:false);
        await Task.Delay(4000);
        Check(bots.All(p=>ev.GetEventForPlayer(p).IsFinished),"crystal sphere agents finish");
        var after=run.RewardsSetSynchronizer.GetNextRewardIds().ToArray();
        Check(after.Skip(1).Select((id,i)=>id>original[i+1]&&run.RewardsSetSynchronizer.IsRewardsSetCompleted(bots[i],id-1)).All(v=>v),"every agent claimed sphere rewards");
        Check(RoomBots.Majority([(2,false),(1,true),(2,false)])==2 &&
              RoomBots.Majority([(2,false),(1,true)])==1 &&
              RoomBots.Majority([(1,true),(-1,false)])==-1,"plurality, tie and missing human vote");
        // Inject the same native readiness signal produced by the terminal reward
        // button, withholding one peer so this fixture doesn't change acts.
        if (bots.Count>1)
        {
            var syncAct=run.ActChangeSynchronizer;
            syncAct.SetLocalPlayerReady();
            var ready=HarmonyLib.Traverse.Create(syncAct).Field<List<bool>>("_readyPlayers").Value;
            await Until(()=>bots.All(p=>Crew.Get(LocalPlayers.Slot(p.NetId)).Waiting?.Input.Kind=="act"),"act readiness waits for model");
            Check(bots.All(p=>!ready[state.GetPlayerSlotIndex(p)]),"human readiness cannot commit other seats");
            TeamChat.Send("@1 准备");
            await Until(()=>ready[state.GetPlayerSlotIndex(bots[0])],"explicit act readiness accepted");
            Check(!ready[state.GetPlayerSlotIndex(bots[1])],"other seat still waiting");
            // The fixture changes rooms instead of completing the act.
            ready[state.GetPlayerSlotIndex(human)]=ready[state.GetPlayerSlotIndex(bots[0])]=false;
        }
        foreach (var bot in bots)
        {
            int slot=LocalPlayers.Slot(bot.NetId);
            Crew.Save(slot,Crew.Config(slot) with {Follow=Follow.Event|Follow.Route|Follow.Relic});
        }
        int prior=sharedRequests;
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<JungleMazeAdventure>(),showTransition:false);
        await Task.Delay(1150);
        Check(bots.All(p=>ev.GetPlayerVote(p)==null),"no agent before human vote");
        ev.ChooseLocalOption(1);
        await Task.Delay(2300);
        Check(ev.Events.All(e=>e.IsFinished) && sharedRequests==prior,"shared event followed without inference");

        var counts=state.Players.Select(p=>p.Relics.Count).ToArray();
        var branch=state.CurrentMapPoint!;
        while (branch.Children.Count()==1) branch=branch.Children.First();
        if (state.CurrentMapPoint!=branch) await run.EnterMapCoordDebug(branch.coord,RoomType.Treasure,showTransition:false);
        else await run.EnterRoomDebug(RoomType.Treasure,showTransition:false);
        await Task.Delay(700);
        chest=NRun.Instance!.TreasureRoom!;
        chest.GetNode<NClickableControl>("Chest").ForceClick();
        await Task.Delay(1750);
        Check(bots.All(p=>!sync.GetPlayerVote(p).voteReceived),"human first chest");
        var first=sync.CurrentRelics![0];
        UiHelper.FindAll<NTreasureRoomRelicHolder>(chest).First(h=>h.IsVisibleInTree() && h.Index==0 && h.IsEnabled).ForceClick();
        await Until(()=>chest.ProceedButton.IsEnabled,"follow chest complete");
        Check(sharedRequests==prior && human.Relics.Any(r=>r.Id==first.Id) &&
            state.Players.Select((p,i)=>p.Relics.Count>counts[i]).All(b=>b),"human relic reserved, remaining relics distributed without inference");
        // EnterMapCoordDebug bypasses the move action that normally retires
        // the opening vote. Notify the native synchronizer of that debug warp.
        run.MapSelectionSynchronizer.OnLocationChanged(state.MapLocation);
        chest.ProceedButton.ForceClick();
        await Until(()=>NMapScreen.Instance is {IsOpen:true, IsTravelEnabled:true, IsTraveling:false},"open map after treasure");
        await Task.Delay(450);
        var routes=MapTravel.GetTravelablePointsFrom(state,state.CurrentMapPoint!).OrderBy(p=>p.coord.col).ToArray();
        Log($"branch {state.CurrentMapCoord} routes={routes.Length} votes={bots.Count(p=>run.MapSelectionSynchronizer.GetVote(p)!=null)}");
        Check(routes.Length>1 && bots.All(p=>run.MapSelectionSynchronizer.GetVote(p)==null),"branching route waits for human");
        var target=routes[^1].coord;
        run.MapSelectionSynchronizer.OnLocalPlayerVotedFor(target);
        await Until(()=>state.CurrentMapCoord==target,"party followed human to last branch");
        Check(sharedRequests==prior,"no model called for shared decisions");
        Log("curse counts="+string.Join(",",state.Players.Select(p=>p.Deck.Cards.Count(c=>c.Id.Entry=="DOUBT"))));
    }
    private static bool Active(NButton b) => b.IsVisibleInTree() && b.IsEnabled;

    private static void Click(NButton button, string action)
    {
        Log(action);
        button.ForceClick();
        next = Time.GetTicksMsec() + 550;
    }
}
