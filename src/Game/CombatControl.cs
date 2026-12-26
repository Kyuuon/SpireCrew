using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace SpireCrew;

// Only redirect the combat UI's view of the player. The game's network identity,
// turn barrier, saves and choice ownership stay on the real local player.
[HarmonyPatch]
internal static class CombatControl
{
    private static Vector2 normalEnergyPosition;
    private static NCombatUi? waitingForHand;
    private static Player? requested;

    [HarmonyPatch]
    private static class Viewer
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NCombatUi), nameof(NCombatUi.Activate));
            yield return AccessTools.Method(typeof(NTargetManager), "AllowedToTargetCreature");
            yield return AccessTools.Method(typeof(PlayCardAction), "CancelAction");
            foreach (var name in new[] { "AreCardActionsAllowed", "UpdateHandDisabledState" })
                yield return AccessTools.Method(typeof(NPlayerHand), name);
            foreach (var name in new[] { "Initialize", "AfterPlayerEndedTurn", "AfterPlayerUnendedTurn",
                "OnTurnStarted", "StartOrStopPulseVfx", "CallReleaseLogic", "SecretEndTurnLogicViaFtue",
                "ShouldShowPlayableCardsFtue", "OnFocus" })
                yield return AccessTools.Method(typeof(NEndTurnButton), name);
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(NCardPlayQueue)))
                if (method.Name is "OnActionEnqueued" or "UpdateCardBeforeExecution" or "AnimOut" ||
                    method.Name == "RemoveCardFromQueueForCancellation" && method.IsPrivate)
                    yield return method;
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(CardPileCmd)))
            {
                if (method.Name == "GetTweenForCardsChangingPiles") yield return method;
                if (method.Name is "AddDuringManualCardPlay" or "GiveToAnotherPlayer")
                    yield return AccessTools.Method(method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType, "MoveNext");
            }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var disabled = AccessTools.PropertyGetter(typeof(CombatManager), nameof(CombatManager.PlayerActionsDisabled));
            foreach (var instruction in Manual.Redirect(instructions))
            {
                if (instruction.Calls(disabled))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(Viewer), nameof(Disabled));
                }
                yield return instruction;
            }
        }

        // The original flag only tracks the local human ending their turn.
        private static bool Disabled(CombatManager manager)
        {
            if (Manual.Slot == 0) return manager.PlayerActionsDisabled;
            var player = manager.DebugOnlyGetState()?.Players.FirstOrDefault(p => p.NetId == Manual.Viewer);
            return player == null || player.Creature.IsDead || player.PlayerCombatState?.Phase != PlayerTurnPhase.Play ||
                !manager.IsPartOfPlayerTurn(player) || manager.IsPlayerReadyToEndTurn(player);
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NCombatUi), nameof(NCombatUi.Activate))]
    private static void Activating(NCombatUi __instance) =>
        normalEnergyPosition = __instance.EnergyCounterContainer.Position;

    public static void Switch(Player from, Player to)
    {
        CombatBots.HandOff(from);
        CombatBots.HandOff(to);
        if (NCombatRoom.Instance?.Ui is not { } ui || !ui.IsNodeReady() ||
            !CombatManager.Instance.IsInProgress || to.PlayerCombatState == null) return;

        // Preserve a live hand selection, including its selected cards and
        // completion source. A second switch just updates the desired seat.
        if (ui.Hand.IsInCardSelection || waitingForHand != null)
        {
            requested = to;
            if (waitingForHand != null) return;
            waitingForHand = ui;
            ui.GetTree().ProcessFrame += FinishSelection;
            return;
        }
        Bind(ui, to);
    }

    private static void FinishSelection()
    {
        var ui = waitingForHand;
        bool active = GodotObject.IsInstanceValid(ui) && ui == NCombatRoom.Instance?.Ui && CombatManager.Instance.IsInProgress;
        if (active && ui!.Hand.IsInCardSelection) return;
        ((SceneTree)Engine.GetMainLoop()).ProcessFrame -= FinishSelection;
        waitingForHand = null;
        if (active && requested is { PlayerCombatState: not null } player && player.NetId == Manual.Viewer)
            Bind(ui!, player);
        requested = null;
    }

    // A draw tween may finish after Switch recreated this hand. Keep the live
    // holder in that case, and discard any delayed draw for the previous seat.
    [HarmonyPrefix, HarmonyPatch(typeof(NPlayerHand), nameof(NPlayerHand.Add))]
    private static bool FinishDraw(NPlayerHand __instance, NCard card, ref NHandCardHolder? __result)
    {
        if ((!LocalPlayers.HasLocal && Manual.Slot == 0) || waitingForHand != null || __instance.IsInCardSelection ||
            card.GetParent() is not NCombatUi || card.Model is not { } model) return true;
        if (model.Owner.NetId == Manual.Viewer)
        {
            if (__instance.GetCardHolder(model) is not NHandCardHolder existing) return true;
            __result = existing;
        }
        card.QueueFreeSafely();
        return false;
    }

    private static void Bind(NCombatUi ui, Player player)
    {
        if (CombatManager.Instance.DebugOnlyGetState() is not { } combat ||
            player.PlayerCombatState is not { } state || !combat.Players.Contains(player)) return;
        var energy = (NEnergyCounter?)AccessTools.Field(typeof(NCombatUi), "_energyCounter").GetValue(ui);
        if (energy == null || !energy.IsInsideTree()) return;
        var hand = ui.Hand;
        NTargetManager.Instance?.CancelTargeting();
        hand.CancelAllCardPlay();
        foreach (var holder in hand.CardHolderContainer.GetChildren().OfType<NHandCardHolder>().ToArray())
        {
            var card = holder.CardNode;
            hand.RemoveCardHolder(holder);
            if (card != null && card.GetParent() == null) card.QueueFreeSafely();
        }
        foreach (var card in state.Hand.Cards)
        {
            // A queued card still belongs to the backend hand until execution.
            if (ui.PlayQueue.GetCardNode(card) != null) continue;
            var node = CreateCard(card, null, PileType.Hand, true);
            hand.Add(node);
        }
        hand.ForceRefreshCardIndices();
        AccessTools.Method(typeof(NPlayerHand), "OnCombatStateChanged").Invoke(hand, [combat]);

        BindPile(ui.DrawPile, player);
        BindPile(ui.DiscardPile, player);
        BindPile(ui.ExhaustPile, player);
        BindCounters(ui, energy, player);

        // Reuse the existing vote icons. Initialize() would append another set.
        var end = ui.EndTurnButton;
        AccessTools.Field(typeof(NEndTurnButton), "_playerHand").SetValue(end, state.Hand);
        AccessTools.Method(typeof(NEndTurnButton), "OnTurnStarted").Invoke(end, [combat]);
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(player))
            AccessTools.Method(typeof(NEndTurnButton), "AfterPlayerEndedTurn").Invoke(end, [player, true]);
        end.RefreshEnabled();
    }

    private static readonly Func<CardModel, PileType?, PileType, bool, NCard> CreateCard =
        AccessTools.Method(typeof(CardPileCmd), "CreateCardNodeAndUpdateVisuals")
            .CreateDelegate<Func<CardModel, PileType?, PileType, bool, NCard>>();

    private static void BindPile(NCombatCardPile view, Player player)
    {
        if (AccessTools.Field(typeof(NCombatCardPile), "_pile").GetValue(view) is CardPile pile)
        {
            pile.CardAddFinished -= AccessTools.Method(view.GetType(), "AddCard").CreateDelegate<Action>(view);
            pile.CardRemoveFinished -= AccessTools.Method(typeof(NCombatCardPile), "RemoveCard").CreateDelegate<Action>(view);
        }
        view.Initialize(player);
    }

    private static void BindCounters(NCombatUi ui, NEnergyCounter old, Player player)
    {
        var stars = (NStarCounter)AccessTools.Field(typeof(NCombatUi), "_starCounter").GetValue(ui)!;
        var arrows = (NFoolCombatUi)AccessTools.Field(typeof(NCombatUi), "_foolCombatUi").GetValue(ui)!;
        var energy = NEnergyCounter.Create(player)!;
        var container = ui.EnergyCounterContainer;

        // Removing these children runs the game's own signal disconnection
        // against the old PlayerCombatState before Initialize connects the new one.
        old.RemoveChild(stars);
        container.RemoveChild(old);
        old.QueueFreeSafely();
        container.SetPosition(player.Character.ShouldAlwaysShowStarCounter ? new Vector2(100, 806) : normalEnergyPosition, true);
        AccessTools.Field(typeof(NCombatUi), "_energyCounter").SetValue(ui, energy);
        container.AddChild(energy);
        stars.Visible = false;
        stars.Initialize(player);
        energy.AddChild(stars);
        energy.AnimIn();

        var parent = arrows.GetParent();
        var index = arrows.GetIndex();
        parent.RemoveChild(arrows);
        arrows.Visible = false;
        arrows.Initialize(player);
        parent.AddChild(arrows);
        parent.MoveChild(arrows, index);
    }
}
