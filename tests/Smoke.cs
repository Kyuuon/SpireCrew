using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Entities.Cards;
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

// Only the combat suite can use a local model. UI and room checks use fixed answers.
internal static partial class Smoke
{
    private static readonly bool ui = System.Environment.GetEnvironmentVariable("CREW_UI") == "1";
    private static readonly bool rooms = System.Environment.GetEnvironmentVariable("CREW_ROOMS") == "1";
    public static bool Fixture => ui || rooms || control || QuickReloadTest.Enabled;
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
        if (invalidRemoval && request.Kind=="choice")
            return """{"action":[999]}""";
        if (supportAttempt>0 && request.Kind=="combat" && request.Seat==1)
        {
            if (supportAttempt++==1) return """{"action":{"plays":[[999,1]]}}""";
            var play=Regex.Match(request.Options,@"(?m)^(\d+) (?:STRIKE|DEFEND)\w*\+? cost=1 [^\n]*?targets=(-?\d+)");
            if (!play.Success) throw new Exception("Expected a playable starter after support");
            return $"{{\"action\":{{\"plays\":[[{play.Groups[1].Value},{play.Groups[2].Value}]]}}}}";
        }
        if (request.Kind is "map" or "chest" or "event") sharedRequests++;
        string prompt="\n"+request.Options;
        var action=FixtureAction(prompt);
        if (control && request.Kind=="rest") return """{"action":[]}""";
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
        return "{\"action\":"+action+"}";
    }
    private static readonly HashSet<int> CheckedGoals=[];
    private static readonly Dictionary<int,int> ShopSteps=[];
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
            5 => "[]",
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
            "shop" => rooms ? ShopAction(slot,prompt) : "[]",
            "reward" when prompt.Contains("当前不可选：PotionReward") =>
                "["+Regex.Match(prompt,@"(?m)^(\d+) 丢弃栏位 0 ").Groups[1].Value+"]",
            "reward" => "[" + string.Join(',', Regex.Matches(prompt, @"(?m)^(\d+) (GoldReward|CardReward|PotionReward)\b")
                .Select(match => match.Groups[1].Value)) + "]",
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
            if (!path.Replace('\\', '/').EndsWith(QuickReloadTest.Enabled ? "/SpireCrew08PeerQuickSL" : "/SpireCrew08Sandbox", StringComparison.OrdinalIgnoreCase))
            {
                stopped = true;
                GD.Print("[CrewTest] Disabled outside SpireCrew08Sandbox");
                return;
            }
            checkedPath = true;
            budget = int.TryParse(OS.GetEnvironment("CREW_HUMAN_MS"),out int b) ? b : 10000;
            started = Time.GetTicksMsec();
            requested = int.TryParse(OS.GetEnvironment("CREW_BOTS"), out var count) ? count : 2;
            Log($"sandbox={path} bots={requested}");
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
            if (control) Crew.Pause(1,true);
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
                selecting = Rooms(run,state);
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
                    if (Crew.Paused(2)) throw new Exception("plain speech changed pause");
                    ChatAnswer="""{"pause":true,"say":"好，等你。"}""";
                    TeamChat.Send("@2 你先别打，我看看牌");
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

    private static int sharedRequests;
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
        await run.EnterRoomDebug(RoomType.Shop,showTransition:false);
        end=Time.GetTicksMsec()+10000;
        while(ShopSteps.Values.Count(i=>i==5)!=bots.Count && Time.GetTicksMsec()<end) await Task.Delay(80);
        await Task.Delay(250);
        Check(bots.Select((p,i)=>p.Gold<price[i]).All(ok=>ok),"purchases");
        Check(bots.Select((p,i)=>!p.HasOpenPotionSlots && p.PotionSlots[0]!=oldPotion[i]).All(ok=>ok),"shop discard and replace");
        Check(ShopSteps.Values.Count(i=>i==5)==bots.Count && bots.Select((p,i)=>p.Deck.Cards.Count==oldDeck[i]+1 &&
            run.MerchantSynchronizer.GetInventoryFor(p).CardRemovalEntry!.Used).All(ok=>ok),
            "shop reopens after purchase, batches two cards, removes exactly one, exits explicitly");
        Log("leaving shop");
        await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
        Check(state.CurrentRoom is RestSiteRoom,"no exit deadlock");
        await Task.Delay(1400);
        var botGold=bots.Select(p=>p.Gold).ToArray();
        var botDeck=bots.Select(p=>p.Deck.Cards.Count).ToArray();
        Log("entering rewards");
        oldPotion=bots.Select(p=>p.PotionSlots[0]).ToArray();
        await Task.WhenAll(bots.Select(p=>RewardsCmd.OfferCustom(p,[new GoldReward(7,p),new CardReward(CardCreationOptions.ForRoom(p,RoomType.Monster),3,p),
            new PotionReward(ModelDb.Potion<StrengthPotion>().ToMutable(),p)])));
        Check(bots.Select((p,i)=>p.PotionSlots[0] is StrengthPotion && p.PotionSlots[0]!=oldPotion[i]).All(ok=>ok),"reward discard and replace");
        Check(bots.Select((p,i)=>p.Gold>=botGold[i]+7 && p.Deck.Cards.Count>botDeck[i]).All(v=>v),"card and gold rewards");
        Log("entering shared event");
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<JungleMazeAdventure>(),showTransition:false);
        await Task.Delay(1200);
        var ev=run.EventSynchronizer;
        Check(bots.All(p=>ev.GetPlayerVote(p).HasValue),"shared event agent votes");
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
