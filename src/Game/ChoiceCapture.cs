using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.TestSupport;

namespace SpireCrew;

internal static partial class ChoiceBots
{
    // Bind where the game is actually waiting. At this instruction the original
    // synchronizer, player and choice ID are already on the stack. Supply the
    // very same objects the local selector would have received. No asynchronous
    // association, replay of predicates, or second reservation is needed.
    [HarmonyPatch]
    private static class Capture
    {
        private static readonly Dictionary<MethodBase, string> Sources = [];
        private static readonly MethodInfo WaitMethod=AccessTools.Method(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice));

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var command in typeof(CardSelectCmd).GetMethods(BindingFlags.Public | BindingFlags.Static |
                         BindingFlags.DeclaredOnly))
            {
                if (command.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>()==null) continue;
                var body=AccessTools.AsyncMoveNext(command);
                if (PatchProcessor.GetOriginalInstructions(body).Any(i=>i.Calls(WaitMethod)))
                    Sources[body]=command.Name;
            }
            Add(typeof(RelicSelectCmd), nameof(RelicSelectCmd.FromChooseARelicScreen));
            Add(typeof(CardReward), "OnSelect");
            Add(typeof(MendRestSiteOption), nameof(MendRestSiteOption.OnSelect));
            return Sources.Keys;

            static void Add(Type type, string method) =>
                Sources[AccessTools.AsyncMoveNext(AccessTools.Method(type, method))] = type.Name;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            string name = Sources[__originalMethod];
            int index = code.FindIndex(i => i.Calls(WaitMethod));
            if (index < 0 || code.FindIndex(index + 1, i => i.Calls(WaitMethod)) >= 0)
                throw new InvalidOperationException($"Expected one remote choice in {name}");

            var extra = new List<CodeInstruction>();
            var fields = AccessTools.GetDeclaredFields(__originalMethod.DeclaringType!);
            void Field<T>(string? fieldName = null)
            {
                var field = fields.Single(f => f.FieldType == typeof(T) && (fieldName == null || f.Name == fieldName));
                extra.Add(new(OpCodes.Ldarg_0));
                extra.Add(new(OpCodes.Ldfld, field));
            }

            // Find the list used as the first argument to GetSelectedCards by
            // type and data flow, without depending on compiler local indexes.
            void Cards()
            {
                int call = code.FindIndex(i => i.operand is MethodInfo m &&
                    m.DeclaringType == typeof(ICardSelector) && m.Name == nameof(ICardSelector.GetSelectedCards));
                var locals = __originalMethod.GetMethodBody()!.LocalVariables;
                for (int i = call - 1; i >= 0; i--)
                {
                    var op = code[i];
                    if (op.operand is FieldInfo selector && selector.FieldType == typeof(ICardSelector)) break;
                    if (op.opcode == OpCodes.Ldfld && op.operand is FieldInfo list && list.FieldType == typeof(List<CardModel>) &&
                        code[i - 1].operand is FieldInfo closure && closure.FieldType == list.DeclaringType &&
                        code[i - 2].opcode == OpCodes.Ldarg_0)
                    {
                        // A simple grid closes over the copied list for index mapping.
                        extra.AddRange(code.GetRange(i - 2, 3).Select(instruction => instruction.Clone()));
                        return;
                    }
                    if (!op.IsLdloc() || op.opcode == OpCodes.Ldloca || op.opcode == OpCodes.Ldloca_S) continue;
                    Type type = op.operand is LocalBuilder local ? local.LocalType : locals[op.LocalIndex()].LocalType;
                    if (!typeof(IEnumerable<CardModel>).IsAssignableFrom(type)) break;
                    extra.Add(op.Clone());
                    return;
                }
                throw new InvalidOperationException($"Cannot identify native candidates in {name}");
            }

            extra.Add(new(OpCodes.Ldstr, name));
            string handler;
            switch (name)
            {
                case nameof(CardReward):
                    Field<CardReward>();
                    Field<IReadOnlyList<CardRewardAlternative>>();
                    handler = nameof(Reward);
                    break;
                case nameof(MendRestSiteOption):
                    Field<MendRestSiteOption>();
                    handler = nameof(Mend);
                    break;
                case nameof(RelicSelectCmd):
                    Field<IReadOnlyList<RelicModel>>();
                    extra.Add(new(OpCodes.Ldc_I4_1));
                    handler = nameof(Single);
                    break;
                case nameof(CardSelectCmd.FromChooseABundleScreen):
                    Field<IReadOnlyList<IReadOnlyList<CardModel>>>();
                    Field<bool>("canSkip");
                    handler = nameof(Single);
                    break;
                case nameof(CardSelectCmd.FromChooseACardScreen):
                    Field<IReadOnlyList<CardModel>>();
                    Field<bool>("canSkip");
                    handler = nameof(Single);
                    break;
                case nameof(CardSelectCmd.FromSimpleGridForRewards):
                    Field<List<CardCreationResult>>();
                    Field<CardSelectorPrefs>();
                    handler = nameof(GridRewards);
                    break;
                default:
                    Cards();
                    if (name == nameof(CardSelectCmd.FromHandForUpgrade))
                        extra.Add(CodeInstruction.Call(typeof(Capture), nameof(UpgradePrefs)));
                    else Field<CardSelectorPrefs>();
                    switch (name)
                    {
                        case nameof(CardSelectCmd.FromDeckForTransformation): Field<Func<CardModel, CardTransformation>>(); break;
                        case nameof(CardSelectCmd.FromDeckForEnchantment): Field<EnchantmentModel>(); break;
                        case nameof(CardSelectCmd.FromCombatPile): Field<CardPile>(); break;
                        case nameof(CardSelectCmd.FromHand):
                        case nameof(CardSelectCmd.FromHandForUpgrade): Field<AbstractModel>(); break;
                        default: extra.Add(new(OpCodes.Ldnull)); break;
                    }
                    if (name == nameof(CardSelectCmd.FromDeckForEnchantment)) Field<int>("amount");
                    else extra.Add(new(OpCodes.Ldc_I4_0));
                    handler = nameof(Selection);
                    break;
            }
            extra[0].MoveLabelsFrom(code[index]);
            code[index].opcode = OpCodes.Call;
            code[index].operand = AccessTools.Method(typeof(Capture), handler);
            code.InsertRange(index, extra);
            return code;
        }

        private static CardSelectorPrefs UpgradePrefs() =>
            new(new MegaCrit.Sts2.Core.Localization.LocString("gameplay_ui", "CHOOSE_CARD_UPGRADE_HEADER"), 1);

        private static Task<PlayerChoiceResult> Single(PlayerChoiceSynchronizer sync, Player player, uint id,
            string name, IEnumerable<object> choices, bool canSkip) =>
            Wait(sync, player, id, () => new(name, choices.ToArray(), canSkip ? 0 : 1, 1));

        private static Task<PlayerChoiceResult> Mend(PlayerChoiceSynchronizer sync, Player player, uint id,
            string name, MendRestSiteOption mend) =>
            Wait(sync, player, id, () => new(name, player.RunState.Players.Where(p => p != player).ToArray(), 0, 1)
                { Source = mend });

        private static Task<PlayerChoiceResult> Reward(PlayerChoiceSynchronizer sync, Player player, uint id,
            string name, CardReward reward, IReadOnlyList<CardRewardAlternative> extras) =>
            Wait(sync, player, id, () =>
            {
                // The game keeps the original alternatives array after a reroll.
                // Retain its wire positions even when a button disappears.
                var cards = RewardCards(reward).ToList();
                var choices = cards.Select(x => (object)x.Card).ToList();
                var indices = Enumerable.Range(0, cards.Count).ToList();
                for (int i = 0; i < extras.Count; i++)
                {
                    if (!reward.CanReroll && extras[i].OptionId == "REROLL") continue;
                    choices.Add(extras[i]);
                    indices.Add(cards.Count + i);
                }
                return new(name, choices.ToArray(), 1, 1) { Source = reward, Creations = cards, RewardIndices = indices.ToArray() };
            });

        internal static readonly AccessTools.FieldRef<CardReward, List<CardCreationResult>> RewardCards =
            AccessTools.FieldRefAccess<CardReward, List<CardCreationResult>>("_cards");

        private static Task<PlayerChoiceResult> GridRewards(PlayerChoiceSynchronizer sync, Player player, uint id,
            string name, List<CardCreationResult> cards, CardSelectorPrefs prefs) =>
            Wait(sync, player, id, () => new(name, cards.Select(c => c.Card).ToArray(), prefs.MinSelect, prefs.MaxSelect)
                { Prefs = prefs, Creations = cards.ToList() });

        private static Task<PlayerChoiceResult> Selection(PlayerChoiceSynchronizer sync, Player player, uint id,
            string name, IEnumerable<CardModel> cards, CardSelectorPrefs prefs, object? source, int amount) =>
            Wait(sync, player, id, () =>
            {
                // The draw pile must never reveal the future draw order.
                var visible = source is CardPile { Type: PileType.Draw }
                    ? cards.OrderBy(card => card.Rarity).ThenBy(card => card.Id.Entry, StringComparer.Ordinal)
                    : cards;
                return new(name, visible.ToArray(), prefs.MinSelect, prefs.MaxSelect, prefs.Cancelable)
                    { Prefs = prefs, Source = source, Amount = amount };
            });

        private static Task<PlayerChoiceResult> Wait(PlayerChoiceSynchronizer sync, Player player, uint id, Func<Options> read)
        {
            var task = sync.WaitForRemoteChoice(player, id);
            if (!task.IsCompleted && LocalPlayers.IsSeat(player.NetId))
            {
                if (!Queues.TryGetValue(player, out var queue)) Queues[player] = queue = new();
                queue.Enqueue(new(sync, id, task, read));
            }
            return task;
        }
    }
}
