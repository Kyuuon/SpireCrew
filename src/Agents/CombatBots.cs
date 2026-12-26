using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireCrew;

[HarmonyPatch]
internal static class CombatBots
{
    // Same host path as HandleRequestEnqueueActionMessage. RequestEnqueue alone
    // substitutes the host's ID on the wire. Retain the action to watch its completion.
    internal static readonly Action<ActionQueueSynchronizer, GameAction, ulong> Submit =
        AccessTools.Method(typeof(ActionQueueSynchronizer), "EnqueueAction")
            .CreateDelegate<Action<ActionQueueSynchronizer, GameAction, ulong>>();
    private static readonly Dictionary<Player, Turn> Turns = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PowerModel,object> Shared = new();
    public static bool SharedPower(PowerModel power) => Shared.TryGetValue(power,out _);
    internal static bool Cooperative(CardModel card) => card.TargetType is TargetType.AllAllies or TargetType.AnyAlly ||
        card.MultiplayerConstraint==CardMultiplayerConstraint.MultiplayerOnly;

    // The native callback identifies the actual power and its source even
    // when an ally aura lives only on the caster (e.g. Underworld).
    [HarmonyPrefix,HarmonyPatch(typeof(Hook),nameof(Hook.AfterPowerAmountChanged))]
    private static void Applied(PowerModel power,decimal amount,CardModel? cardSource)
    {
        if (amount<=0 || power.Owner?.Player is not {} owner || power.TypeForCurrentAmount!=PowerType.Buff ||
            cardSource==null || !Cooperative(cardSource)) return;
        Shared.GetOrCreateValue(power);
        if (LocalPlayers.Count>0 && power.IsVisible)
            CrewPanel.SystemLine($"{TeamChat.Name(owner.NetId)} · {Text(()=>power.Title.GetFormattedText())} ×{power.DisplayAmount}");
        foreach (var (player,turn) in Turns)
        {
            if (player==cardSource.Owner || (owner!=cardSource.Owner && player!=owner)) continue;
            turn.TeamChanged=turn.Recheck=true;
        }
    }

    internal static string Mark(Creature enemy)
    {
        // The same letter stays on the same creature through deaths and summons.
        uint n=enemy.CombatId ?? 0;
        string mark="";
        do { mark=(char)('A'+n%26)+mark; n/=26; } while(n>0);
        return mark;
    }

    private static string EnemyName(Creature enemy)
    {
        var name=Text(()=>enemy.Name);
        if (enemy.CombatState is not {} state) return name;
        var alive=state.Enemies.Where(e=>e.IsAlive).ToArray();
        if (alive.Length<2) return name;
        string side="";
        if (NCombatRoom.Instance is {} room)
        {
            var nodes=alive.Select(e=>room.GetCreatureNode(e)).Where(n=>n?.Hitbox!=null)
                .OrderBy(n=>n!.GetTopOfHitbox().X).ToArray();
            if (nodes.Length==alive.Length)
                side=nodes[0]!.Entity==enemy ? "最左" : nodes[^1]!.Entity==enemy ? "最右" : "";
        }
        return side+Mark(enemy)+"·"+name;
    }

    private static CombatManager Combat => CombatManager.Instance;
    private static ActionQueueSynchronizer Sync => RunManager.Instance.ActionQueueSynchronizer;
    private static ActionQueueSet? observedQueue;
    private static void StateChanged(CombatState _)
    {
        // The game coalesces hand, cost, energy, power and creature changes.
        // A player waiting for teammates doesn't have to rebuild a hand every frame.
        foreach (var turn in Turns.Values) turn.Recheck = true;
    }

