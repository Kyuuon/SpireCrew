using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static partial class ChoiceBots
{
    // The screen and the wire use objects, never card labels. Formatting a
    // prompt is optional and is only done when a model actually needs one.
    private sealed class Options(string name, object[] candidates, int min, int max, bool cancelable = false)
    {
        public string Name => name;
        public object[] Candidates => candidates;
        public int Min => min;
        public int Max => Math.Min(max, candidates.Length);
        public bool Cancelable => cancelable;
        public CardSelectorPrefs Prefs { get; init; }
        public object? Source { get; init; }
        public int Amount { get; init; }
        public List<CardCreationResult>? Creations { get; init; }
        public int[]? RewardIndices { get; init; }

        private string[]? labels;
        public string[] Items => labels ??= candidates.Select(Label).ToArray();

        public bool SameAs(Options live) =>
            Min == live.Min && Max == live.Max && Cancelable == live.Cancelable &&
            candidates.SequenceEqual(live.Candidates, ReferenceEqualityComparer.Instance);

        public bool Accepts(int[] chosen) =>
            (chosen.Length >= min || cancelable && chosen.Length == 0) && chosen.Length <= Max &&
            chosen.All(i => i >= 0 && i < candidates.Length) && chosen.Distinct().Count() == chosen.Length;

        public PlayerChoiceResult Encode(int[] picks) => name switch
        {
            nameof(CardReward) => PlayerChoiceResult.FromIndex(picks.Length == 0 ? null : RewardIndices![picks[0]]),
            nameof(MendRestSiteOption) => PlayerChoiceResult.FromPlayerId(picks.Length == 0 ? null : ((Player)candidates[picks[0]]).NetId),
            nameof(RelicSelectCmd) or nameof(CardSelectCmd.FromChooseABundleScreen) or nameof(CardSelectCmd.FromChooseACardScreen)
                => PlayerChoiceResult.FromIndex(picks.Length == 0 ? -1 : picks[0]),
            nameof(CardSelectCmd.FromSimpleGrid) or nameof(CardSelectCmd.FromSimpleGridForRewards)
                => PlayerChoiceResult.FromIndexes(picks.ToList()),
            nameof(CardSelectCmd.FromCombatPile) or nameof(CardSelectCmd.FromHand) or nameof(CardSelectCmd.FromHandForUpgrade)
                => PlayerChoiceResult.FromMutableCombatCards(picks.Select(i => (CardModel)candidates[i])),
            _ => PlayerChoiceResult.FromMutableDeckCards(picks.Select(i => (CardModel)candidates[i]))
        };

        public string Prompt()
        {
            string purpose = Prefs.Prompt?.LocEntryKey ?? name;
            purpose += Source switch
            {
                EnchantmentModel enchantment => $" {enchantment.Id.Entry} x{Amount}",
                AbstractModel model => $" ({model.Id.Entry})",
                CardPile pile => $" from {pile.Type}",
                _ => ""
            };
            string skip = min == 0 || cancelable ? "skip with [] to decline. " : "";
            return $"Choose {min}..{Max} unique indexes (0-based) for {purpose}. " +
                $"action = [index,...] in selection order. {skip}Options: " +
                string.Join(" | ", Items.Select((s, i) => $"{i}={s}"));
        }

        public string Receipt(int[] picks) => name + ": " + (picks.Length == 0 ? "skipped" :
            string.Join(", ", picks.Select(i => labels?[i] ?? i.ToString())));

        internal static string FormatChoice(object choice) => Label(choice);

        private static string Label(object choice)
        {
            if (choice is CardRewardAlternative extra) return extra.OptionId+" "+extra.Title.GetFormattedText();
            if (choice is Player ally) return $"{Crew.PlayerName(ally)} {ally.Character.Id.Entry} {ally.Creature.CurrentHp}/{ally.Creature.MaxHp}";
            if (choice is RelicModel relic) return relic.Id.Entry+" "+RoomBots.Format(relic.DynamicDescription);
            if (choice is IReadOnlyList<CardModel> bundle) return string.Join(", ", bundle.Select(Label));
            var card = (CardModel)choice;
            string text = $"{card.Id.Entry}{(card.IsUpgraded ? "+" : "")} {card.Type} {card.Rarity}";
            if (card.Enchantment is { } enchantment) text += $" {enchantment.Id.Entry} x{enchantment.Amount}";
            if (card.Affliction is { } affliction) text += $" {affliction.Id.Entry}";
            if (card.IsSlyThisTurn) text += " Sly";
            return text+" "+RoomBots.CardText(card);
        }
    }

    private sealed record Pending(PlayerChoiceSynchronizer Sync, uint Id, Task Confirmation, Func<Options> Read)
    {
        public Options? Captured;
        public string? Submitted;
        public Crew.Decision? Answer;
    }

    private sealed record Preselection(object Source, object[]? Targets, string? AlternativeId);
    private static readonly Dictionary<Player, Queue<Pending>> Queues = [];
    private static readonly Dictionary<Player, Preselection> Preselected = [];

    internal static IReadOnlyList<CardModel> PeekRewardCards(CardReward reward) =>
        reward.IsPopulated ? Capture.RewardCards(reward).Select(c => c.Card).ToArray() : [];

    internal static string DescribeItem(object item) => Options.FormatChoice(item);

    internal static void Preselect(Player player, object source, object[]? targets = null, string? alternativeId = null) =>
        Preselected[player] = new(source, targets, alternativeId);

    internal static void ClearPreselect(Player player) => Preselected.Remove(player);

    // The host handles queue bookkeeping even for seats delegated to another peer.
    [HarmonyPatch(typeof(GenericHookGameAction), nameof(GenericHookGameAction.SetChoiceContext))]
    private static class EnqueueHook
    {
        private static void Postfix(GenericHookGameAction __instance)
        {
            if (__instance.State == GameActionState.None && LocalPlayers.Hosting && LocalPlayers.IsSeat(__instance.OwnerId))
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueueHookAction(__instance);
        }
    }

    [HarmonyPatch(typeof(GameAction), nameof(GameAction.WaitForActionToResumeExecutingAfterPlayerChoice))]
    private static class Resume
    {
        private static void Prefix(GameAction __instance)
        {
            if (__instance.State == GameActionState.GatheringPlayerChoice && LocalPlayers.Hosting && LocalPlayers.IsSeat(__instance.OwnerId))
                RunManager.Instance.ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice(__instance);
        }
    }

    public static bool Busy(Player player) => Queues.TryGetValue(player, out var queue) && queue.Count != 0;

    public static void Reset()
    {
        ReleaseManual();
        Queues.Clear();
        Preselected.Clear();
    }

    public static void Tick(Player player)
    {
        if (!Queues.TryGetValue(player, out var queue) || !queue.TryPeek(out var current)) return;
        int slot = LocalPlayers.Slot(player.NetId);
        bool active = current.Sync == RunManager.Instance.PlayerChoiceSynchronizer;
        if (!active || current.Confirmation.IsCompleted)
        {
            queue.Dequeue();
            if (ReferenceEquals(selection?.Pending, current)) ReleaseManual();
            if (active && current.Confirmation.IsCompletedSuccessfully && current.Submitted != null)
            {
                Crew.Record(slot, current.Submitted);
                current.Answer?.Complete(slot);
            }
            else if (active && current.Confirmation.IsFaulted)
                Crew.Fail(slot, $"选项 #{current.Id} 同步失败");
            Crew.CancelDecision(slot,current);
            return;
        }
        if (!SeatControl.Drives(slot) || current.Submitted != null || SeatActions.Busy(player.NetId)) return;
        if (Manual.Controls(player.NetId))
        {
            Preselected.Remove(player);
            Crew.CancelDecision(slot, current);
            current.Captured = null;
            ManualChoice(player, slot, current);
            return;
        }
        if (ReferenceEquals(selection?.Pending, current)) ReleaseManual();
        if (Crew.Paused(slot) || Crew.Retrying(slot))
        {
            if (Crew.Paused(slot)) Preselected.Remove(player);
            current.Captured = null;
            return;
        }
        try { Choose(player, slot, current); }
        catch (Exception e)
        {
            Crew.Fail(slot, $"选项 #{current.Id} · {e.Message}");
            SpireCrewMod.Warn("自动选择", e);
        }
    }

    private static void Choose(Player player, int slot, Pending current)
    {
        bool cached=current.Captured!=null;
        var options = current.Captured ??= current.Read();
        int count = options.Candidates.Length;
        if (options.Min > options.Max && !options.Cancelable)
            throw new InvalidOperationException($"原版选择要求 {options.Min} 张，只有 {count} 张可选");
        if (count==0 || !options.Cancelable && options.Min==1 && count==1 && !options.Prefs.RequireManualConfirmation)
        {
            Preselected.Remove(player);
            Submit(player, current, options, count==0 ? [] : [0]);
            return;
        }
        if (Preselected.Remove(player, out var pre) && ReferenceEquals(options.Source, pre.Source))
        {
            int[]? preChosen = null;
            if (pre.AlternativeId != null)
            {
                int idx = Array.FindIndex(options.Candidates, c => c is CardRewardAlternative alt && alt.OptionId == pre.AlternativeId);
                if (idx >= 0) preChosen = [idx];
            }
            else if (pre.Targets is { Length: > 0 })
            {
                var mapped = new List<int>(pre.Targets.Length);
                foreach (var target in pre.Targets)
                {
                    int idx = Array.FindIndex(options.Candidates, c => ReferenceEquals(c, target));
                    if (idx < 0 || mapped.Contains(idx)) { mapped.Clear(); break; }
                    mapped.Add(idx);
                }
                if (mapped.Count == pre.Targets.Length) preChosen = mapped.ToArray();
            }
            else if (pre.Targets is { Length: 0 }) preChosen = [];
            if (preChosen != null && options.Accepts(preChosen))
            {
                Submit(player, current, options, preChosen);
                return;
            }
        }
        // Refresh the candidate snapshot when we actually ask, including after a wait.
        if (!Crew.Decide(slot,current,"choice",()=> (cached ? current.Captured=current.Read() : options).Prompt(),
            options.Min==0 || options.Cancelable ? ["submit","skip"] : ["submit"],out var answer)) return;
        options=current.Captured!;
        count=options.Candidates.Length;
        current.Captured = null;
        // Rewards can change during an inference. Never carry the old index
        // across a reroll, including when two card models have the same ID.
        var live = current.Read();
        if (!options.SameAs(live)) return;
        var chosen = Crew.ParseIndexes(answer.Action,answer.Next=="skip" ? 0 : Math.Max(1,options.Min),answer.Next=="skip" ? 0 : options.Max,count);
        if (chosen == null || !options.Accepts(chosen))
        {
            Crew.Fail(slot, $"选项 #{current.Id} 的模型回复无效");
            return;
        }
        answer.Accept(slot);
        current.Answer=answer;
        Submit(player, current, options, chosen);
    }

    private static void Submit(Player player, Pending current, Options options, int[] chosen)
    {
        if (current.Confirmation.IsCompleted || current.Submitted != null ||
            current.Sync != RunManager.Instance.PlayerChoiceSynchronizer || !SeatControl.Drives(LocalPlayers.Slot(player.NetId))) return;
        if (!options.Accepts(chosen)) throw new InvalidOperationException("选择结果不符合当前规则");
        var result = options.Encode(chosen).ToNetData();
        // A local host may synchronously finish this task and open the next
        // selection. Mark this one first. A delayed echo must never double-pay.
        current.Submitted = options.Receipt(chosen);
        current.Captured = null;
        LocalPlayers.SendAs(player.NetId, new PlayerChoiceMessage { choiceId = current.Id, result = result });
    }
}
