using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rewards;

namespace SpireCrew;

internal static partial class Smoke
{
    private static readonly bool control=OS.GetEnvironment("CREW_CONTROL")=="1";
    private static bool breakShopObserver;
    private static bool invalidRemoval;

    [HarmonyLib.HarmonyPatch(typeof(NMerchantInventory),nameof(NMerchantInventory.Open))]
    private static class LegacyShopObserver
    {
        private static void Postfix()
        {
            if (!breakShopObserver) return;
            breakShopObserver=false;
            throw new MissingMethodException("MerchantInventory.get_AllEntries()");
        }
    }
    private static void Check(bool ok,string check)
    {
        if (!ok) throw new InvalidOperationException(check);
        Log("PASS "+check);
    }
    private static async Task Until(Func<bool> done,string check)
    {
        for (int i=0;i<125 && !done();i++) await Task.Delay(80);
        Check(done(),check);
    }
    private static async Task ManualCombat(RunManager run,RunState state)
    {
        var me=LocalContext.GetMe(state)!;
        var bot=state.GetPlayer(LocalPlayers.Id(1))!;
        // A lost echo must not become a manual pause.
        var waiting=HarmonyLib.Traverse.Create(typeof(SeatActions)).Field<Dictionary<ulong,(List<Type>,long)>>("Waiting").Value;
        Crew.Pause(1,false);
        waiting[bot.NetId]=([typeof(MegaCrit.Sts2.Core.GameActions.NetVoteForMapCoordAction)],0);
        SeatActions.Tick(state);
        Check(Crew.Retrying(1) && !Crew.Paused(1) && !SeatActions.Busy(bot.NetId),"expired vote released");
        Crew.Pause(1,true);
        var key=CrewKeys.SwitchKey;
        Log("switch key "+key);
        await Task.Delay(550);
        Check(run.MapSelectionSynchronizer.GetVote(bot)==null,"expired vote not resent");
        TestKeyboard.Press(Key.F6,ctrl:true);
        Check(Manual.Controls(bot.NetId) && LocalContext.GetMe(state)==me,"control seat, keep network identity");
        var map=NMapScreen.Instance!;
        var point=UiHelper.FindAll<NMapPoint>(map).First(p=>p.State==MapPointState.Travelable && p.IsEnabled);
        map.OnMapPointSelectedLocally(point);
        await Until(()=>run.MapSelectionSynchronizer.GetVote(bot)!=null,"map vote for controlled player");
        Check(run.MapSelectionSynchronizer.GetVote(me)==null,"human vote untouched");
        TestKeyboard.Press(Key.F6,ctrl:true);
        Check(Manual.Slot==0,"return to own player");
        Crew.Pause(1,false);
        var ballot=RoomBots.ChatBallot(bot)!;
        Check(ballot.Describe(MapView.Full).Contains("本幕") && ballot.Describe(MapView.Routes).Contains("最短步数") &&
              !ballot.Describe(MapView.Nearby).Contains("最短步数"),"map detail levels");
        if (requested>1)
        {
            var follower=state.GetPlayer(LocalPlayers.Id(2))!;
            Crew.Pause(2,false);
            ChatAnswer="""{"route":-1,"say":"already voted"}""";
            TeamChat.Send("@2 这次跟我投");
            await Task.Delay(450);
            Check(CrewPanel.Transcript.Contains("这次跟") && !CrewPanel.Transcript.Contains("already voted") &&
                RoomBots.Confirmed(follower)==null,"agreement waits for the real human vote");
            NGame.Instance!.GetViewport().GetTexture().GetImage().SavePng("user://map-votes.png");
        }
        map.OnMapPointSelectedLocally(point);
        await Until(()=>run.ActionQueueSynchronizer.CombatState==ActionSynchronizerCombatState.PlayPhase,"entered combat");
        Check(ballot.Commit(1,me.NetId,0)==null,"map agreement expired after travel");
        await Task.Delay(600);
        var ui=NCombatRoom.Instance!.Ui;
        var original=me.PlayerCombatState!.Hand.Cards.ToArray();
        var session=Crew.Get(1).Session;
        Check(Crew.Get(1).Current!=null,"model request pending");
        var originalRequest=Crew.Get(1).Current;
        Check(Crew.CanRetry(1),"manual retry available during inference");
        await CrewPanel.CheckRetryButton();
        await Until(()=>Crew.Get(1).Current is {} next && next!=originalRequest,"request replaced manually");
        Check(Crew.Get(1).Session==session,"manual retry kept the same seat");
        Check(Manual.Switch(1),"take combat seat");
        delayed.SetResult("""{"action":{"plays":[]},"say":"stale message"}""");
        await Task.Delay(600);
        Check(!CrewPanel.Transcript.Contains("stale message") && !CombatManager.Instance.IsPlayerReadyToEndTurn(bot),
            "late model answer ignored");
        var hand=ui.Hand.ActiveHolders.Select(h=>h.CardNode?.Model).ToArray();
        Check(hand.Length>0 && hand.All(c=>c?.Owner==bot),"native hand ownership");
        var defense=hand.First(c=>c!=null && c.CanPlayTargeting(null))!;
        Check(defense.TryManualPlay(null),"play from controlled hand");
        await Until(()=>!bot.PlayerCombatState!.Hand.Cards.Contains(defense),"game resolved manual play");
        Check(original.SequenceEqual(me.PlayerCombatState.Hand.Cards),"human hand unchanged");
        await Task.Delay(480);
        ui.EndTurnButton.CallReleaseLogic();
        await Until(()=>CombatManager.Instance.IsPlayerReadyToEndTurn(bot),"end native turn");
        Check(!CombatManager.Instance.IsPlayerReadyToEndTurn(me),"human turn still active");
        Check(Manual.Switch(0),"release combat seat");
        await Task.Delay(250);
        Check(ui.Hand.ActiveHolders.Select(h=>h.CardNode?.Model).SequenceEqual(original),"restore native hand");
        Check(Crew.Get(1).Session==session && !Crew.Paused(1),"same agent session resumed");
        await CombatSupport(run,bot,me);
        ui.EndTurnButton.CallReleaseLogic();
        await Until(()=>finished>0,"team advanced after handover");
    }

