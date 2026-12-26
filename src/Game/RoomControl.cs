using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

[HarmonyPatch]
internal static class RoomControl
{
    private static RunManager Game => RunManager.Instance;
    private static RunLocation Location => Game.RunLocationTargetedBuffer.CurrentLocation;
    private static Player? Controlled => Manual.Slot == 0 ? null : Game.DebugOnlyGetState()?.GetPlayer(Manual.Viewer);
    private static bool Ready(Player p) => Manual.Controls(p.NetId) && !Game.IsChangingRooms &&
        !SeatActions.Busy(p.NetId) && !receipts.ContainsKey(p.NetId) && !ChoiceBots.Busy(p);

    // Native controls await a Task<bool>. Supply the actual synchronizer's task,
    // which on a client only exists once the host echoes the click.
    private sealed record Receipt(Type Kind, TaskCompletionSource<Task<bool>> Result);
    private static readonly Dictionary<ulong, Receipt> receipts = new();
    private static readonly AccessTools.FieldRef<EventModel, Control?> EventNode =
        AccessTools.FieldRefAccess<EventModel, Control?>("<Node>k__BackingField");
    private static readonly Func<RestSiteOption, Player> RestOwner =
        AccessTools.PropertyGetter(typeof(RestSiteOption), "Owner").CreateDelegate<Func<RestSiteOption, Player>>();
    private static int view;
    private static NRestSiteRoom? waitingForRest;

    public static void Reset()
    {
        view++;
        waitingForRest = null;
        foreach (var request in receipts.Values) request.Result.TrySetCanceled();
        receipts.Clear();
    }

    public static void Timeout(ulong id, Type type)
    {
        if (receipts.Remove(id, out var request)) request.Result.TrySetResult(Task.FromResult(false));
        // Non-shared event buttons are removed as soon as the user clicks,
        // before the host has had a chance to acknowledge that choice.
        if (type == typeof(OptionIndexChosenMessage) && Manual.Controls(id) &&
            NEventRoom.Instance is { Layout: {} } room && Controlled is {} p)
            Traverse.Create(room).Method("RefreshEventState", Game.EventSynchronizer.GetEventForPlayer(p)).GetValue();
    }

    public static void Received(Player player, Type kind, Task<bool> result)
    {
        if (receipts.TryGetValue(player.NetId, out var request) && request.Kind == kind)
        {
            receipts.Remove(player.NetId);
            request.Result.TrySetResult(result);
        }
    }

    private static async Task<bool> Send(Player player, INetMessage message)
    {
        int originalView = view;
        var request = new Receipt(message.GetType(), new(TaskCreationOptions.RunContinuationsAsynchronously));
        receipts.Add(player.NetId, request);
        try
        {
            LocalPlayers.SendAs(player.NetId, message);
            // A canceled native dispatch (e.g. an inventory observer veto) can
            // leave the UI without a receipt even on the host. Only time out
            // receipt creation, never an actual selection or purchase task.
            var result = await request.Result.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool ok = await result;
            if (view != originalView || !Manual.Controls(player.NetId)) throw new TaskCanceledException();
            return ok;
        }
        catch (TimeoutException) when (!request.Result.Task.IsCompleted)
        {
            return false;
        }
        finally
        {
            if (receipts.GetValueOrDefault(player.NetId) == request) receipts.Remove(player.NetId);
        }
    }

    public static void Switch(Player from, Player to)
    {
        view++;
        waitingForRest = null;
        RoomBots.Handoff(from);
        RoomBots.Handoff(to);
        if (NRun.Instance is not {} run || Game.IsChangingRooms) return;
        // The human's original overlays are parked by Manual. Only close views
        // that we opened for the outgoing seat, never complete their choices.
        if (LocalPlayers.IsSeat(from.NetId) && NOverlayStack.Instance is {} stack)
            while (stack.Peek() is NRewardsScreen or NCrystalSphereScreen)
                stack.Remove(stack.Peek()!);

        if (run.MerchantRoom is {} shop && to.RunState.CurrentRoom is MerchantRoom)
        {
            // Initialize binds every slot to callbacks on its entry. Recreate
            // only the controls, leaving the existing inventory and RNG intact.
            bool open = shop.Inventory.IsOpen;
            var players = to.RunState.Players;
            NMerchantRoom? fresh = shop is NBlitzMerchantRoom blitz
                ? NBlitzMerchantRoom.Create(players, Traverse.Create(blitz).Field<BackgroundAssets>("_backgroundAssets").Value)
                : NStandardMerchantRoom.Create(players);
            run.SetCurrentRoom(fresh);
            if (open) fresh?.OpenInventory();
        }
        else if (run.RestSiteRoom != null && to.RunState.CurrentRoom is RestSiteRoom rest)
        {
            NMapScreen.Instance?.SetTravelEnabled(Game.RestSiteSynchronizer.GetOptionsForPlayer(to).Count == 0);
            run.SetCurrentRoom(NRestSiteRoom.Create(rest, to.RunState));
            if (RoomBots.Resolving(to) || SeatActions.Busy(to.NetId)) waitingForRest = run.RestSiteRoom;
        }
        else if (run.EventRoom is { Layout: {} layout } room && to.RunState.CurrentRoom is EventRoom)
            BindEvent(room, layout, to);
        else if (run.EventRoom is { CustomEventNode: NFakeMerchant } custom && to.RunState.CurrentRoom is EventRoom eventRoom)
        {
            var previous = Traverse.Create(custom).Field<EventModel>("_event").Value;
            var model = Game.EventSynchronizer.GetEventForPlayer(to);
            EventNode(previous) = null;
            run.SetCurrentRoom(NEventRoom.Create(model, to.RunState, eventRoom.IsPreFinished));
        }
    }

