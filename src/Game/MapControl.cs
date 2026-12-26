using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.TreasureRooms;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

[HarmonyPatch]
internal static class MapControl
{
    private static RunManager Game => RunManager.Instance;

    public static void Switch(Player from, Player to)
    {
        if (NMapScreen.Instance is { } map)
        {
            if (map.GetNodeOrNull<NMapMarker>("TheMap/MapMarker") is { } marker)
                marker.Texture = to.Character.MapMarker;
            if (!map.IsTraveling && to.RunState.CurrentRoom is CombatRoom { Encounter.ShouldGiveRewards: true } room &&
                !CombatManager.Instance.IsInProgress)
            {
                var travel = Travel.GetOrCreateValue(room);
                travel[from.NetId] = (map.IsTravelEnabled, map.IsOpen);
                var previous = travel.GetValueOrDefault(to.NetId);
                bool enabled = previous.Enabled || Game.MapSelectionSynchronizer.GetVote(to) != null;
                if (!enabled && map.IsOpen) map.Close(false);
                if (map.IsTravelEnabled != enabled) map.SetTravelEnabled(enabled);
                if (enabled && previous.Open && !map.IsOpen) map.Open(isOpenedFromTopBar: true);
            }
        }
        if (!Game.IsChangingRooms && NRun.Instance?.TreasureRoom is { } treasure)
            SwitchChest(treasure, from, to);
    }

    private static readonly ConditionalWeakTable<CombatRoom, Dictionary<ulong, (bool Enabled, bool Open)>> Travel = new();

    // The native map and relic predictors each have a single slot reserved for
    // the real local player. Agent votes use the normal remote confirmation path.
    private static void Send(GameAction action) => LocalPlayers.SendAs(action.OwnerId,
        new RequestEnqueueActionMessage { location = Game.RunLocationTargetedBuffer.CurrentLocation,
            action = action.ToNetAction() });