    private static async Task CombatSupport(RunManager run, Player bot, Player human)
    {
        var config=Crew.Config(1);
        const string hand="hand (for coordination only)";
        Crew.Save(1,config with { ViewHands=true });
        var observation=CombatBots.Describe(bot);
        Check(observation.Contains(hand) && observation.Contains(human.PlayerCombatState!.Hand.Cards[0].Id.Entry),
            "optional ally hand observation");
        Crew.Save(1,config with { ViewHands=false });
        Check(!CombatBots.Describe(bot).Contains(hand),"private hands omitted");
        Crew.Save(1,config);

        var manager=CombatManager.Instance;
        var turn=CombatBots.CurrentTurn(bot)!;
        int resumed=0;
        void OnResume(Player player) { if (player==bot) resumed++; }
        manager.PlayerUnendedTurn+=OnResume;
        try
        {
            await PlayerCmd.SetEnergy(0,bot);
            // Leave the manual end through the native action. The deterministic
            // model will now end automatically with no energy.
            CombatBots.Submit(run.ActionQueueSynchronizer,new UndoEndPlayerTurnAction(bot,turn.Number),bot.NetId);
            await Until(()=>resumed==1 && manager.IsPlayerReadyToEndTurn(bot),"automatic end at zero energy");
            await Task.Delay(200);
            var actions=turn.Actions;
            supportAttempt=1;
            await PlayerCmd.GainEnergy(2,bot);
            await Until(()=>resumed==2 && turn.Actions>actions && manager.IsPlayerReadyToEndTurn(bot),
                "automatic undo and agent play after teammate energy");
            Check(supportAttempt==3,"retried one invalid plan, preserved model authority");
            await Task.Delay(450);
            Check(resumed==2 && !Crew.Paused(1) && !manager.IsPlayerReadyToEndTurn(human) &&
                Crew.Get(1).TurnCount==1,"one undo per grant, no loop or duplicate turn count");
            var source=manager.DebugOnlyGetState()!.CreateCard<MegaCrit.Sts2.Core.Models.Cards.Underworld>(human);
            await PowerCmd.Apply<MegaCrit.Sts2.Core.Models.Powers.UnderworldPower>(
                new MegaCrit.Sts2.Core.GameActions.Multiplayer.ThrowingPlayerChoiceContext(),human.Creature,1,human.Creature,source,true);
            Check(CombatBots.Describe(bot).Contains("[配合"),"active team effect described to agent");
            await Until(()=>resumed==3 && manager.IsPlayerReadyToEndTurn(bot),"team aura reopens an automatic end with playable cards");
        }
        finally { manager.PlayerUnendedTurn-=OnResume; }
    }
    private static async Task ManualRooms(RunManager run,RunState state)
    {
        var me=LocalContext.GetMe(state)!;
        var bot=state.GetPlayer(LocalPlayers.Id(1))!;
        SaveManager.Instance.MarkFtueAsComplete("rest_site_ftue");
        SaveManager.Instance.MarkFtueAsComplete("obtain_relic_ftue");
        await run.EnterMapCoordDebug(state.Map.StartingMapPoint.coord,RoomType.Treasure,showTransition:false);
        await Task.Delay(600);
        var chest=NRun.Instance!.TreasureRoom!;
        chest.GetNode<MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl>("Chest").ForceClick();
        await Task.Delay(1700);
        var choices=UiHelper.FindAll<NTreasureRoomRelicHolder>(chest).Where(c=>c.IsVisibleInTree()&&c.IsEnabled).ToList();
        Check(Manual.Switch(1),"take chest");
        await Task.Delay(400);
        chest.GetNode<MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl>("Chest").ForceClick();
        await Task.Delay(600);
        choices.First(c=>c.Index==0).ForceClick();
        var sync=run.TreasureRoomRelicSynchronizer;
        await Until(()=>sync.GetPlayerVote(bot).index==0,"controlled chest vote");
        Check(!sync.GetPlayerVote(me).voteReceived,"original chest vote intact");
        Check(Manual.Switch(0),"return to human chest");
        Crew.Pause(1,true);
        await Task.Delay(250);
        choices.Last().ForceClick();
        await Until(()=>chest.ProceedButton.IsEnabled,"both chest choices complete");
        await Task.Delay(750);
        await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
        await Task.Delay(800);
        Check(Manual.Switch(1),"take rest");
        await Task.Delay(1200);
        var rest=UiHelper.FindAll<NRestSiteButton>(NRestSiteRoom.Instance!).First(b=>Active(b)&&b.Option.OptionId=="HEAL");
        rest.ForceClick();
        await Until(()=>run.RestSiteSynchronizer.GetOptionsForPlayer(bot).Count==0,"campfire used");
        Check(run.RestSiteSynchronizer.GetOptionsForPlayer(me).Count>0,"original campfire intact");
        await Task.Delay(500);
        Check(Manual.Switch(0),"release rest");
        // Simulate a mod with a stateful predicate and a non-deck sort order.
        // The first four starters have the same ID but distinct identities.
        var identical=bot.Deck.Cards.GroupBy(c=>c.Id).First(g=>g.Count()>=4).Take(4).ToArray();
        var inspected=new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        bool replayed=false;
        var prefs=new MegaCrit.Sts2.Core.CardSelection.CardSelectorPrefs(
            new MegaCrit.Sts2.Core.Localization.LocString("gameplay_ui","CHOOSE_CARD_UPGRADE_HEADER"),1);
        Crew.Pause(1,false);
        var actual=await CardSelectCmd.FromDeckGeneric(bot,prefs,c=>{
            if (!inspected.Add(c)) replayed=true;
            return identical.Contains(c);
        },c=>-Array.IndexOf(identical,c));
        Crew.Pause(1,true);
        Check(!replayed && inspected.Count==bot.Deck.Cards.Count && actual.Single()==identical[^1],
            "one native filter pass, exact sorted duplicate selected");
        await Task.Delay(400);
        bot.Gold=1000;
        int gold=me.Gold;
        await run.EnterRoomDebug(RoomType.Shop,showTransition:false);
        await Task.Delay(1000);
        Check(Manual.Switch(1),"take shop");
        await Task.Delay(600);
        var shop=NMerchantRoom.Instance!;
        shop.OpenInventory();
        await Task.Delay(800);
        var stock=run.MerchantSynchronizer.GetInventoryFor(bot);
        Check(shop.Inventory.Inventory==stock,"native inventory");
        var item=UiHelper.FindAll<NMerchantCard>(shop.Inventory).First(b=>b.Entry.IsStocked&&b.Entry.EnoughGold);
        var viewport=item.GetViewport();
        var cursor=item.Hitbox.GetGlobalTransformWithCanvas()*(item.Hitbox.Size/2);
        viewport.PushInput(new InputEventMouseMotion { Position=cursor,GlobalPosition=cursor },true);
        await Task.Delay(180);
        foreach (bool down in new[]{true,false})
            viewport.PushInput(new InputEventMouseButton {Position=cursor,GlobalPosition=cursor,
                ButtonIndex=MouseButton.Left,Pressed=down},true);
        await Until(()=>bot.Gold<1000,"controlled purchase");
        Check(me.Gold==gold,"human money untouched");
        await Task.Delay(450);
        Check(Manual.Switch(0),"return shop");
        Crew.Pause(1,true);
        await Task.Delay(480);
        int botCards=bot.Deck.Cards.Count, myCards=me.Deck.Cards.Count, priorGold=bot.Gold;
        var removal=stock.CardRemovalEntry!;
        LocalPlayers.SendAs(bot.NetId, new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.MerchantEntryPurchasedMessage
            { Location=run.RunLocationTargetedBuffer.CurrentLocation, id=removal.Id!.Value });
        await Until(()=>ChoiceBots.Busy(bot),"shop removal pending before takeover");
        invalidRemoval=true;
        Crew.Pause(1,false);
        await Until(()=>Crew.Retrying(1) && ChoiceBots.Busy(bot) && !removal.Used,
            "invalid agent reply left original removal unanswered");
        invalidRemoval=false;
        breakShopObserver=true;
        Check(Manual.Switch(1) && !breakShopObserver && NMerchantRoom.Instance!.Inventory.IsOpen,
            "shop takeover survives legacy inventory observer");
        await Until(()=>NOverlayStack.Instance?.Peek() is NDeckCardSelectScreen,"native removal screen");
        await new MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens.DeckCardSelectScreenHandler()
            .HandleAsync(new MegaCrit.Sts2.Core.Random.Rng(42),CancellationToken.None);
        await Until(()=>removal.Used && !ChoiceBots.Busy(bot),"native removal synchronized");
        Check(bot.Deck.Cards.Count==botCards-1 && bot.Gold<priorGold && me.Deck.Cards.Count==myCards && me.Gold==gold,
            "only controlled player paid and removed one card");
        Check(Manual.Switch(0),"return after shop removal");
        Crew.Pause(1,true);
        await Task.Delay(480);
        await run.EnterRoomDebug(RoomType.Event,model:ModelDb.Event<JungleMazeAdventure>(),showTransition:false);
        await Task.Delay(1050);
        Check(Manual.Switch(1),"take shared event");
        await Task.Delay(700);
        var button=UiHelper.FindAll<NEventOptionButton>(NEventRoom.Instance!).First(b=>Active(b)&&!b.Option.IsLocked);
        Check(button.Event.Owner==bot,"controlled event UI");
        button.ForceClick();
        await Until(()=>run.EventSynchronizer.GetPlayerVote(bot)!=null,"vote in shared event");
        Check(run.EventSynchronizer.GetPlayerVote(me)==null,"human event option untouched");
        Check(Manual.Switch(0),"release shared event");
        Crew.Pause(1,true);
        await Task.Delay(600);
        run.EventSynchronizer.ChooseLocalOption(1);
        await Task.Delay(1500);
        await run.EnterRoomDebug(RoomType.RestSite,showTransition:false);
        await Task.Delay(650);
        int deck=bot.Deck.Cards.Count;
        var humanOffer=RewardsCmd.OfferCustom(me,[new GoldReward(13,me)]);
        var botOffer=RewardsCmd.OfferCustom(bot,[new CardReward(CardCreationOptions.ForRoom(bot,RoomType.Monster),3,bot)]);
        await Until(()=>NOverlayStack.Instance?.Peek() is NRewardsScreen,"human original reward screen");
        var old=NOverlayStack.Instance!.Peek();
        Check(Manual.Switch(1),"take pending reward");
        await Task.Delay(700);
        var view=NOverlayStack.Instance!.Peek();
        Check(view is NRewardsScreen && view!=old,"native reward screen switched");
        var reward=UiHelper.FindAll<NRewardButton>((Node)view!).First(b=>Active(b)&&b.Reward?.Player==bot);
        reward.ForceClick();
        await Until(()=>NOverlayStack.Instance!.Peek() is NCardRewardSelectionScreen,"nested native card pick");
        Check(Manual.Switch(0),"give back during nested choice");
        Crew.Pause(1,true);
        await Task.Delay(220);
        Check(ChoiceBots.Busy(bot) && !botOffer.IsCompleted && NOverlayStack.Instance!.Peek()==old,"handoff did not consume either choice");
        Check(Manual.Switch(1),"take existing nested choice");
        await Until(()=>NOverlayStack.Instance!.Peek() is NCardRewardSelectionScreen,"resumed same native selector");
        await Task.Delay(650);
        await new MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens.CardRewardScreenHandler()
            .HandleAsync(new MegaCrit.Sts2.Core.Random.Rng(42),CancellationToken.None);
        await Until(()=>botOffer.IsCompleted,"controlled nested pick completed");
        Check(bot.Deck.Cards.Count==deck+1,"one card awarded");
        Check(Manual.Switch(0),"return to pending human reward");
        await Task.Delay(250);
        Check(NOverlayStack.Instance.Peek()==old && !humanOffer.IsCompleted,"human reward identity and task preserved");
        var ownGold=me.Gold;
        UiHelper.FindAll<NRewardButton>((Node)old!).First(b=>Active(b)&&b.Reward?.Player==me).ForceClick();
        await Until(()=>humanOffer.IsCompleted && me.Gold==ownGold+13,"return to original playable human reward");
        Check(!Crew.Paused(1),"agent still responding after return");
    }
}
