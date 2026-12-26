using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace SpireCrew;

internal static partial class ChoiceBots
{
    private static NativeSelection? selection;
    private static bool openingSeatScreen;

    // A choice started by the human before switching can reach its UI after
    // switching. Park that screen without closing the original task.
    [HarmonyPatch(typeof(NOverlayStack), nameof(NOverlayStack.Push))]
    private static class HumanSelector
    {
        private static void Postfix(IOverlayScreen screen)
        {
            if (Manual.Slot == 0 || openingSeatScreen ||
                screen is not (NCardGridSelectionScreen or NChooseACardSelectionScreen or
                    NChooseABundleSelectionScreen or NChooseARelicSelection or NCardRewardSelectionScreen)) return;
            Manual.ParkHumanOverlay(screen);
        }
    }

    // Only the main-thread Tick may submit a result. Closing a native screen
    // can itself complete its task, so detach it before asking it to close.
    public static void ReleaseManual()
    {
        var previous = selection;
        selection = null;
        previous?.Close();
    }

    private static void ManualChoice(Player player, int slot, Pending pending)
    {
        if (selection != null && !ReferenceEquals(selection.Pending, pending)) ReleaseManual();
        try
        {
            if (selection == null)
            {
                if (NOverlayStack.Instance == null || NTargetManager.Instance is { IsInSelection: true }) return;
                var options = pending.Read();
                if (options.Candidates.Length == 0)
                {
                    Submit(player, pending, options, []);
                    return;
                }
                selection = new NativeSelection(pending, options);
                openingSeatScreen = true;
                try { selection.Open(player); }
                finally { openingSeatScreen = false; }
                Crew.Status(slot, "手动选择中");
                return;
            }

            var view = selection;
            if (!view.Result.IsCompleted) return;
            ReleaseManual();
            if (view.Result.IsCanceled || !Manual.Controls(player.NetId) || pending.Confirmation.IsCompleted) return;
            var chosen = view.Result.GetAwaiter().GetResult();
            var live = pending.Read();
            if (!view.Options.SameAs(live) || !live.Accepts(chosen)) return;
            Submit(player, pending, live, chosen);
        }
        catch (Exception e)
        {
            ReleaseManual();
            Crew.Status(slot, $"无法打开或提交选项 #{pending.Id} · {e.Message}");
            SpireCrewMod.Warn("手动选择", e);
        }
    }

    private sealed class NativeSelection(Pending pending, Options options)
    {
        public Pending Pending => pending;
        public Options Options => options;
        public Task<int[]> Result { get; private set; } = null!;
        private IOverlayScreen? overlay;
        private NTargetManager? targeting;
        private NPlayerHand? hand;
        private TaskCompletionSource<IEnumerable<CardModel>>? handSelection;

        private static TaskCompletionSource<IEnumerable<CardModel>>? SelectionOf(NPlayerHand hand) =>
            Traverse.Create(hand).Field<TaskCompletionSource<IEnumerable<CardModel>>>("_selectionCompletionSource").Value;

        public void Open(Player player) => Result = Select(player);