    [HarmonyPrefix, HarmonyPatch(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor))]
    private static bool Vote(MapSelectionSynchronizer __instance, MapCoord coord, IRunState ____runState,
        bool ____isMoving, bool ____votingClosed)
    {
        if (Manual.Slot == 0) return true;
        if (!____isMoving && !____votingClosed && ____runState.GetPlayer(Manual.Viewer) is { } player &&
            !ChoiceBots.Busy(player) && !RoomBots.Resolving(player) && !SeatActions.Busy(player.NetId))
            Send(new VoteForMapCoordAction(player, ____runState.MapLocation,
                new MapVote { coord = coord, mapGenerationCount = __instance.MapGenerationCount }));
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(FlavorSynchronizer), nameof(FlavorSynchronizer.SendMapPing))]
    private static bool Ping(MapCoord coord, ref ulong ____nextAllowedPingTime)
    {
        if (Manual.Slot == 0) return true;
        ulong now = Time.GetTicksMsec();
        if (now >= ____nextAllowedPingTime)
        {
            ____nextAllowedPingTime = now + 200;
            LocalPlayers.SendAs(Manual.Viewer, new MapPingMessage { coord = coord });
        }
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.SetLocalPlayerReady))]
    private static bool NextAct(RunState ____runState, List<bool> ____readyPlayers)
    {
        if (Manual.Slot == 0) return true;
        if (____runState.GetPlayer(Manual.Viewer) is { } player && !____readyPlayers[____runState.GetPlayerSlotIndex(player)])
            Send(new VoteToMoveToNextActAction(player, ____runState.CurrentActIndex));
        return false;
    }

    // A new rewards screen can be created for a seat that already voted before handoff.
    [HarmonyPostfix, HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.AfterOverlayShown))]
    private static void ShowWaiting(bool ____isTerminal, RewardsSet ____rewardsSet, NProceedButton ____proceedButton,
        Control ____waitingForOtherPlayersOverlay, ref bool ____disableProceedForever)
    {
        if (!____isTerminal || !Manual.Controls(____rewardsSet.Player.NetId)) return;
        var sync = Game.ActChangeSynchronizer;
        var ready = AccessTools.FieldRefAccess<ActChangeSynchronizer, List<bool>>(sync, "_readyPlayers");
        var player = ____rewardsSet.Player;
        if (!ready[player.RunState.GetPlayerSlotIndex(player)]) return;
        ____disableProceedForever = true;
        ____proceedButton.Disable();
        ____waitingForOtherPlayersOverlay.Visible = sync.IsWaitingForOtherPlayers();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally))]
    private static bool Pick(TreasureRoomRelicSynchronizer __instance, int? index, IRunState ____runState,
        int ____currentRound)
    {
        if (Manual.Slot == 0) return true;
        if (__instance.CurrentRelics is { } relics && (index == null || (uint)index < relics.Count) &&
            ____runState.GetPlayer(Manual.Viewer) is { } player && RoomBots.ChestOpened(player))
            Send(new PickRelicAction(player, index, ____currentRound));
        return false;
    }

    // The room owns a single relic collection and a single award animation.
    // Opening the chest for another seat must not recreate either one.
    private sealed class Chest
    {
        public bool HumanOpened;
        public bool Revealed;
        public bool Opened(Player player) => LocalPlayers.IsSeat(player.NetId) ? RoomBots.ChestOpened(player) : HumanOpened;
    }

    private static readonly ConditionalWeakTable<NTreasureRoom, Chest> Chests = new();

    [HarmonyPrefix, HarmonyPatch(typeof(TreasureRoom), nameof(TreasureRoom.DoNormalRewards))]
    private static bool Open(ref Task<int> __result)
    {
        if (LocalPlayers.Count == 0 || NRun.Instance?.TreasureRoom is not { } room) return true;
        var chest = Chests.GetOrCreateValue(room);
        if (Manual.Slot == 0)
        {
            chest.HumanOpened = true;
            return true;
        }
        __result = Game.DebugOnlyGetState()?.GetPlayer(Manual.Viewer) is { } player
            ? OpenAgentChest(room, player) : Task.FromResult(0);
        return false;
    }

    private static async Task<int> OpenAgentChest(NTreasureRoom room, Player player)
    {
        int gold = player.Gold;
        RoomBots.OpenChest(player);
        // On a client the native gold task starts only after the host echoes the open.
        while (SeatActions.Busy(player.NetId) || RoomBots.Resolving(player))
        {
            if (NRun.Instance?.TreasureRoom != room) return 0;
            await room.ToSignal(room.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        return Math.Max(0, player.Gold - gold);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NTreasureRoom), "OnChestButtonReleased")]
    private static bool Reopen(NTreasureRoom __instance, TreasureRoom ____room, IRunState ____runState)
    {
        if (!Chests.TryGetValue(__instance, out var chest)) return true;
        if (!chest.Revealed) return false;
        if (____runState.GetPlayer(Manual.Viewer) is { } player && !chest.Opened(player))
        {
            __instance.GetNode<NTreasureButton>("%Chest").Disable();
            TaskHelper.RunSafely(FinishOpening(__instance, chest, ____room, player));
        }
        return false;
    }

    private static async Task FinishOpening(NTreasureRoom room, Chest chest, TreasureRoom model, Player player)
    {
        await model.DoNormalRewards();
        if (NRun.Instance?.TreasureRoom == room && Manual.Viewer == player.NetId)
            ShowChest(room, chest, player);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.AnimIn))]
    private static void Revealed()
    {
        if (NRun.Instance?.TreasureRoom is not { } room || !Chests.TryGetValue(room, out var chest)) return;
        chest.Revealed = true;
        // The viewer can change while the original OpenChest awaits extra rewards.
        Callable.From(() =>
        {
            if (NRun.Instance?.TreasureRoom == room && Game.DebugOnlyGetState()?.GetPlayer(Manual.Viewer) is { } player &&
                !chest.Opened(player)) ShowChest(room, chest, player);
        }).CallDeferred();
    }

    // An empty chest can finish automatically while a different seat is active.
    [HarmonyPostfix, HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.AnimOut))]
    private static void Finished()
    {
        if (NRun.Instance?.TreasureRoom is { } room && Chests.TryGetValue(room, out var chest) &&
            Game.DebugOnlyGetState()?.GetPlayer(Manual.Viewer) is { } player && !chest.Opened(player))
            ShowChest(room, chest, player);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NTreasureRoom), "OnActiveScreenChanged")]
    private static void PreventEarlyExit(NTreasureRoom __instance, NTreasureButton ____chestButton)
    {
        if (____chestButton is { IsEnabled: true } && Chests.TryGetValue(__instance, out _))
            __instance.ProceedButton.Disable();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NTreasureRoom), nameof(NTreasureRoom.DefaultFocusedControl), MethodType.Getter)]
    private static void ChestFocus(NTreasureRoom __instance, NTreasureButton ____chestButton, ref Control? __result)
    {
        if (____chestButton is { IsEnabled: true } && Chests.TryGetValue(__instance, out _))
            __result = ____chestButton;
    }

    private static void SwitchChest(NTreasureRoom room, Player from, Player to)
    {
        var collection = room.GetNode<NTreasureRoomRelicCollection>("%RelicCollection");
        var hands = collection.GetNode<NHandImageCollection>("%HandsContainer");
        foreach (var player in new[] { from, to })
        {
            if (hands.GetHand(player.NetId) is not { } hand || AccessTools.FieldRefAccess<NHandImage, bool>(hand, "_isInFight")) continue;
            hand.SetIsInFight(false);
            hand.SetIsDown(false);
            if (player == to) hand.SetPointingPosition(hands.GetGlobalMousePosition());
        }
        if (!Chests.TryGetValue(room, out var chest))
        {
            // This agent may already have opened the chest automatically.
            if (Manual.Controls(to.NetId) && RoomBots.ChestOpened(to))
                AccessTools.Method(typeof(NTreasureRoom), "OnChestButtonReleased").Invoke(room, [room.GetNode<NTreasureButton>("%Chest")]);
            return;
        }
        if (chest.Revealed) ShowChest(room, chest, to);
    }

    private static void ShowChest(NTreasureRoom room, Chest chest, Player player)
    {
        var button = room.GetNode<NTreasureButton>("%Chest");
        var collection = room.GetNode<NTreasureRoomRelicCollection>("%RelicCollection");
        bool opened = chest.Opened(player);
        bool finished = collection.RelicPickingFinished().IsCompleted;
        if (!opened)
        {
            button.AnimIn();
            button.Setup(player.RunState.Act);
            button.Enable();
            button.MouseFilter = Control.MouseFilterEnum.Stop;
        }
        else if (button.MouseFilter != Control.MouseFilterEnum.Ignore)
        {
            button.Disable();
            button.MouseFilter = Control.MouseFilterEnum.Ignore;
            if (!finished) button.AnimOut();
        }
        if (finished)
        {
            if (opened) room.ProceedButton.Enable();
            else room.ProceedButton.Disable();
            if (!opened && NMapScreen.Instance is { IsOpen: true, IsTraveling: false } map) map.Close(false);
            NMapScreen.Instance?.SetTravelEnabled(opened);
            return;
        }
        collection.Visible = opened;
        room.GetNode<Control>("%Banner").Visible = opened;
        NRun.Instance?.ScreenStateTracker.SetIsInSharedRelicPickingScreen(opened);
        var hands = collection.GetNode<NHandImageCollection>("%HandsContainer");
        AccessTools.Method(typeof(NHandImageCollection), "UpdateHandVisibility").Invoke(hands, null);
        if (opened) collection.DefaultFocusedControl?.TryGrabFocus();
        else button.TryGrabFocus();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.DefaultFocusedControl), MethodType.Getter)]
    private static bool Focus(NTreasureRoomRelicCollection __instance, IRunState ____runState, ref Control? __result)
    {
        if (LocalPlayers.Count == 0) return true;
        var holders = __instance.HoldersInUse;
        if (holders.Count == 0 || ____runState.GetPlayer(Manual.Viewer) is not { } player) return false;
        var sync = Game.TreasureRoomRelicSynchronizer;
        var vote = sync.CurrentRelics == null ? null : sync.GetPlayerVote(player);
        int slot = vote is { voteReceived: true, index: int selected } ? selected : ____runState.GetPlayerSlotIndex(player);
        __result = holders[Math.Min(slot, holders.Count - 1)];
        return false;
    }

    // Input is still streamed by the human peer. Only the local presentation
    // of that pointer moves to the agent's hand while the seat is controlled.
    private static NHandImage? Pointer(NHandImageCollection hands, ulong id) =>
        hands.GetHand(id == LocalContext.NetId ? Manual.Viewer : id);

    private static NetScreenType Screen(PeerInputSynchronizer input, ulong id)
    {
        if (Manual.Slot != 0 && LocalContext.NetId is ulong human)
        {
            if (id == human) return NetScreenType.None;
            if (Manual.Controls(id)) id = human;
        }
        return input.GetScreenType(id);
    }

    [HarmonyTranspiler, HarmonyPatch(typeof(NHandImageCollection), "OnInputStateChanged")]
    private static IEnumerable<CodeInstruction> Move(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(AccessTools.Method(typeof(NHandImageCollection), nameof(NHandImageCollection.GetHand)),
            AccessTools.Method(typeof(MapControl), nameof(Pointer)));

    [HarmonyTranspiler, HarmonyPatch(typeof(NHandImageCollection), "UpdateHandVisibility")]
    private static IEnumerable<CodeInstruction> Visibility(IEnumerable<CodeInstruction> instructions) =>
        Manual.Redirect(instructions).MethodReplacer(AccessTools.Method(typeof(PeerInputSynchronizer), nameof(PeerInputSynchronizer.GetScreenType)),
            AccessTools.Method(typeof(MapControl), nameof(Screen)));
}

