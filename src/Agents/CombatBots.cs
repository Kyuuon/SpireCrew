using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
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

    private static CombatManager Combat => CombatManager.Instance;
    private static ActionQueueSynchronizer Sync => RunManager.Instance.ActionQueueSynchronizer;
    internal static void StateChanged(CombatState _)
    {
        // The game coalesces hand, cost, energy, power and creature changes.
        // A player waiting for teammates doesn't have to rebuild a hand every frame.
        foreach (var turn in Turns.Values) turn.Recheck = true;
    }

    // The client sends a request, then receives a different GameAction from the
    // host. The native queue raises this even for a play it immediately cancels.
    internal static void Enqueued(GameAction action)
    {
        if (action is not (PlayCardAction or UsePotionAction or DiscardPotionGameAction { WasEnqueuedInCombat:true } or EndPlayerTurnAction or UndoEndPlayerTurnAction)) return;
        if (!LocalPlayers.IsSeat(action.OwnerId)) return;
        if (RunManager.Instance.DebugOnlyGetState()?.GetPlayer(action.OwnerId) is { } player &&
            Turns.TryGetValue(player, out var turn) && turn.Current) turn.Accept(action);
    }

    public static void HandOff(Player player)
    {
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        if (Turns.TryGetValue(player, out var turn)) turn.Pause();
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


    internal static void Ended(Player player,bool canBackOut)
    {
        Crew.TeamActed(player,canBackOut ? "结束了回合" : "结束了回合（不可撤回）");
        if (!Turns.TryGetValue(player, out var turn) || !turn.Current || turn.Finished) return;
        turn.ConfirmEnd();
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
        public bool Finished, Counted, Recheck;
        public int Actions => executed.Count;
        private GameAction? pending;
        private readonly HashSet<GameAction> manual = [];
        private (AbstractModel Item, string Name, int Target)? dispatched;
        private RequestEnqueueActionMessage? sent;
        private bool Ending => pending is EndPlayerTurnAction || sent?.action is NetEndPlayerTurnAction;
        private Option[] options = [];
        private Option[]? atEnd;
        private long lastPlay;
        private Crew.Batch<(int Index, int Target)>? plan;
        private Dictionary<int, CardModel[]> picks = [];
        private Option[] snapshot = [];
        private readonly List<string> executed = [];

        internal static string Name(AbstractModel item)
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
            if (plan.Steps.Count == 0) return done+"本批结束后 "+plan.Answer.Next;
            var remaining=plan.Steps.Select(m => $"{options[m.Index].Label}(target={m.Target})");
            return done+"待执行「"+string.Join(" → ",remaining)+"」，随后 "+plan.Answer.Next+"。";
        }

        public Option[] Options() => Capture(player);

        public void ConfirmEnd()
        {
            Finished=true;
            if (Ending && plan?.Answer.Next=="end_turn") plan.Answer.Complete(Slot);
            plan=null;
        }

        private bool Decide(bool ended=false)
        {
            static bool Undo(JsonElement action)=>action.ValueKind==JsonValueKind.Object &&
                action.TryGetProperty("undoEnd",out var undo) && undo.ValueKind==JsonValueKind.True;
            static bool Idle(JsonElement action)=>action.ValueKind==JsonValueKind.Object && !Undo(action) &&
                action.TryGetProperty("plays",out var plays) && plays.ValueKind==JsonValueKind.Array && plays.GetArrayLength()==0;
            if (!Crew.Decide(Slot,this,"combat",Request,["end_turn","observe"],out var answer,plan!=null || ended,Idle)) return false;
            var moves=Parse(answer.Action,snapshot);
            if (moves==null || Undo(answer.Action)!=ended || moves.Count==0 && !ended && answer.Next!="end_turn")
            {
                Fail(ended ? "已经结束。继续出牌需要 undoEnd=true，维持结束用 keep。" : "战斗计划无效，observe 需要先行动");
                return false;
            }
            options=snapshot;
            picks=ParsePicks(answer.Action,snapshot,moves);
            plan=new(moves,answer);
            answer.Accept(Slot);
            Crew.Status(Slot,"计划就绪");
            if (ended) Dispatch(new UndoEndPlayerTurnAction(player,Number));
            return true;
        }

        private void Fail(string reason)
        {
            plan=null;
            picks=[];
            ChoiceBots.ClearPreselect(player);
            Crew.Fail(Slot, reason);
        }

        public void Cancel()
        {
            ChoiceBots.ClearPreselect(player);
            Crew.CancelDecision(Slot, this);
        }

        public void Pause()
        {
            plan = null;
            picks = [];
            atEnd = null;
            ChoiceBots.ClearPreselect(player);
        }

        private string Request()
        {
            snapshot=Options();
            return Prompt+(Combat.IsPlayerReadyToEndTurn(player)
                ? "已结束，可撤回。undoEnd=true 时先撤回再按 plays 执行。空 plays + keep 保持结束。\n"
                : "尚未结束，undoEnd=false。\n")+Reply()+"\n"+Describe(player,snapshot);
        }

        // New resources allow the player to reconsider, but the player owns Undo.
        private void CheckSupport()
        {
            if (!Combat.CanUnEndTurn(player) || Combat.AllPlayersReadyToEndTurn()) return;
            if (!Crew.Revisit(Slot,this))
            {
                if (atEnd==null || !Recheck) return;
                Recheck=false;
                var live=Options();
                var before=atEnd;
                atEnd=live;
                if (!live.Any(o => o.NewOpportunity(before))) return;
            }
            Decide(ended:true);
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
                if (completed is UndoEndPlayerTurnAction && Combat.IsPlayerReadyToEndTurn(player))
                {
                    Fail("撤回结束未生效，本批未执行");
                    return;
                }
                if (completed.Exception != null)
                {
                    Fail("游戏执行战斗动作失败");
                    return;
                }
                if (completed.State == GameActionState.Canceled ||
                    completed is PlayCardAction or UsePotionAction or DiscardPotionGameAction && !Executed(completed))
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
                Finished=false;
                atEnd=null;
                Crew.Record(Slot,$"turn={Number} resumed");
            }
            if (plan is { Steps.Count:0 } && plan.Answer.Next!="end_turn")
            {
                plan.Answer.Complete(Slot);
                plan=null;
            }
            if ((plan==null || Crew.Revisit(Slot,this)) && !Decide()) return;
            if (plan==null) return;
            var config = Crew.Config(Slot);
            var first = lastPlay == 0;
            var wait = first ? config.StartDelayMs : config.PlayDelayMs;
            if (Environment.TickCount64 - (first ? Started : lastPlay) < wait &&
                !Pacing.HumansDone(RunManager.Instance.DebugOnlyGetState())) return;
            if (!plan.Steps.TryDequeue(out var move))
            {
                dispatched = null;
                atEnd = Options();
                Recheck = true;
                Dispatch(new EndPlayerTurnAction(player, Number));
                return;
            }
            var selected=options[move.Index];
            var item=selected.Item;
            if (selected.Resolve(player,move.Target,out var actualItem) is not {} action)
            {
                ChoiceBots.ClearPreselect(player);
                Crew.Record(Slot,$"未执行 {item.Id.Entry}，牌、药水、资源或目标已变化。剩余操作已撤销。");
                plan = null;
                picks = [];
                return;
            }
            if (selected.Generator==null && selected.DiscardSlot<0 && actualItem is CardModel playedCard &&
                picks.TryGetValue(move.Index,out var chosenCards))
                ChoiceBots.Preselect(player,playedCard,chosenCards);
            else ChoiceBots.ClearPreselect(player);
            lastPlay = Environment.TickCount64;
            var name = selected.Generator!=null ? Name(actualItem) : selected.Label;
            dispatched = (actualItem, name, move.Target);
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
            Cancel();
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
            action is PlayCardAction { PlayerChoiceContext: not null } or UsePotionAction { PlayerChoiceContext: not null } or DiscardPotionGameAction;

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
                outcome = card ? "played" : action is DiscardPotionGameAction ? "discarded" : "used";
            }
            Crew.Record(Slot, $"turn={Number} {outcome} {(card ? "card" : "potion")}={move.Item.Id.Entry} target={move.Target}");
        }
    }

    private const string Prompt = "combat actions: plays=[[index,targetCombatId],...] in play order. " +
        "Indexes are unique. Each target belongs to its index's targets (-1 = untargeted/self). " +
        "Generated options (generated-after #k) may be queued in plays after #k in the same batch. " +
        "For [hand-choice] cards, picks=[[cardIndex,chosenHandIndex,...],...] optionally preselects the hand card(s) to discard/upgrade/exhaust/copy without an extra round-trip (otherwise use picks=[]). " +
        "end_turn ends after plays (any mid-play choice pauses before end_turn, and new opportunities still reopen undoEnd). Empty plays + end_turn passes.\n";

    internal static Queue<(int Index, int Target)>? Parse(JsonElement answer, Option[] options)
    {
        try
        {
            if (answer.ValueKind != JsonValueKind.Object ||
                answer.EnumerateObject().Count(x => x.NameEquals("plays")) != 1 ||
                answer.TryGetProperty("picks", out var rawPicks) && rawPicks.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null) ||
                !answer.TryGetProperty("plays", out var moves) || moves.ValueKind != JsonValueKind.Array || moves.GetArrayLength() > options.Length) return null;
            Queue<(int Index, int Target)> plan = new();
            foreach (var pair in moves.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 || !pair[0].TryGetInt32(out var index) ||
                    index < 0 || index >= options.Length ||
                    plan.Any(x => x.Index == index || options[index].Generator == null && options[index].Item != null && options[x.Index].Generator == null && ReferenceEquals(options[x.Index].Item, options[index].Item)) ||
                    !pair[1].TryGetInt32(out var target)) return null;
                if (options[index].Generator is { } gen)
                {
                    int genStep = plan.Select((m, pos) => (m, pos))
                        .Where(x => options[x.m.Index].Generator == null && ReferenceEquals(options[x.m.Index].Item, gen))
                        .Select(x => x.pos).DefaultIfEmpty(-1).First();
                    if (genStep < 0) return null;
                    if (options[index].Item is MegaCrit.Sts2.Core.Models.Cards.SovereignBlade)
                    {
                        bool recall = gen is MegaCrit.Sts2.Core.Models.Cards.SummonForth;
                        bool conflictingBlade = plan.Select((m, pos) => (Opt: options[m.Index], pos))
                            .Any(x => x.Opt.DiscardSlot < 0 && x.Opt.Item is MegaCrit.Sts2.Core.Models.Cards.SovereignBlade &&
                                (!recall || x.pos > genStep));
                        if (conflictingBlade) return null;
                    }
                }
                else if (options[index].DiscardSlot < 0 && options[index].Item is MegaCrit.Sts2.Core.Models.Cards.SovereignBlade)
                {
                    // An in-hand SovereignBlade cannot also be consumed after a SummonForth whose virtual recall was already queued.
                    int lastRecall = plan.Select((m, pos) => (Opt: options[m.Index], pos))
                        .Where(x => x.Opt.Generator == null && x.Opt.Item is MegaCrit.Sts2.Core.Models.Cards.SummonForth)
                        .Select(x => x.pos).DefaultIfEmpty(-1).Last();
                    if (lastRecall >= 0 && plan.Select((m, pos) => (Opt: options[m.Index], pos))
                        .Any(x => x.pos > lastRecall && x.Opt.Generator != null && x.Opt.Item is MegaCrit.Sts2.Core.Models.Cards.SovereignBlade))
                        return null;
                }
                // A prior move might supply the energy needed by a later card.
                if (plan.Count == 0 ? !options[index].TryTarget(target, out _) : !options[index].Targets.ContainsKey(target))
                    return null;
                plan.Enqueue((index, target));
            }
            return plan;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    internal static Dictionary<int, CardModel[]> ParsePicks(JsonElement answer, Option[] options, IEnumerable<(int Index, int Target)> moves)
    {
        Dictionary<int, CardModel[]> result = [];
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("picks", out var raw) ||
            raw.ValueKind != JsonValueKind.Array) return result;
        var ordered = moves.Select(m => m.Index).ToList();
        foreach (var entry in raw.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 1 || !entry[0].TryGetInt32(out int src)) continue;
            int stepPos = ordered.IndexOf(src);
            if (stepPos < 0 || src < 0 || src >= options.Length || result.ContainsKey(src) ||
                options[src].Generator != null || options[src].DiscardSlot >= 0 || options[src].Item is not CardModel) continue;
            var prior = ordered.Take(stepPos).ToHashSet();
            var cards = new List<CardModel>(entry.GetArrayLength() - 1);
            bool ok = true;
            for (int i = 1; i < entry.GetArrayLength(); i++)
            {
                if (!entry[i].TryGetInt32(out int pick) || pick < 0 || pick >= options.Length || pick == src ||
                    prior.Contains(pick) || options[pick].Generator != null || options[pick].DiscardSlot >= 0 ||
                    options[pick].Item is not CardModel card || cards.Any(c => ReferenceEquals(c, card)))
                {
                    ok = false;
                    break;
                }
                cards.Add(card);
            }
            if (ok) result[src] = cards.ToArray();
        }
        return result;
    }

    private static bool Usable(PotionModel p) => p.Usage is PotionUsage.AnyTime or PotionUsage.CombatOnly &&
        p.Owner.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked && !p.IsQueued && p.PassesCustomUsabilityCheck;

    internal sealed record Option(AbstractModel Item, Dictionary<int, Creature?> Targets, bool Playable,
        int Cost = 0, int StarCost = 0, int Energy = 0, int Stars = 0, int DiscardSlot = -1,
        CardModel? Generator = null, int GeneratorIndex = -1, HashSet<CardModel>? PreExistingHand = null)
    {
        public string Label => Generator != null ? Turn.Name(Item) : (DiscardSlot>=0 ? "丢弃" : "")+Turn.Name(Item);
        public bool TryTarget(int id, out Creature? target) => Targets.TryGetValue(id, out target) && Playable;

        // Recheck only the selected object against the game, after preceding
        // effects have settled. A replacement in the same slot is never equivalent.
        public GameAction? Resolve(Player player,int id) => Resolve(player,id,out _);

        public GameAction? Resolve(Player player,int id,out AbstractModel actual)
        {
            actual = Item;
            if (!Targets.TryGetValue(id,out var target)) return null;
            if (Generator != null)
            {
                bool allowRecalledFromInitialHand = Generator is MegaCrit.Sts2.Core.Models.Cards.SummonForth;
                var created = player.PlayerCombatState?.Hand.Cards.FirstOrDefault(c =>
                    c.Id == Item.Id &&
                    (allowRecalledFromInitialHand || PreExistingHand?.Contains(c) != true) &&
                    CombatBots.Targets(player,c).Any(t=>t.Id==id && t.Target==target) &&
                    c.CanPlayTargeting(target));
                if (created == null) return null;
                if (!allowRecalledFromInitialHand) PreExistingHand?.Add(created);
                actual = created;
                return new PlayCardAction(created, target);
            }
            if (DiscardSlot>=0)
                return player.CanUseOrRemovePotions && Item is PotionModel {IsQueued:false} p &&
                    p.Owner==player && player.PotionSlots.ElementAtOrDefault(DiscardSlot)==p
                    ? new DiscardPotionGameAction(player,(uint)DiscardSlot,true) : null;
            if (!CombatBots.Targets(player,Item).Any(t=>t.Id==id && t.Target==target)) return null;
            return Item switch {
                CardModel c when player.PlayerCombatState!.Hand.Cards.Contains(c) && c.CanPlayTargeting(target)
                    => new PlayCardAction(c,target),
                PotionModel bottle when player.Potions.Contains(bottle) && Usable(bottle)
                    => new UsePotionAction(bottle,target,true),
                _=>null
            };
        }

        // CardModel is mutable, so compare against the actual values at decision time.
        public bool NewOpportunity(Option[] previous)
        {
            if (Generator != null || !Playable || Targets.Count == 0 || DiscardSlot>=0) return false;
            var old = previous.FirstOrDefault(o => ReferenceEquals(o.Item, Item) && o.DiscardSlot==DiscardSlot);
            return old == null || !old.Playable || Targets.Keys.Any(id => !old.Targets.ContainsKey(id)) ||
                Cost < old.Cost || StarCost < old.StarCost ||
                Energy > old.Energy && Cost > 0 || Stars > old.Stars && StarCost > 0;
        }
    }

    private static bool IsForgeCard(CardModel card) => card is
        MegaCrit.Sts2.Core.Models.Cards.RefineBlade or
        MegaCrit.Sts2.Core.Models.Cards.WroughtInWar or
        MegaCrit.Sts2.Core.Models.Cards.SpoilsOfBattle or
        MegaCrit.Sts2.Core.Models.Cards.Bulwark or
        MegaCrit.Sts2.Core.Models.Cards.SeekingEdge or
        MegaCrit.Sts2.Core.Models.Cards.BigBang or
        MegaCrit.Sts2.Core.Models.Cards.Conqueror or
        MegaCrit.Sts2.Core.Models.Cards.BeatIntoShape or
        MegaCrit.Sts2.Core.Models.Cards.SummonForth or
        MegaCrit.Sts2.Core.Models.Cards.TheSmith;

    private static (int Count, bool AllEnemies) GeneratedShivs(Player player, CardModel card)
    {
        bool aoe = player.Creature.Powers.Any(p => p.Id.Entry == "FAN_OF_KNIVES") || card is MegaCrit.Sts2.Core.Models.Cards.FanOfKnives;
        int count = card switch
        {
            MegaCrit.Sts2.Core.Models.Cards.BladeDance or
            MegaCrit.Sts2.Core.Models.Cards.CloakAndDagger or
            MegaCrit.Sts2.Core.Models.Cards.BladeOfInk or
            MegaCrit.Sts2.Core.Models.Cards.UpMySleeve
                => card.DynamicVars.Cards.IntValue,
            MegaCrit.Sts2.Core.Models.Cards.LeadingStrike or
            MegaCrit.Sts2.Core.Models.Cards.HiddenDaggers or
            MegaCrit.Sts2.Core.Models.Cards.FanOfKnives
                => card.DynamicVars["Shivs"].IntValue,
            _ => 0
        };
        return (Math.Clamp(count, 0, 10), aoe);
    }

    private static bool CanPrepickHand(CardModel card) => card is
        MegaCrit.Sts2.Core.Models.Cards.Survivor or
        MegaCrit.Sts2.Core.Models.Cards.HiddenDaggers or
        MegaCrit.Sts2.Core.Models.Cards.Purity or
        MegaCrit.Sts2.Core.Models.Cards.Armaments or
        MegaCrit.Sts2.Core.Models.Cards.DualWield or
        MegaCrit.Sts2.Core.Models.Cards.Nightmare or
        MegaCrit.Sts2.Core.Models.Cards.HandTrick or
        MegaCrit.Sts2.Core.Models.Cards.HeirloomHammer or
        MegaCrit.Sts2.Core.Models.Cards.SculptingStrike or
        MegaCrit.Sts2.Core.Models.Cards.Brand or
        MegaCrit.Sts2.Core.Models.Cards.Begone or
        MegaCrit.Sts2.Core.Models.Cards.Florescence or
        MegaCrit.Sts2.Core.Models.Cards.Guards or
        MegaCrit.Sts2.Core.Models.Cards.Scavenge or
        MegaCrit.Sts2.Core.Models.Cards.Snap or
        MegaCrit.Sts2.Core.Models.Cards.ThinkingAhead or
        MegaCrit.Sts2.Core.Models.Cards.Transfigure ||
        card is MegaCrit.Sts2.Core.Models.Cards.TrueGrit && card.IsUpgraded;

    private static Option[] Capture(Player player)
    {
        if (player.PlayerCombatState is not { } state || player.Creature.CombatState is not { } combat) return [];
        List<Option> options = [];
        List<(CardModel Proto, CardModel Generator, int OptionIndex, int Count, bool AllEnemies, int Cost)> generators = [];
        var existingHand = new HashSet<CardModel>(state.Hand.Cards, ReferenceEqualityComparer.Instance);
        var existingBlades = state.AllCards.OfType<MegaCrit.Sts2.Core.Models.Cards.SovereignBlade>().ToList();
        bool hasActiveBlade = existingBlades.Any(b => !b.IsDupe && b.Pile?.Type != PileType.Exhaust);
        bool hasSeekingEdge = player.Creature.Powers.Any(p => p.Id.Entry == "SEEKING_EDGE");
        CardModel? shivProto = null, bladeProto = null;
        foreach (AbstractModel item in state.Hand.Cards.Cast<AbstractModel>().Concat(player.Potions))
        {
            try
            {
                if (item is PotionModel potion && !Usable(potion)) continue;
                var targets = Targets(player, item).ToDictionary(t => t.Id, t => t.Target);
                int idx = options.Count;
                options.Add(item is CardModel card ? new Option(item, targets, card.CanPlay(),
                    card.EnergyCost.GetAmountToSpend(), card.GetStarCostWithModifiers(), state.Energy, state.Stars)
                    : new Option(item, targets, true));
                if (item is CardModel genCard)
                {
                    var (shivCount, shivAoe) = GeneratedShivs(player, genCard);
                    if (shivCount > 0)
                    {
                        shivProto ??= ModelDb.Card<MegaCrit.Sts2.Core.Models.Cards.Shiv>();
                        generators.Add((shivProto, genCard, idx, shivCount, shivAoe, 0));
                    }
                    if (genCard is MegaCrit.Sts2.Core.Models.Cards.SummonForth || !hasActiveBlade && IsForgeCard(genCard))
                    {
                        var knownBlade = existingBlades.FirstOrDefault();
                        var proto = (CardModel?)knownBlade ?? (bladeProto ??= ModelDb.Card<MegaCrit.Sts2.Core.Models.Cards.SovereignBlade>());
                        int bladeCost = knownBlade != null ? knownBlade.EnergyCost.GetAmountToSpend() : 2;
                        bool bladeAoe = hasSeekingEdge || genCard is MegaCrit.Sts2.Core.Models.Cards.SeekingEdge;
                        generators.Add((proto, genCard, idx, 1, bladeAoe, bladeCost));
                    }
                }
            }
            catch (Exception ex) { SpireCrewMod.Warn("读取战斗选项 " + item.Id.Entry, ex); }
        }
        if (player.CanUseOrRemovePotions)
            for (int i=0;i<Math.Min(player.PotionSlots.Count,16);i++)
                if (player.PotionSlots[i] is { IsQueued:false } potion && potion.Owner==player)
                    options.Add(new(potion,new(){[-1]=null},true,DiscardSlot:i));
        if (generators.Count > 0)
        {
            try
            {
                var enemyTargets = combat.HittableEnemies
                    .Where(e => e.CombatId.HasValue && Hook.ShouldAllowTargeting(combat, e, out _))
                    .ToDictionary(e => (int)e.CombatId!.Value, e => (Creature?)e);
                foreach (var (proto, genCard, genIdx, count, aoe, genCost) in generators)
                {
                    var genTargets = aoe ? new Dictionary<int, Creature?> { [-1] = null } : enemyTargets;
                    if (genTargets.Count == 0) continue;
                    for (int n = 0; n < count; n++)
                        options.Add(new(proto, genTargets, false, Cost: genCost, Generator: genCard, GeneratorIndex: genIdx, PreExistingHand: existingHand));
                }
            }
            catch (Exception ex) { SpireCrewMod.Warn("生成衍生战斗选项", ex); }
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

    public static string Describe(Player player) => Describe(player, Capture(player));

    private static void DescribeAlly(StringBuilder b, Player ally)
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
                b.Append($"{card.Id.Entry}{(card.IsUpgraded ? "+" : "")} cost={cost} stars={stars}");
                if (!card.CanPlay()) b.Append(" currently-unplayable");
                b.Append($" {Text(() => card.GetDescriptionForPile(PileType.Hand))} | ");
            }
            catch (Exception ex) { SpireCrewMod.Warn("读取队友牌 " + card.Id.Entry, ex); }
        }
        b.Append(']');
    }

    private static string Describe(Player player, Option[] options)
    {
        if (player.PlayerCombatState is not { } state || player.Creature.CombatState is not { } combat) return "";
        var b = new StringBuilder($"Turn={state.TurnNumber} energy={state.Energy} stars={state.Stars} draw={state.DrawPile.Cards.Count} discard={state.DiscardPile.Cards.Count}");
        if (state.OrbQueue.Capacity > 0) b.Append($" orbs={string.Join(',', state.OrbQueue.Orbs.Select(x => x.Id.Entry))}/{state.OrbQueue.Capacity}");
        if (state.Arrows.Count > 0) b.Append($" arrows={state.AvailableArrowCount}");
        bool viewHands = Crew.Config(LocalPlayers.Slot(player.NetId)).ViewHands;
        foreach (var c in combat.Creatures.Where(c => c.IsAlive))
        {
            var role = c == player.Creature ? "self" : c.IsEnemy ? "enemy" : c.IsPet ? "pet" : "ally";
            b.Append($"\n{role}={c.CombatId} {c.ModelId.Entry}");
            if (c.Player is {} owner) b.Append($" player={Crew.PlayerName(owner)}");
            if (c.IsEnemy && MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance?.GetCreatureNode(c) is {} node)
                b.Append($" screenX={(int)node.GlobalPosition.X}");
            if (c != player.Creature) b.Append($" {c.CurrentHp}/{c.MaxHp}");
            b.Append($" block={c.Block}");
            if (c.Powers.Count > 0) b.Append(' ').AppendJoin(',', c.Powers.Where(p=>p.IsVisible).Select(p => $"{p.Id.Entry}:{p.Amount}"));
            if (c != player.Creature && c.IsPlayer && c.Player is { } ally)
            {
                b.Append($" ready={Combat.IsPlayerReadyToEndTurn(ally)}");
                if (viewHands) DescribeAlly(b,ally);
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
            if (option.Generator != null)
            {
                var genTargetType = ids == "-1" ? TargetType.AllEnemies : TargetType.AnyEnemy;
                var genCard = (CardModel)option.Item;
                string note = genCard is MegaCrit.Sts2.Core.Models.Cards.SovereignBlade
                    ? $"Forged/recalled Sovereign Blade (single blade; requires {option.Cost} energy when played), playable in plays after #{option.GeneratorIndex}."
                    : $"Generated {genCard.Id.Entry}, playable in plays after #{option.GeneratorIndex}.";
                b.Append($"\n{i} {genCard.Id.Entry}{(genCard.IsUpgraded ? "+" : "")} (generated-after #{option.GeneratorIndex} {option.Generator.Id.Entry}) cost={option.Cost} currently-unplayable {genTargetType} targets={ids} {note}");
                continue;
            }
            if (option.Item is PotionModel p)
            {
                if (option.DiscardSlot>=0)
                {
                    b.Append($"\n{i} DISCARD POTION {p.Id.Entry} slot={option.DiscardSlot} targets=-1");
                    continue;
                }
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
            if (CanPrepickHand(c)) b.Append(" [hand-choice]");
        }
        return b.ToString();
    }
}