        public void Close()
        {
            if (hand != null && GodotObject.IsInstanceValid(hand) && handSelection is { Task.IsCompleted: false } &&
                ReferenceEquals(SelectionOf(hand), handSelection) && hand.IsInCardSelection)
            {
                AccessTools.Method(typeof(NPlayerHand), "CancelHandSelectionIfNecessary").Invoke(hand, null);
                NCombatRoom.Instance?.EnableControllerNavigation();
            }
            if (targeting != null && GodotObject.IsInstanceValid(targeting) && targeting.IsInSelection && !Result.IsCompleted)
                targeting.CancelTargeting();
            // Most pickers remove themselves on confirmation. The reward picker
            // normally stays up across rerolls and must be removed explicitly.
            if (overlay != null && NOverlayStack.Instance is { } stack &&
                Traverse.Create(stack).Field<List<IOverlayScreen>>("_overlays").Value.Contains(overlay))
                stack.Remove(overlay);
            if (!Result.IsCompleted)
                _ = Result.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        private T Track<T>(T? screen) where T : class, IOverlayScreen
        {
            overlay = screen ?? throw new InvalidOperationException("原版选择界面不可用");
            return screen;
        }

        private NCardGridSelectionScreen Push(NCardGridSelectionScreen screen)
        {
            NOverlayStack.Instance!.Push(Track(screen));
            return screen;
        }

        // The game's object identity is authoritative, including duplicate cards
        // with the same model ID. A stale or missing object is never a skip.
        private int Index(object selected) => Array.FindIndex(options.Candidates, item => ReferenceEquals(item, selected));

        private async Task<int[]> Select(Player player)
        {
            if (options.Name == nameof(CardReward))
            {
                var extras = options.Candidates.OfType<CardRewardAlternative>().ToArray();
                var screen = Track(NCardRewardSelectionScreen.ShowScreen(options.Creations!, extras));
                return await screen.OptionSelected() is int index ? [index] : [];
            }
            if (options.Source is MendRestSiteOption mend) return await Target(player, mend);
            if (options.Name == nameof(RelicSelectCmd))
            {
                var relics = options.Candidates.Cast<RelicModel>().ToArray();
                var screen = Track(NChooseARelicSelection.ShowScreen(relics));
                return (await screen.RelicsSelected()).Select(Index).ToArray();
            }
            if (options.Name == nameof(CardSelectCmd.FromChooseABundleScreen))
            {
                var bundles = options.Candidates.Cast<IReadOnlyList<CardModel>>().ToArray();
                var screen = Track(NChooseABundleSelectionScreen.ShowScreen(bundles, options.Min == 0));
                return (await screen.CardsSelected()).Select(Index).ToArray();
            }
            var candidates = options.Candidates.Cast<CardModel>().ToArray();
            if (options.Name == nameof(CardSelectCmd.FromChooseACardScreen))
            {
                var screen = Track(NChooseACardSelectionScreen.ShowScreen(candidates, options.Min == 0));
                return (await screen.CardsSelected()).Select(Index).ToArray();
            }

            var prefs = options.Prefs;
            bool upgrade = options.Name == nameof(CardSelectCmd.FromHandForUpgrade);
            if ((upgrade || options.Name == nameof(CardSelectCmd.FromHand)) &&
                NOverlayStack.Instance?.ScreenCount == 0 &&
                NCombatRoom.Instance?.Ui.Hand is { IsInCardSelection: false } activeHand &&
                candidates.All(card => activeHand.GetCardHolder(card) is { } holder &&
                    holder.GetParent() == activeHand.CardHolderContainer && !holder.IsQueuedForDeletion()))
            {
                hand = activeHand;
                // With a null source, vanilla restores holders immediately. The
                // underlying action may finish after the user switches seats.
                var selected = hand.SelectCards(prefs, card => Index(card) >= 0, null,
                    upgrade ? NPlayerHand.Mode.UpgradeSelect : NPlayerHand.Mode.SimpleSelect);
                handSelection = SelectionOf(hand);
                return (await selected).Select(Index).ToArray();
            }
            // A pre-existing human hand selection must remain intact. The native
            // simple grid can show this seat's card instances independently.
            NCardGridSelectionScreen grid = options.Name switch
            {
                nameof(CardSelectCmd.FromDeckForUpgrade) =>
                    Track(NDeckUpgradeSelectScreen.ShowScreen(candidates, prefs, player.RunState)),
                nameof(CardSelectCmd.FromDeckForTransformation) =>
                    Track(NDeckTransformSelectScreen.ShowScreen(candidates,
                        options.Source as Func<CardModel, CardTransformation> ?? (c => new CardTransformation(c)), prefs)),
                nameof(CardSelectCmd.FromDeckForEnchantment) =>
                    Track(NDeckEnchantSelectScreen.ShowScreen(candidates, (EnchantmentModel)options.Source!,
                        options.Amount, prefs)),
                nameof(CardSelectCmd.FromDeckGeneric) => Push(NDeckCardSelectScreen.Create(candidates, prefs)),
                nameof(CardSelectCmd.FromCombatPile) => Push(NCombatPileCardSelectScreen.Create(
                    (CardPile)options.Source!, prefs, card => Index(card) >= 0)),
                nameof(CardSelectCmd.FromSimpleGridForRewards) =>
                    Push(NSimpleCardSelectScreen.Create(options.Creations!, prefs)),
                _ => Push(NSimpleCardSelectScreen.Create(candidates, prefs))
            };
            return (await grid.CardsSelected()).Select(Index).ToArray();
        }

        private static Player? Teammate(Node? node) => node switch
        {
            NRestSiteCharacter character => character.Player,
            NMultiplayerPlayerState state => state.Player,
            _ => null
        };

        private async Task<int[]> Target(Player player, MendRestSiteOption mend)
        {
            var room = NRestSiteRoom.Instance ?? throw new InvalidOperationException("营火不可用");
            Control anchor = room.GetButtonForOption(mend) as Control ?? room.GetCharacterForPlayer(player)?.Hitbox
                ?? throw new InvalidOperationException("找不到营火角色");
            targeting = NTargetManager.Instance ?? throw new InvalidOperationException("无法选择目标");
            bool controller = NControllerManager.Instance?.IsUsingDirectionalNavigation == true;
            var targets = room.characterAnims.Where(c => Index(c.Player) >= 0)
                .Select(c => (c.Hitbox, c.Hitbox.FocusMode, c.Hitbox.FocusNeighborLeft, c.Hitbox.FocusNeighborRight)).ToArray();
            var hover = AccessTools.Method(typeof(MendRestSiteOption), "OnNodeHovered")
                .CreateDelegate<NTargetManager.NodeHoveredEventHandler>(mend);
            var unhover = AccessTools.Method(typeof(MendRestSiteOption), "OnNodeUnhovered")
                .CreateDelegate<NTargetManager.NodeUnhoveredEventHandler>(mend);
            targeting.NodeHovered += hover;
            targeting.NodeUnhovered += unhover;
            try
            {
                room.AnimateDescriptionDown();
                targeting.StartTargeting(TargetType.AnyPlayer, anchor.GetGlobalRect().GetCenter(),
                    controller ? TargetMode.Controller : TargetMode.ClickMouseToTarget,
                    () => !Manual.Controls(player.NetId), node => Teammate(node) is { } ally && Index(ally) >= 0);
                if (controller)
                {
                    for (int i = 0; i < targets.Length; i++)
                    {
                        var hitbox = targets[i].Hitbox;
                        hitbox.FocusMode = Control.FocusModeEnum.All;
                        hitbox.FocusNeighborLeft = targets[(i + targets.Length - 1) % targets.Length].Hitbox.GetPath();
                        hitbox.FocusNeighborRight = targets[(i + 1) % targets.Length].Hitbox.GetPath();
                    }
                    targets.FirstOrDefault().Hitbox?.GrabFocus();
                }
                var ally = Teammate(await targeting.SelectionFinished());
                return ally == null ? [] : [Index(ally)];
            }
            finally
            {
                targeting.NodeHovered -= hover;
                targeting.NodeUnhovered -= unhover;
                if (GodotObject.IsInstanceValid(room))
                {
                    unhover(anchor);
                    if (!ReferenceEquals(selection, this)) room.AnimateDescriptionUp();
                }
                if (controller)
                    foreach (var target in targets)
                    {
                        if (!GodotObject.IsInstanceValid(target.Hitbox)) continue;
                        target.Hitbox.FocusMode = target.FocusMode;
                        target.Hitbox.FocusNeighborLeft = target.FocusNeighborLeft;
                        target.Hitbox.FocusNeighborRight = target.FocusNeighborRight;
                    }
            }
        }
    }
}