    // The client sends a request, then receives a different GameAction from the
    // host. The native queue raises this even for a play it immediately cancels.
    private static void Enqueued(GameAction action)
    {
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction or UndoEndPlayerTurnAction) ||
            !LocalPlayers.IsSeat(action.OwnerId)) return;
        if (RunManager.Instance.DebugOnlyGetState()?.GetPlayer(action.OwnerId) is { } player &&
            Turns.TryGetValue(player, out var turn) && turn.Current) turn.Accept(action);
    }

    private static void ObserveQueue()
    {
        var queue = RunManager.Instance.ActionQueueSet;
        if (observedQueue == queue) return;
        if (observedQueue != null) observedQueue.ActionEnqueued -= Enqueued;
        else Combat.StateTracker.CombatStateChanged += StateChanged;
        observedQueue = queue;
        queue.ActionEnqueued += Enqueued;
    }

    public static void HandOff(Player player)
    {
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        if (Turns.TryGetValue(player, out var turn)) turn.Pause();
        if (player.PlayerCombatState != null) ObserveQueue();
    }

    // Phase two requires a network acknowledgement even from dead or skipped players.
    [HarmonyPostfix, HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static void EnemyBarrier(ActionQueueSynchronizer __instance, GameAction action)
    {
        if (action is not ReadyToBeginEnemyTurnAction || !LocalPlayers.Hosting || __instance != Sync ||
            LocalPlayers.IsSeat(action.OwnerId) || Combat.DebugOnlyGetState() is not { } state) return;
        foreach (var player in state.Players.Where(p => LocalPlayers.IsSeat(p.NetId)).ToArray())
            Submit(__instance, new ReadyToBeginEnemyTurnAction(player), player.NetId);
    }


    [HarmonyPostfix, HarmonyPatch(typeof(CombatManager), nameof(CombatManager.SetReadyToEndTurn))]
    private static void Ended(Player player)
    {
        if (!Turns.TryGetValue(player, out var turn) || !turn.Current || turn.Finished) return;
        turn.Finished = true;
        turn.Cancel();
        if (!turn.Counted)
        {
            Crew.TurnEnded(turn.Slot,(Environment.TickCount64-turn.Started)/1000.0);
            Crew.Record(turn.Slot, $"turn={turn.Number} ended");
            turn.Counted = true;
        }
        else Crew.Record(turn.Slot, $"turn={turn.Number} ended again");
        Crew.Status(turn.Slot, "已结束回合");
    }

    internal static Turn? CurrentTurn(Player? player) =>
        player!=null && !Combat.IsOverOrEnding && Turns.TryGetValue(player,out var t) && t.Current ? t : null;

    public static void Reset()
    {
        if (observedQueue != null)
        {
            observedQueue.ActionEnqueued -= Enqueued;
            Combat.StateTracker.CombatStateChanged -= StateChanged;
        }
        observedQueue = null;
        foreach (var t in Turns.Values) t.Cancel();
        Turns.Clear();
    }

    public static void Tick(Player player)
    {
        if (!SeatControl.Drives(LocalPlayers.Slot(player.NetId))) return;
        Turns.TryGetValue(player, out var turn);
        if (RunManager.Instance.IsChangingRooms || Combat.IsOverOrEnding || player.Creature.IsDead || !Combat.IsPartOfPlayerTurn(player) ||
            Combat.EndingPlayerTurnPhaseOne || Combat.EndingPlayerTurnPhaseTwo ||
            Sync.CombatState != ActionSynchronizerCombatState.PlayPhase || player.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
        {
            if (turn != null) { turn.Cancel(); Turns.Remove(player); }
            return;
        }
        if (turn == null || !turn.Current)
        {
            turn?.Cancel();
            if (Combat.IsPlayerReadyToEndTurn(player)) return;
            ObserveQueue();
            Turns[player] = turn = new Turn(player);
        }
        if (Manual.Controls(player.NetId))
        {
            turn.Pause();
            return;
        }
        if (Crew.Paused(turn.Slot)) { turn.Pause(); return; }
        if (Combat.IsPaused) return;
        turn.Step();
    }

    internal sealed class Turn(Player player)
    {
        public readonly int Slot = LocalPlayers.Slot(player.NetId);
        public readonly long Started = Environment.TickCount64;
        public readonly int Number = player.PlayerCombatState!.TurnNumber;
        private readonly PlayerCombatState state = player.PlayerCombatState!;
        public bool Current => player.PlayerCombatState == state && state.TurnNumber == Number;
        public bool Finished, Counted, Recheck, TeamChanged;
        public int Actions => executed.Count;
        private GameAction? pending;
        private readonly HashSet<GameAction> manual = [];
        private (AbstractModel Item, string Name, int Target)? dispatched;
        private RequestEnqueueActionMessage? sent;
        private bool Ending => pending is EndPlayerTurnAction || sent?.action is NetEndPlayerTurnAction;
        private Option[] options = [];
        private Option[]? atEnd;
        private long lastPlay;
        private Queue<(int Index, int Target)>? plan;
        private readonly HashSet<AbstractModel> remaining = new(ReferenceEqualityComparer.Instance);
        private readonly List<string> executed = [];

        private static string Name(AbstractModel item)
        {
            var name = Text(() => item is CardModel c ? c.Title : ((PotionModel)item).Title.GetFormattedText());
            return name.Length > 0 ? name : item.Id.Entry;
        }

        public string Reply()
        {
            var done = executed.Count == 0 ? "" : "已执行「" + string.Join(" → ", executed) + "」。";
            if (Finished) return done + "本轮已结束。";
            if (Ending) return done + "准备结束回合。";
            if (dispatched is { } move && (sent != null || pending is { State: not (GameActionState.Finished or GameActionState.Canceled) }))
                done += $"已提交「{move.Name}」，等待执行结果。";
            if (Crew.Paused(Slot)) return done + "已暂停，等你指令。";
            if (plan == null) return done+"尚未确定计划。";
            if (plan.Count == 0) return done+"计划结束回合。";
            return done + "接下来计划打「" + string.Join(" → ", plan.Select(m => Name(options[m.Index].Item))) + "」。";
        }

        public Option[] Options() => Capture(player);

        public CardModel? Upcoming
        {
            get
            {
                if (Finished || !Current || Crew.Paused(Slot) || Manual.Controls(player.NetId)) return null;
                if (dispatched?.Item is CardModel sentCard && (sent!=null || pending is PlayCardAction) && Cooperative(sentCard)) return sentCard;
                if (plan==null) return null;
                foreach (var move in plan)
                    if (options[move.Index].Item is CardModel card && Cooperative(card) &&
                        state.Hand.Cards.Contains(card)) return card;
                return null;
            }
        }

        public bool ReplacePlan(Option[] available,string answer)
        {
            if (Finished || Ending || !Current || Manual.Controls(player.NetId) || Crew.Paused(Slot)) return false;
            Cancel();
            // Invalid at decision time is a model error. A legal move that
            // becomes stale while the team plays needs a fresh snapshot.
            if (Parse(answer, available) is not { } moves)
            {
                Fail("模型返回的战斗计划无效");
                return false;
            }
            options=available;
            plan=moves;
            Crew.Status(Slot,"计划就绪");
            remaining.Clear();
            foreach (var option in options) remaining.Add(option.Item);
            return true;
        }

        private void Fail(string reason)
        {
            Pause();
            Crew.Fail(Slot, reason);
        }

        public void Cancel() => Crew.CancelDecision(Slot, this);

        public void Pause()
        {
            Cancel();
            plan = null;
            atEnd = null;
        }

        private string Request()
        {
            TeamChanged=false;
            options = Options();
            return Prompt + Describe(player, options);
        }

        // A teammate can grant energy even after the seat has clicked End Turn.
        // Only reopen our own automatic end. A manual end or forced skip is final.
        private void CheckSupport()
        {
            if (atEnd == null || !Recheck || !Combat.CanUnEndTurn(player) || Combat.AllPlayersReadyToEndTurn()) return;
            Recheck = false;
            var live = Options();
            var before = atEnd;
            atEnd = live;
            bool support=TeamChanged;
            TeamChanged=false;
            if (!live.Any(o => o.Item is CardModel && (o.NewOpportunity(before) ||
                support && o.Playable && o.Targets.Count>0))) return;
            atEnd = null;
            Dispatch(new UndoEndPlayerTurnAction(player, Number));
        }

        public void Step()
        {
            if (manual.Count > 0) return;
            if (sent != null)
            {
                if (SeatActions.Busy(player.NetId)) return;
                sent = null;
                Fail("未收到房主的动作回传");
                return;
            }
            if (pending != null)
            {
                if (pending.State is not (GameActionState.Finished or GameActionState.Canceled)) return;
                var completed = pending;
                pending = null;
                if (completed is UndoEndPlayerTurnAction && Combat.IsPlayerReadyToEndTurn(player)) return;
                if (completed.Exception != null)
                {
                    Fail("游戏执行战斗动作失败");
                    return;
                }
                if (completed.State == GameActionState.Canceled ||
                    completed is PlayCardAction or UsePotionAction && !Executed(completed))
                {
                    // Never resubmit a canceled action on the same snapshot.
                    if (dispatched is not { } moveSent ||
                        Targets(player, moveSent.Item).Any(t => t.Id == moveSent.Target))
                    {
                        Fail("游戏取消了战斗动作");
                        return;
                    }
                    plan = null;
                }
            }
            if (ChoiceBots.Busy(player) || SeatActions.Busy(player.NetId) || Combat.IsExecutingCardOrPotionEffect(player) ||
                RunManager.Instance.ActionQueueSet.ActionQueueIsPaused(player.NetId)) return;

            if (Combat.IsPlayerReadyToEndTurn(player))
            {
                CheckSupport();
                return;
            }
            if (Finished)
            {
                Finished = false;
                atEnd = null;
                plan = null;
                Crew.Record(Slot, $"turn={Number} resumed; check current hand and resources");
            }
            if (plan == null)
            {
                if (!Crew.Decide(Slot, this, "combat", Request, out var answer)) return;
                if (!ReplacePlan(options,answer) || plan==null) return;
                Crew.Accept(Slot);
            }
            var config = Crew.Config(Slot);
            var first = lastPlay == 0;
            var wait = first ? config.StartDelayMs : config.PlayDelayMs;
            if (Environment.TickCount64 - (first ? Started : lastPlay) < wait &&
                !Pacing.HumansDone(RunManager.Instance.DebugOnlyGetState())) return;
            var live = Options();
            if (live.Any(o => !remaining.Contains(o.Item) || o.NewOpportunity(options) ||
                TeamChanged && o.Item is CardModel && o.Playable && o.Targets.Count>0))
            {
                plan = null;
                return;
            }
            if (!plan.TryDequeue(out var move))
            {
                dispatched = null;
                atEnd = live;
                Recheck = true;
                Dispatch(new EndPlayerTurnAction(player, Number));
                return;
            }
            var item = options[move.Index].Item;
            var current = live.FirstOrDefault(o => ReferenceEquals(o.Item, item));
            if (current == null || !current.TryTarget(move.Target, out var target))
            {
                plan = null;
                return;
            }
            GameAction action;
            if (item is CardModel card && card.CanPlayTargeting(target)) action = new PlayCardAction(card, target);
            else if (item is PotionModel potion) action = new UsePotionAction(potion, target, true);
            else
            {
                Fail("游戏无法执行指定目标的动作");
                return;
            }
            remaining.Remove(item);
            lastPlay = Environment.TickCount64;
            var name = Name(item);
            dispatched = (item, name, move.Target);
            Dispatch(action);
            Crew.Status(Slot, $"模型 · {name}");
        }

        private void Dispatch(GameAction action)
        {
            if (LocalPlayers.Hosting)
            {
                Track(action);
                Submit(Sync, action, player.NetId);
                return;
            }
            var game = RunManager.Instance;
            ObserveQueue();
            var request = new RequestEnqueueActionMessage {
                location = game.RunLocationTargetedBuffer.CurrentLocation, action = action.ToNetAction()
            };
            sent = request;
            LocalPlayers.SendAs(player.NetId, request);
        }

        public void Accept(GameAction action)
        {
            if (pending == action) return;
            if (sent is { } request && request.location == RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation &&
                request.action.Equals(action.ToNetAction()))
            {
                sent = null;
                Track(action);
                return;
            }

            // A human may queue several actions or hand the seat back while
            // the host is still echoing them. Wait for each actual result.
            if (!manual.Add(action)) return;
            Pause();
            var potion = action is UsePotionAction use ? player.GetPotionAtSlotIndex((int)use.PotionIndex) : null;
            action.AfterFinished += Done;
            action.BeforeCancelled += Done;
            void Done(GameAction completed)
            {
                completed.AfterFinished -= Done;
                completed.BeforeCancelled -= Done;
                manual.Remove(completed);
                if (!Executed(completed) || RunManager.Instance.DebugOnlyGetState() != player.RunState) return;
                if (completed is PlayCardAction play)
                {
                    executed.Add(play.CardModelId.Entry);
                    Crew.Record(Slot, $"turn={Number} human played card={play.CardModelId.Entry} target={play.TargetId?.ToString() ?? "-1"}");
                }
                else if (completed is UsePotionAction used && potion != null)
                {
                    executed.Add(Name(potion));
                    Crew.Record(Slot, $"turn={Number} human used potion={potion.Id.Entry} target={used.TargetId?.ToString() ?? "-1"}");
                }
            }
        }

        private void Track(GameAction action)
        {
            pending = action;
            if (action is EndPlayerTurnAction or UndoEndPlayerTurnAction) return;
            action.AfterFinished += Resolved;
            action.BeforeCancelled += Resolved;
        }

        // A queued card can leave the hand before its turn to execute. The
        // game then finishes the action without entering the card's effect.
        private static bool Executed(GameAction action) =>
            action.State == GameActionState.Finished && action.Exception == null &&
            action is PlayCardAction { PlayerChoiceContext: not null } or UsePotionAction { PlayerChoiceContext: not null };

        private void Resolved(GameAction action)
        {
            action.AfterFinished -= Resolved;
            action.BeforeCancelled -= Resolved;
            if (pending != action || dispatched is not { } move ||
                RunManager.Instance.DebugOnlyGetState() != player.RunState) return;
            bool card = action is PlayCardAction;
            string outcome = action.Exception != null ? "failed" : "canceled";
            if (Executed(action))
            {
                executed.Add(move.Name);
                outcome = card ? "played" : "used";
            }
            Crew.Record(Slot, $"turn={Number} {outcome} {(card ? "card" : "potion")}={move.Item.Id.Entry} target={move.Target}");
        }
    }

    private const string Prompt = "combat actions: {\"plays\":[[index,targetCombatId],...]} in play order. " +
        "Indexes are unique. Each target belongs to its index's targets (-1 = untargeted/self). " +
        "Each play must be legal when executed. The turn ends after the list. {\"plays\":[]} ends it immediately.\n";

    internal static Queue<(int Index, int Target)>? Parse(string? answer, Option[] options)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        try
        {
            using var doc = JsonDocument.Parse(answer);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().Count(x => x.NameEquals("plays")) != 1 ||
                !doc.RootElement.TryGetProperty("plays", out var moves) || moves.ValueKind != JsonValueKind.Array || moves.GetArrayLength() > options.Length) return null;
            Queue<(int Index, int Target)> plan = new();
            foreach (var pair in moves.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 || !pair[0].TryGetInt32(out var index) ||
                    index < 0 || index >= options.Length || plan.Any(x => x.Index == index) || !pair[1].TryGetInt32(out var target)) return null;
                // A prior move might supply the energy needed by a later card.
                if (plan.Count == 0 ? !options[index].TryTarget(target, out _) : !options[index].Targets.ContainsKey(target))
                    return null;
                plan.Enqueue((index, target));
            }
            return plan;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static bool Usable(PotionModel p) => p.Usage is PotionUsage.AnyTime or PotionUsage.CombatOnly &&
        p.Owner.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked && !p.IsQueued && p.PassesCustomUsabilityCheck;

    internal sealed record Option(AbstractModel Item, Dictionary<int, Creature?> Targets, bool Playable,
        int Cost = 0, int StarCost = 0, int Energy = 0, int Stars = 0)
    {
        public bool TryTarget(int id, out Creature? target) => Targets.TryGetValue(id, out target) && Playable;

        // CardModel is mutable, so compare against the actual values at decision time.
        public bool NewOpportunity(Option[] previous)
        {
            if (!Playable || Targets.Count == 0) return false;
            var old = previous.FirstOrDefault(o => ReferenceEquals(o.Item, Item));
            return old == null || !old.Playable || Targets.Keys.Any(id => !old.Targets.ContainsKey(id)) ||
                Cost < old.Cost || StarCost < old.StarCost ||
                Energy > old.Energy && Cost > 0 || Stars > old.Stars && StarCost > 0;
        }
    }

    private static Option[] Capture(Player player)
    {
        if (player.PlayerCombatState is not { } state || player.Creature.CombatState == null) return [];
        List<Option> options = [];
        foreach (AbstractModel item in state.Hand.Cards.Cast<AbstractModel>().Concat(player.Potions))
        {
            try
            {
                if (item is PotionModel potion && !Usable(potion)) continue;
                var targets = Targets(player, item).ToDictionary(t => t.Id, t => t.Target);
                options.Add(item is CardModel card ? new Option(item, targets, card.CanPlay(),
                    card.EnergyCost.GetAmountToSpend(), card.GetStarCostWithModifiers(), state.Energy, state.Stars)
                    : new Option(item, targets, true));
            }
            catch (Exception ex) { SpireCrewMod.Warn("读取战斗选项 " + item.Id.Entry, ex); }
        }
        return options.ToArray();
    }

    private static IEnumerable<(int Id, Creature? Target)> Targets(Player player, AbstractModel item)
    {
        var combat = player.Creature.CombatState!;
        var type = item is CardModel card ? card.TargetType : ((PotionModel)item).TargetType;
        bool Valid(Creature? target) => item is CardModel c ? c.IsValidTarget(target) : ((PotionModel)item).IsValidTarget(target);
        if (type is not (TargetType.AnyEnemy or TargetType.AnyAlly or TargetType.AnyPlayer))
        {
            var target = type == TargetType.Self && item is PotionModel ? player.Creature : null;
            if (Valid(target)) yield return (-1, target);
            yield break;
        }
        var candidates = type == TargetType.AnyEnemy ? combat.HittableEnemies :
            combat.PlayerCreatures.Where(c => c.IsPlayer && (type != TargetType.AnyAlly || c != player.Creature));
        foreach (var target in candidates)
            if (target.CombatId is { } id && Valid(target) && Hook.ShouldAllowTargeting(combat, target, out _))
                yield return ((int)id, target);
    }

    // AttackIntent.GetSingleDamage uses LocalContext.GetMe and would show the
    // host's vulnerability modifiers to every agent. Resolve for this seat instead.
    private static int Damage(Player player, Creature enemy, AttackIntent intent) =>
        Math.Max(0, (int)Hook.ModifyDamage(player.RunState, player.Creature.CombatState, player.Creature, enemy,
            intent.DamageCalc?.Invoke() ?? 0, ValueProp.Move, null, null, ModifyDamageHookType.All,
            CardPreviewMode.None, out _)) * intent.Repeats;


    private static string Text(Func<string> get)
    {
        try { return Regex.Replace(get(), @"\[img\].*?\[/img\]|\[[^\]]+\]|\s+", " ").Trim(); }
        catch { return ""; } // Some modded cards have no localization.
    }

    internal static DamageReceivedEntry? Highlight(Player player) => Combat.History.Entries.OfType<DamageReceivedEntry>()
        .Where(h=>h.Dealer?.Player is {} actor && actor!=player && h.Receiver.IsEnemy &&
            h.Result.UnblockedDamage>0 && (h.HappenedThisTurn(player.Creature.CombatState) || h.HappenedLastPlayerTurn(player)))
        .MaxBy(h=>h.Result.UnblockedDamage);

    private static void DescribeAlly(StringBuilder b, Player ally,HashSet<string> descriptions)
    {
        if (ally.PlayerCombatState is not { } state) return;
        b.Append($" energy={state.Energy} stars={state.Stars}");
        b.Append(" hand (for coordination only)=[");
        foreach (var card in state.Hand.Cards)
        {
            try
            {
                var cost = card.EnergyCost.CostsX ? "X" : card.EnergyCost.GetAmountToSpend().ToString();
                var stars = card.HasStarCostX ? "X" : card.GetStarCostWithModifiers().ToString();
                var key=card.Id.Entry+(card.IsUpgraded ? "+" : "");
                b.Append($"{key}({cost}{(stars=="0" ? "" : "★"+stars)}{(card.CanPlay() ? "" : "不可用")})");
                var desc=Text(()=>card.GetDescriptionForPile(PileType.Hand));
                if (descriptions.Add(key+":"+desc)) b.Append(desc);
                b.Append('|');
            }
            catch (Exception ex) { SpireCrewMod.Warn("读取队友牌 " + card.Id.Entry, ex); }
        }
        b.Append(']');
    }

    public static string Describe(Player player, Option[]? options=null)
    {
        if (player.PlayerCombatState is not { } state || player.Creature.CombatState is not { } combat) return "";
        options??=Capture(player);
        var b = new StringBuilder($"Turn={state.TurnNumber} energy={state.Energy} stars={state.Stars} draw={state.DrawPile.Cards.Count} discard={state.DiscardPile.Cards.Count}");
        if (state.OrbQueue.Capacity > 0) b.Append($" orbs={string.Join(',', state.OrbQueue.Orbs.Select(x => x.Id.Entry))}/{state.OrbQueue.Capacity}");
        if (state.Arrows.Count > 0) b.Append($" arrows={state.AvailableArrowCount}");
        bool viewHands = Crew.Config(LocalPlayers.Slot(player.NetId)).ViewHands;
        HashSet<string> descriptions=[];
        foreach (var c in combat.Creatures.Where(c => c.IsAlive))
        {
            var role = c == player.Creature ? "self" : c.IsEnemy ? "enemy" : c.IsPet ? "pet" : "ally";
            string label=c.IsPlayer && c.Player is {} who ? TeamChat.PlayerName(who.NetId) :
                c.IsEnemy ? EnemyName(c) : Text(()=>c.Name);
            b.Append($"\n{role}={c.CombatId} {c.ModelId.Entry} 「{label}」");
            if (c != player.Creature) b.Append($" {c.CurrentHp}/{c.MaxHp}");
            b.Append($" block={c.Block}");
            foreach (var power in c.Powers)
            {
                b.Append($" {power.Id.Entry}:{power.Amount}");
                if (SharedPower(power)) b.Append($"[配合 {Text(()=>power.HoverTips.OfType<HoverTip>().FirstOrDefault().Description)}]");
            }
            if (c != player.Creature && c.IsPlayer && c.Player is { } ally)
            {
                b.Append(Combat.IsPlayerReadyToEndTurn(ally) ? " 已结束" : " 行动中");
                if (CurrentTurn(ally)?.Upcoming is {} next) b.Append($" 拟打「{Text(()=>next.Title)}」尚未生效");
                if (viewHands) DescribeAlly(b, ally,descriptions);
            }
            if (!c.IsEnemy) continue;
            if (!c.IsHittable || !Hook.ShouldAllowTargeting(combat, c, out _)) b.Append(" untargetable");
            foreach (var intent in c.Monster!.NextMove.Intents)
                b.Append(intent is AttackIntent attack ? $" attack={Damage(player,c,attack)}({attack.Repeats} hits)" : $" {intent.IntentType}");
        }
        for (var i = 0; i < options.Length; i++)
        {
            var option = options[i];
            var ids = option.Targets.Count == 0 ? "none" : string.Join(',', option.Targets.Keys);
            if (option.Item is PotionModel p)
            {
                b.Append($"\n{i} POTION {p.Id.Entry} {p.TargetType} targets={ids} {Text(() => p.DynamicDescription.GetFormattedText())}");
                continue;
            }
            var c = (CardModel)option.Item;
            var cost = c.EnergyCost.CostsX ? "X" : option.Cost.ToString();
            b.Append($"\n{i} {c.Id.Entry}{(c.IsUpgraded ? "+" : "")} cost={cost}");
            var stars = option.StarCost;
            if (stars > 0 || c.HasStarCostX) b.Append($" stars={stars}");
            if (!option.Playable) b.Append(" currently-unplayable");
            b.Append($" {c.TargetType} targets={ids} {Text(() => c.GetDescriptionForPile(PileType.Hand))}");
        }
        return b.ToString();
    }
}