    // The game constructs a distinct mutable event per player. Keep the scene
    // (including its animations) and transfer its subscriptions to that model.
    private static void BindEvent(NEventRoom room, NEventLayout layout, Player to)
    {
        var data = Traverse.Create(room);
        var before = data.Field<EventModel>("_event").Value;
        var after = Game.EventSynchronizer.GetEventForPlayer(to);
        if (after == before) return;
        var changed = AccessTools.Method(typeof(NEventRoom), "RefreshEventState").CreateDelegate<Action<EventModel>>(room);
        var entering = AccessTools.Method(typeof(NEventRoom), "OnEnteringEventCombat").CreateDelegate<Action>(room);
        var choosing = AccessTools.Method(typeof(NEventRoom), "BeforeOptionChosen").CreateDelegate<Func<EventOption, Task>>(room);
        var connected = data.Field<List<EventOption>>("_connectedOptions").Value;
        foreach (var option in connected) option.BeforeChosen -= choosing;
        connected.Clear();
        before.StateChanged -= changed;
        before.EnteringEventCombat -= entering;
        EventNode(before) = null;
        data.Field("_event").SetValue(after);
        Traverse.Create(layout).Field("_event").SetValue(after);
        EventNode(after) = layout;
        after.StateChanged += changed;
        after.EnteringEventCombat += entering;
        changed(after);
        NMapScreen.Instance?.SetTravelEnabled(after.IsFinished);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom._Ready))]
    private static void EventOpened(ref EventModel ____event)
    {
        if (Controlled is {} p && ____event.LayoutType != EventLayoutType.Combat)
            ____event = Game.EventSynchronizer.GetEventForPlayer(p);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom._ExitTree))]
    private static void EventClosed(EventModel ____event)
    {
        // The native combat transition clears Node only for the original
        // local player. A resumed event must be able to create its new view.
        if (____event.Owner is {} p && LocalPlayers.IsSeat(p.NetId)) EventNode(____event) = null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked))]
    private static bool CurrentEventOption(EventOption option, int index)
    {
        if (Controlled is not {} p) return true;
        if (!Ready(p) || RoomBots.Resolving(p)) return false;
        var model = Game.EventSynchronizer.GetEventForPlayer(p);
        return option.IsProceed || (uint)index < model.CurrentOptions.Count && model.CurrentOptions[index] == option;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption))]
    private static bool ChooseEvent(EventSynchronizer __instance, int index)
    {
        if (Controlled is not {} p) return true;
        var model = __instance.GetEventForPlayer(p);
        if (!Ready(p) || RoomBots.Resolving(p) || (uint)index >= model.CurrentOptions.Count ||
            model.CurrentOptions[index].IsLocked || model.CurrentOptions[index].WasChosen) return false;
        if (model.IsShared)
            LocalPlayers.SendAs(p.NetId, new VotedForSharedEventOptionMessage {
                location = Location, optionIndex = (uint)index,
                pageIndex = Traverse.Create(__instance).Field<uint>("_pageIndex").Value });
        else
            LocalPlayers.SendAs(p.NetId, new OptionIndexChosenMessage {
                location = Location, type = OptionIndexType.Event, optionIndex = (uint)index });
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom.Options), MethodType.Getter)]
    private static void RestOptions(ref IReadOnlyList<RestSiteOption> __result)
    {
        if (Controlled is {} p) __result = Game.RestSiteSynchronizer.GetOptionsForPlayer(p);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.LocalOptionHovered))]
    private static bool HoverRest() => Manual.Slot == 0;

    [HarmonyPrefix, HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom.AfterSelectingOption))]
    private static bool SameRestOwner(RestSiteOption option) => LocalPlayers.Count == 0 ||
        RestOwner(option).NetId == Manual.Viewer;

    [HarmonyPrefix, HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption))]
    private static bool Rest(RestSiteSynchronizer __instance, int index, ref Task<bool> __result)
    {
        if (Controlled is not {} p) return true;
        var options = __instance.GetOptionsForPlayer(p);
        __result = Ready(p) && !RoomBots.Resolving(p) && (uint)index < options.Count && options[index].IsEnabled
            ? Send(p, new OptionIndexChosenMessage { location = Location, type = OptionIndexType.RestSite, optionIndex = (uint)index })
            : Task.FromResult(false);
        return false;
    }

    // A legacy shop observer expects AllEntries to return IEnumerable. Its
    // postfix throws after Open succeeds, before the room can bind its close
    // callback. Keep the native open/close lifecycle intact during handoff.
    [HarmonyFinalizer, HarmonyPatch(typeof(NMerchantInventory), nameof(NMerchantInventory.Open))]
    private static Exception? FinishShopOpen(NMerchantInventory __instance, Exception? __exception)
    {
        if (__exception is not MissingMethodException missing || !__instance.IsOpen || LocalPlayers.Count == 0 ||
            !missing.Message.Contains("MerchantInventory.get_AllEntries()", StringComparison.Ordinal)) return __exception;
        GD.PushWarning("商店已打开，其他 Mod 读取商品时使用了过期接口：" + missing.Message);
        return null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NMerchantInventory), nameof(NMerchantInventory.Initialize))]
    private static void Inventory(ref MerchantInventory inventory)
    {
        if (Controlled is {} p && p.RunState.CurrentRoom is MerchantRoom)
            inventory = Game.MerchantSynchronizer.GetInventoryFor(p);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry))]
    private static bool Buy(MerchantEntry entry, ref Task<bool> __result)
    {
        if (!LocalPlayers.IsSeat(entry.Player.NetId)) return Manual.Slot == 0 || Reject(out __result);
        __result = Purchase(entry);
        return false;
    }

    private static bool Reject(out Task<bool> result)
    {
        result = Task.FromResult(false);
        return false;
    }

    private static async Task<bool> Purchase(MerchantEntry entry)
    {
        var p = entry.Player;
        if (!Ready(p) || RoomBots.Resolving(p) || RoomBots.Moving(p) || entry.Id is not uint id) return false;
        var stock = Game.MerchantSynchronizer.GetInventoryFor(p);
        if (!stock.AllEntries.Contains(entry) || !stock.TryBeginPurchase()) return false;
        try
        {
            if (Game.MapSelectionSynchronizer.GetVote(p) != null)
            {
                int originalView = view;
                LocalPlayers.SendAs(p.NetId, new RequestEnqueueActionMessage {
                    location = Location, action = new VoteForMapCoordAction(p, p.RunState.MapLocation, null).ToNetAction() });
                var tree = NGame.Instance!.GetTree();
                while (view == originalView && !Game.IsChangingRooms && Manual.Controls(p.NetId) &&
                    (SeatActions.Busy(p.NetId) || RoomBots.Moving(p)))
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                if (view != originalView || !Ready(p) || Game.MapSelectionSynchronizer.GetVote(p) != null) return false;
            }
            return await Send(p, new MerchantEntryPurchasedMessage { Location = Location, id = id });
        }
        finally { stock.EndPurchase(); }
    }

    [HarmonyPatch]
    private static class ViewerMethods
    {
        [HarmonyTargetMethods]
        private static IEnumerable<System.Reflection.MethodBase> Targets()
        {
            yield return AccessTools.Method(typeof(NMerchantRoom), "AfterRoomIsLoaded");
            yield return AccessTools.Method(typeof(NRestSiteRoom), "OnAfterPlayerSelectedRestSiteOption");
            yield return AccessTools.Method(typeof(NStandardMerchantRoom), nameof(NStandardMerchantRoom._Ready));
            yield return AccessTools.Method(typeof(NBlitzMerchantRoom), nameof(NBlitzMerchantRoom._Ready));
            yield return AccessTools.Method(typeof(NFakeMerchant), nameof(NFakeMerchant._Ready));
            yield return AccessTools.Method(typeof(NFakeMerchant), "AfterRoomIsLoaded");
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions) => Manual.Redirect(instructions);
    }

    public static void Tick(Player player, CrystalSphereMinigame? sphere)
    {
        if (Game.IsChangingRooms || NOverlayStack.Instance is not {} stack || !Ready(player)) return;
        if (waitingForRest is {} rest && !RoomBots.Resolving(player))
        {
            waitingForRest = null;
            if (NRestSiteRoom.Instance == rest)
            {
                Traverse.Create(rest).Method("UpdateRestSiteOptions").GetValue();
                Traverse.Create(rest).Method("ShowProceedButton").GetValue();
            }
        }
        var top = stack.Peek();
        if (top is not (null or NRewardsScreen or NCrystalSphereScreen)) return;
        if (sphere is { IsFinished: false })
        {
            if (top is not NCrystalSphereScreen) NCrystalSphereScreen.ShowScreen(sphere);
            return;
        }
        if (RoomBots.CurrentRewards(player) is not {} set || RoomBots.TakingReward(player)) return;
        if (top is NRewardsScreen active)
        {
            var previous = Traverse.Create(active).Field<RewardsSet>("_rewardsSet").Value;
            if (previous == set || previous.Room is not CombatRoom &&
                Game.RewardsSetSynchronizer.IsRewardsSetCompleted(previous)) return;
        }
        NRewardsScreen.ShowScreen(set, set.Room is CombatRoom, player.RunState);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.ShowScreen))]
    private static void HumanRewards(RewardsSet set, NRewardsScreen __result)
    {
        if (Manual.Slot != 0 && LocalContext.IsMe(set.Player)) Manual.ParkHumanOverlay(__result);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCrystalSphereScreen), nameof(NCrystalSphereScreen.ShowScreen))]
    private static void HumanSphere(CrystalSphereMinigame grid, NCrystalSphereScreen __result)
    {
        if (Manual.Slot != 0 && LocalContext.IsMe(grid.Owner)) Manual.ParkHumanOverlay(__result);
        if (!Manual.Controls(grid.Owner.NetId)) return;
        var mask = __result.GetNode<NCrystalSphereMask>("%ScryMask");
        foreach (var cell in grid.cells)
            if (!cell.IsHidden) mask.UpdateMat(cell);
    }

    // Removing a temporary view must not cancel the original minigame. Its
    // remaining clicks belong to this seat even after returning it to the agent.
    [HarmonyPrefix, HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.ForceMinigameEnd))]
    private static bool ClosingSphere(CrystalSphereMinigame __instance) =>
        !LocalPlayers.IsSeat(__instance.Owner.NetId) || Game.IsChangingRooms || Game.IsCleaningUp;

    [HarmonyPostfix, HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen._Ready))]
    private static void VisibleRewards(NRewardsScreen __instance, RewardsSet ____rewardsSet, List<Control> ____rewardButtons)
    {
        if (!Manual.Controls(____rewardsSet.Player.NetId)) return;
        bool done = Game.RewardsSetSynchronizer.IsRewardsSetCompleted(____rewardsSet);
        foreach (var button in ____rewardButtons.ToArray())
        {
            if (done || button is NRewardButton { Reward.SuccessfullySelected: true } ||
                button is NLinkedRewardSet { LinkedRewardSet.SuccessfullySelected: true })
                Traverse.Create(__instance).Method("RemoveButton", button).GetValue();
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
    private static bool SelectReward(Reward reward, ref Task<bool> __result)
    {
        if (!LocalPlayers.IsSeat(reward.Player.NetId)) return Manual.Slot == 0 || Reject(out __result);
        var p = reward.Player;
        var set = RoomBots.CurrentRewards(p);
        int index = set?.Rewards.IndexOf(reward) ?? -1;
        __result = Ready(p) && !RoomBots.TakingReward(p) && index >= 0 && !reward.SuccessfullySelected &&
            !Game.RewardsSetSynchronizer.IsRewardsSetCompleted(set!)
            ? Send(p, new RewardSelectedMessage { location = Location, setId = set!.Id, rewardIndex = index })
            : Task.FromResult(false);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet))]
    private static bool SkipRewards()
    {
        if (Controlled is not {} p) return true;
        if (Ready(p) && RoomBots.CurrentRewards(p) is { DisallowSkipping: false } set &&
            !Game.RewardsSetSynchronizer.IsRewardsSetCompleted(set))
            LocalPlayers.SendAs(p.NetId, new RewardSetSkippedMessage { location = Location, setId = set.Id });
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeforeLeavingRoom))]
    private static void FinishRewards()
    {
        // This runs inside ExitCurrentRoom, after the party has committed to
        // leaving. Only the controlled seat can have left terminal loot open.
        if (Controlled is {} p && !SeatActions.Busy(p.NetId) &&
            RoomBots.CurrentRewards(p) is { DisallowSkipping: false, Room: CombatRoom } set &&
            !Game.RewardsSetSynchronizer.IsRewardsSetCompleted(set))
            LocalPlayers.SendAs(p.NetId, new RewardSetSkippedMessage { location = Location, setId = set.Id });
    }
}