[HarmonyPatch]
internal static class MapViewer
{
    [HarmonyTargetMethods]
    private static IEnumerable<MethodBase> Targets()
    {
        yield return AccessTools.Method(typeof(NMapScreen), nameof(NMapScreen.OnMapPointSelectedLocally));
        yield return AccessTools.Method(typeof(NMapPoint), "OnFocus");
        yield return AccessTools.Method(typeof(RunManager), "TryAdvanceToNextBlitzNode");
        yield return AccessTools.Method(typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.IsWaitingForOtherPlayers));
        // The game creates all players' extra rewards, then waits for one visible offer.
        yield return AccessTools.AsyncMoveNext(AccessTools.Method(typeof(TreasureRoom), nameof(TreasureRoom.DoExtraRewardsIfNeeded)));
        yield return AccessTools.Method(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.AnimIn));
        yield return AccessTools.Method(typeof(NHandImageCollection), nameof(NHandImageCollection._Input));
        yield return AccessTools.Method(typeof(NHandImageCollection), "ProcessGuiFocus");
        yield return AccessTools.Method(typeof(NHandImage), nameof(NHandImage._Ready));
        yield return AccessTools.Method(typeof(NHandImage), nameof(NHandImage._Process));
        yield return AccessTools.Method(typeof(NHandImage), nameof(NHandImage.SetIsInFight));
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions) =>
        Manual.Redirect(instructions);
}
