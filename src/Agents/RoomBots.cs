using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereItems;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// A bot acts as a remote peer. Game actions must go through RequestEnqueueActionMessage
// because the host's RequestEnqueue would broadcast the host's ID as the action owner.
[HarmonyPatch]
internal static class RoomBots
{
    private static RunManager Game => RunManager.Instance;
    private static RunLocation Location => Game.RunLocationTargetedBuffer.CurrentLocation;
    private static readonly Dictionary<Player, Seat> Seats = new();

    // GetVote/GetPlayerVote include the local click prediction. Only follow
    // votes already applied by the native action queue, including an explicit skip.
    private static readonly AccessTools.FieldRef<MapSelectionSynchronizer,List<MapVote?>> MapVotes =
        AccessTools.FieldRefAccess<MapSelectionSynchronizer,List<MapVote?>>("_votes");
    private static readonly AccessTools.FieldRef<TreasureRoomRelicSynchronizer,List<TreasureRoomRelicSynchronizer.PlayerVote>> RelicVotes =
        AccessTools.FieldRefAccess<TreasureRoomRelicSynchronizer,List<TreasureRoomRelicSynchronizer.PlayerVote>>("_votes");

    private static readonly AccessTools.FieldRef<MapSelectionSynchronizer,bool> MapClosed=
        AccessTools.FieldRefAccess<MapSelectionSynchronizer,bool>("_votingClosed");
    private static readonly AccessTools.FieldRef<EventSynchronizer,uint> EventPage=
        AccessTools.FieldRefAccess<EventSynchronizer,uint>("_pageIndex");
    private static readonly AccessTools.FieldRef<TreasureRoomRelicSynchronizer,int> ChestRound=
        AccessTools.FieldRefAccess<TreasureRoomRelicSynchronizer,int>("_currentRound");
    private static readonly AccessTools.FieldRef<ActChangeSynchronizer,List<bool>> ActReady=
        AccessTools.FieldRefAccess<ActChangeSynchronizer,List<bool>>("_readyPlayers");

    // The last ready action clears the list synchronously, before the room changes.
    private static readonly AccessTools.FieldRef<ActChangeSynchronizer,int> TransitionFrom=
        AccessTools.FieldRefAccess<ActChangeSynchronizer,int>("_lastTransitioningActIndex");

    internal static bool IsReady(Player player,int act)
    {
        var sync=Game.ActChangeSynchronizer;
        return TransitionFrom(sync)==act || ActReady(sync)[player.RunState.GetPlayerSlotIndex(player)];
    }

    internal static MapPoint? ConfirmedDestination(Player player)
    {
        var sync = Game.MapSelectionSynchronizer;
        var votes = MapVotes(sync);
        int slot = player.RunState.GetPlayerSlotIndex(player);
        return (uint)slot < votes.Count && votes[slot] is { } vote && vote.mapGenerationCount == sync.MapGenerationCount
            ? player.RunState.Map.GetPoint(vote.coord) : null;
    }

    // Compare confirmed votes, not UI predictions. A duplicate vote is not a change.
    [HarmonyPrefix,HarmonyPatch(typeof(MapSelectionSynchronizer),nameof(MapSelectionSynchronizer.PlayerVotedForMapCoord))]
    private static void BeforeMap(Player player,out MapPoint? __state)=>__state=ConfirmedDestination(player);

    [HarmonyPostfix,HarmonyPatch(typeof(MapSelectionSynchronizer),nameof(MapSelectionSynchronizer.PlayerVotedForMapCoord))]
    private static void Voted(Player player,MapVote? destination,MapPoint? __state)
    {
        var actual=ConfirmedDestination(player);
        if (actual!=__state) Crew.TeamActed(player,actual==null ? "地图撤票" :
            $"地图投票 {actual.coord.row}行{actual.coord.col+1}列 {actual.PointType}");
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        int slot=LocalPlayers.Slot(player.NetId);
        if (destination.HasValue ? actual?.coord.Equals(destination.Value.coord)!=true : actual!=null) return;
        string message=actual==null ? "地图已撤票" : $"地图投票 · 第 {actual.coord.col+1} 列";
        Crew.Record(slot,message);
        Crew.Status(slot,message);
    }

    private static int RelicVote(TreasureRoomRelicSynchronizer sync,Player player)
    {
        var votes=RelicVotes(sync);
        int i=player.RunState.GetPlayerSlotIndex(player);
        return (uint)i<votes.Count && votes[i].voteReceived ? votes[i].index ?? -1 : -2;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(TreasureRoomRelicSynchronizer),"OnPicked")]
    private static void BeforeChest(TreasureRoomRelicSynchronizer __instance,Player player,out int __state)=>
        __state=RelicVote(__instance,player);

    [HarmonyPostfix,HarmonyPatch(typeof(TreasureRoomRelicSynchronizer),"OnPicked")]
    private static void AfterChest(TreasureRoomRelicSynchronizer __instance,Player player,int __state)
    {
        int vote=RelicVote(__instance,player);
        if (vote!=__state && vote!=-2)
            Crew.TeamActed(player,vote<0 ? "宝箱放弃" : $"宝箱投票 遗物 {vote}");
    }

    internal static int Majority(IEnumerable<(int Index,bool Owner)> votes)
    {
        int owner=-1;
        var counts=new Dictionary<int,int>();
        foreach (var (vote,isOwner) in votes)
        {
            if (vote<0) return -1;
            if (isOwner) owner=vote;
            counts[vote]=counts.GetValueOrDefault(vote)+1;
        }
        if (counts.Count==0) return -1;
        var best=counts.MaxBy(p=>p.Value);
        return counts.GetValueOrDefault(owner)==best.Value ? owner : best.Key;
    }

    static RoomBots() => SeatActions.TimedOut += TimedOut;

    private static Seat For(Player player)
    {
        if (!Seats.TryGetValue(player, out var seat)) Seats[player] = seat = new Seat(player);
        return seat;
    }

    public static void Reset()
    {
        Seats.Clear();
        RoomControl.Reset();
    }

    private static void TimedOut(ulong id, Type type)
    {
        if (Game.DebugOnlyGetState()?.GetPlayer(id) is not {} p || !Seats.TryGetValue(p, out var seat)) return;
        seat.ClearPlan();
        if (type == typeof(TreasureChestOpenedMessage)) seat.Visit.Opened = false;
        RoomControl.Timeout(id, type);
    }

    internal static void Handoff(Player player)
    {
        if (Seats.TryGetValue(player, out var seat)) seat.ClearPlan();
    }

    internal static bool ChestOpened(Player player) => For(player).Visit.Opened;

    internal static void OpenChest(Player player)
    {
        if (!Ours(player) || player.RunState.CurrentRoom is not TreasureRoom || ChestOpened(player)) return;
        For(player).Visit.Opened = true;
        LocalPlayers.SendAs(player.NetId, new TreasureChestOpenedMessage { Location = Location });
    }

    internal static bool Resolving(Player player) => Seats.TryGetValue(player, out var seat) &&
        (seat.Effect is { IsCompleted: false } || seat.Rewards.TryPeek(out var offer) && offer.Taking is { IsCompleted: false });

    internal static RewardsSet? CurrentRewards(Player player)
    {
        if (!Seats.TryGetValue(player, out var seat)) return null;
        return seat.Rewards.FirstOrDefault(o => !o.Done.IsCompleted)?.Set ?? seat.Visit.Terminal;
    }

    internal static bool TakingReward(Player player) => Seats.TryGetValue(player, out var seat) &&
        seat.Rewards.TryPeek(out var offer) && offer.Taking is { IsCompleted: false };

    internal static bool Moving(Player player) => For(player).Movement is
        { State: not (GameActionState.Finished or GameActionState.Canceled) };

    // Crystal Sphere transmits the final rewards, but not individual clicks.
    // Changing machines halfway through would replay a different board.
    internal static bool LocalMinigame(Player player) =>
        Seats.TryGetValue(player, out var seat) && seat.Sphere != null;

    [HarmonyPostfix, HarmonyPatch(typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.BeforeLocalMerchantExited))]
    private static void LeaveShop()
    {
        // BeforeExit is when the native merchant promises that no purchases
        // can follow. Until then, a human can still take over and withdraw a vote.
        if (Game.DebugOnlyGetState() is not {} run) return;
        foreach (var player in run.Players.Where(Ours))
            LocalPlayers.SendAs(player.NetId, new ExitingMerchantRoomMessage { Location = Location });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.BeforeLocalRestSiteExited))]
    private static void LeaveRest()
    {
        if (Game.DebugOnlyGetState() is not {} run) return;
        foreach (var player in run.Players.Where(Ours))
            if (Game.RestSiteSynchronizer.GetOptionsForPlayer(player).Count > 0)
                LocalPlayers.SendAs(player.NetId, new RestSiteSkippedMessage { Location = Location });
    }

    internal static void Enqueued(GameAction action)
    {
        if (action is not (DiscardPotionGameAction { WasEnqueuedInCombat:false } or UsePotionAction { WasEnqueuedInCombat:false } or VoteForMapCoordAction or VoteToMoveToNextActAction or PickRelicAction)
            || Game.DebugOnlyGetState()?.GetPlayer(action.OwnerId) is not {} player || !LocalPlayers.IsSeat(player.NetId)) return;
        var seat = For(player);
        if (action is DiscardPotionGameAction or UsePotionAction) seat.BottleAction = action;
        else seat.Movement = action;
    }

    public static void Tick(Player player)
    {
        if (!Ours(player)) return;
        var seat = For(player);
        if (Manual.Controls(player.NetId))
        {
            RoomControl.Tick(player, seat.Sphere?.Game);
            if (seat.Sphere is { Game.IsFinished: true } done && seat.Effect is not { IsCompleted: false } &&
                !SeatActions.Busy(player.NetId))
                seat.RevealSphere(done);
            return;
        }
        if (Crew.Paused(seat.Slot)) return;
        // A client does not apply its own selection until the host broadcasts
        // it. Don't buy again or skip a reward while the previous choice travels.
        if (!SeatActions.Busy(player.NetId) && !Moving(player)) seat.Step();
    }

    // Track native tasks on every peer so a new controller can resume a pending
    // reward or choice. Only the current driver may send the next action.
    private static bool Ours(Player player) => SeatControl.Drives(LocalPlayers.Slot(player.NetId));

    [HarmonyPostfix, HarmonyPatch(typeof(EventSynchronizer), "ChooseOrFinish")]
    private static void EventStarted(EventModel eventModel, Task __result)
    {
        if (eventModel.Owner is { } player && LocalPlayers.IsSeat(player.NetId)) For(player).Effect = __result;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RestSiteSynchronizer), "ChooseOption")]
    private static void RestStarted(Player player, Task<bool> __result)
    {
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        var seat = For(player);
        seat.Effect = __result;
        RoomControl.Received(player, typeof(OptionIndexChosenMessage), __result);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MerchantSynchronizer), "PurchaseEntry")]
    private static void PurchaseStarted(Player player, Task<bool> __result)
    {
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        For(player).Effect = __result;
        RoomControl.Received(player, typeof(MerchantEntryPurchasedMessage), __result);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(OneOffSynchronizer), "DoTreasureRoomRewards")]
    private static void ChestStarted(Player player, Task<int> __result)
    {
        if (!LocalPlayers.IsSeat(player.NetId)) return;
        For(player).Visit.Opened = true;
        For(player).Effect = __result;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static void Offered(RewardsSet set, Task __result)
    {
        if (!LocalPlayers.IsSeat(set.Player.NetId)) return;
        var seat = For(set.Player);
        if (set.Room is CombatRoom) seat.Visit.Terminal = set;
        if (!__result.IsCompleted) seat.Rewards.Push(new Offer(set, __result));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Reward), nameof(Reward.SelectUnsynchronized))]
    private static void Selected(Reward __instance, Task<bool> __result)
    {
        if (!LocalPlayers.IsSeat(__instance.Player.NetId)) return;
        foreach (var offer in For(__instance.Player).Rewards)
        {
            if (!offer.Set.Rewards.Contains(__instance)) continue;
            offer.Taking = __result;
            RoomControl.Received(__instance.Player, typeof(RewardSelectedMessage), __result);
            return;
        }
    }

    // Remote peers never open the sphere UI. Keep the game's grid and reveal
    // logic, then report the actual rewards as the remote participant.
    [HarmonyPostfix, HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.PlayMinigame))]
    private static void SphereStarted(CrystalSphereMinigame __instance)
    {
        if (LocalPlayers.IsSeat(__instance.Owner.NetId)) For(__instance.Owner).Sphere = new Divination(__instance);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(OneOffSynchronizer), "HandleCrystalSphereRewardsMessage")]
    private static void SphereComplete(ulong __1)
    {
        if (LocalPlayers.IsSeat(__1) && Game.DebugOnlyGetState()?.GetPlayer(__1) is {} p)
            For(p).Sphere = null;
    }

    // The last click decrements the counter before revealing every item.
    // Wait for those effects even when a human performed the click.
    [HarmonyPostfix, HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked))]
    private static void SphereClick(CrystalSphereMinigame __instance, Task __result)
    {
        if (Ours(__instance.Owner)) For(__instance.Owner).Effect = __result;
    }

    // This item is applied immediately by the native mini-game. Its local-only
    // notification would otherwise attribute a bot's curse to the human host.
    [HarmonyPrefix, HarmonyPatch(typeof(CrystalSphereCurse), nameof(CrystalSphereCurse.RevealItem))]
    private static bool RevealCurse(Player owner, ref Task __result)
    {
        if (!Ours(owner)) return true;
        LocalPlayers.SendAs(owner.NetId, new RewardObtainedMessage {
            location = Location, rewardType = RewardType.Card, wasSkipped = false,
            cardModel = ModelDb.Card<Doubt>().ToMutable()
        });
        __result = Task.CompletedTask;
        return false;
    }

    private sealed class Offer(RewardsSet set, Task done)
    {
        public readonly RewardsSet Set = set;
        public readonly Task Done = done;
        public Task? Taking;
        public Screen Screen=new("reward");
    }

    private sealed class Divination
    {
        public readonly CrystalSphereMinigame Game;
        public readonly CrystalSphereRewardsMessage Report = new() { Location = Location };
        public Crew.Batch<int[]>? Plan;
        private readonly HashSet<CrystalSphereItem> revealed = new();

        public Divination(CrystalSphereMinigame game)
        {
            Game = game;
            foreach (var item in game.Items)
                item.Revealed += found =>
                {
                    revealed.Add(found);
                    Report.rewards.Add(found.ToSerializable());
                };
        }

        public string Board()
        {
            string Visible(CrystalSphereCell cell)
            {
                if (cell.IsHidden) return "?";
                if (cell.Item == null) return ".";
                return revealed.Contains(cell.Item) ? cell.Item.GetType().Name.Replace("CrystalSphere", "") : "+";
            }
            var size = Game.GridSize;
            return $"水晶球，剩余 {Game.DivinationCount} 次。x=0..{size.X-1} 从左到右，y=0..{size.Y-1} 从上到下。? 未揭开，. 空白，+ 物品局部。\n" +
                string.Join('\n', Enumerable.Range(0, size.Y).Select(y =>
                    string.Join(' ', Enumerable.Range(0, size.X).Select(x => Visible(Game.cells[x,y]))))) +
                "\naction = [[x,y,工具编号],...]，1 为单格，2 为九宫格。每批操作数为 1 至剩余次数。每次操作的中心必须仍未揭开。每批结束后棋盘更新，次数耗尽后结束。";
        }

        public bool Valid(int[][]? clicks)
        {
            if (clicks == null || clicks.Length == 0 || clicks.Length > Game.DivinationCount) return false;
            var opened = new HashSet<(int, int)>();
            foreach (var c in clicks)
            {
                if (c is not [_, _, 1 or 2] || (uint)c[0] >= Game.GridSize.X || (uint)c[1] >= Game.GridSize.Y ||
                    !Game.cells[c[0], c[1]].IsHidden || opened.Contains((c[0], c[1]))) return false;
                int radius = c[2] == 2 ? 1 : 0;
                for (int x = c[0] - radius; x <= c[0] + radius; x++)
                    for (int y = c[1] - radius; y <= c[1] + radius; y++) opened.Add((x, y));
            }
            return true;
        }
    }

    private sealed class Visit(AbstractRoom? room)
    {
        public readonly AbstractRoom? Room=room;
        public bool Opened, LeftShop;
        public RewardsSet? Terminal;
        public Screen? Screen;
    }

    // Bind an index to the object offered in that observation, not the next
    // object occupying the same slot. Only Press enters the native game.
    private sealed record Button(string Label,Action Press,Func<bool>? Valid=null,Func<bool>? Confirmed=null,
        bool EndsBatch=false,bool Ping=false,object? ExclusiveGroup=null);
    private sealed record Menu(string Caption,IEnumerable<Button> Buttons,string? Routes=null);
    private sealed class Screen(string kind,int page=0)
    {
        public readonly string Kind=kind;
        public readonly int Page=page;
        public Button[]? Buttons;
        public string? Routes;
        public Crew.Batch<Button>? Plan;
        public Button? Sent;
    }

    private sealed class Seat(Player player)
    {
        public readonly int Slot=LocalPlayers.Slot(player.NetId);
        public readonly Stack<Offer> Rewards=new();
        public Task? Effect;
        public GameAction? BottleAction,Movement;
        public Divination? Sphere;
        private Visit visit=new(null);
        private ulong pingAt;
        public Visit Visit
        {
            get
            {
                if (!ReferenceEquals(visit.Room,player.RunState.CurrentRoom))
                {
                    Close(visit.Screen);
                    visit=new(player.RunState.CurrentRoom);
                }
                return visit;
            }
        }

        public void ClearPlan()
        {
            Close(visit.Screen);
            visit.Screen=null;
            if (Sphere!=null) Sphere.Plan=null;
            foreach (var offer in Rewards)
            {
                Close(offer.Screen);
                offer.Screen=new("reward");
            }
        }

        // A nested native choice or reward gets its own input. Its parent
        // cannot continue the batch until the native effect has returned.
        public void Step()
        {
            var room=Visit.Room;
            if (BottleAction is { State:not (GameActionState.Finished or GameActionState.Canceled) }) return;
            if (TakeRewards() || Effect is { IsCompleted:false } || ChoiceBots.Busy(player)) return;
            if (visit.Screen!=null) Confirm(visit.Screen);
            if (Game.IsChangingRooms || Game.IsCleaningUp || room is CombatRoom && CombatManager.Instance.IsInProgress) return;
            if (Sphere!=null) { RevealSphere(Sphere); return; }
            if (room!=null && CanProceed(room)) { NextAct(); return; }
            switch (room)
            {
                case EventRoom when Event(): return;
                case RestSiteRoom when Rest(): return;
                case MerchantRoom when !visit.LeftShop: Shop(); return;
                case TreasureRoom when Chest(): return;
            }
            Route();
        }

        private void Confirm(Screen input)
        {
            if (input.Sent is not {} sent || input.Plan is not {} plan) return;
            input.Sent=null;
            if (sent.Confirmed?.Invoke()==false)
            {
                Invalidate(input,"原版未确认 "+sent.Label);
                return;
            }
            Crew.Record(Slot,"已执行 "+sent.Label);
            if (plan.Steps.Count!=0) return;
            input.Plan=null;
            plan.Answer.Complete(Slot);
        }

        private void Invalidate(Screen input,string reason)
        {
            Crew.Record(Slot,reason+"，剩余操作已撤销");
            input.Sent=null;
            input.Plan=null;
            input.Buttons=null;
            Crew.Get(Slot).Review=input;
        }

        private void Close(Screen? input)
        {
            if (input==null) return;
            Crew.CancelDecision(Slot,input);
            if (input.Plan is {Steps.Count:>0}) Crew.Record(Slot,"原版选项已关闭，未提交的步骤已取消");
            input.Plan=null;
        }

        private Screen Open(string kind,int page=0)
        {
            var old=visit.Screen;
            if (old!=null && old.Kind==kind && old.Page==page) return old;
            Close(old);
            return visit.Screen=new(kind,page);
        }

        // All ordinary rooms use this same ordered menu. A submitted vote
        // changes the default need for input, never the player's continuation.
        private void Play(Screen input,Func<Menu> menu,bool submitted=false)
        {
            bool revisit=Crew.Revisit(Slot,input);
            if (submitted && input.Plan==null && !revisit) return;
            if (input.Plan==null || revisit)
            {
                string Prompt()
                {
                    var (caption,local,routes)=menu();
                    input.Routes=routes;
                    input.Buttons=[..local,..Potions()];
                    int space=player.PotionSlots.Count(p=>p==null);
                    var remaining=input.Plan==null ? "" : "\n待执行："+string.Join(" → ",
                        input.Plan.Steps.Select(b=>b.Label).Append(input.Plan.Answer.Next))+"。keep 保留，新计划则替换。";
                    return $"ROOM {input.Kind} slot={Slot} count={input.Buttons.Length}\n{caption} 空药水栏={space}，获得药水时需有空栏。\n"+
                        string.Join('\n',input.Buttons.Select((b,i)=>(b,i)).Where(x=>!x.b.Ping)
                            .Select(x=>$"{x.i} {x.b.Label}"+(x.b.EndsBatch ? " [最后一步]" : "")))+
                        remaining+"\naction=[编号,...] 按序执行。";
                }
                if (!Crew.Decide(Slot,input,input.Kind,Prompt,["submit","observe"],out var answer,submitted || input.Plan!=null)) return;
                var buttons=input.Buttons!;
                input.Buttons=null;
                var picks=Crew.ParseIndexes(answer.Action,1,buttons.Length,buttons.Length);
                if (picks==null) { Crew.Fail(Slot,"请按当前菜单提交有效编号"); return; }
                var steps=picks.Select(i=>buttons[i]).ToArray();
                if (steps.SkipLast(1).Any(step=>step.EndsBatch))
                {
                    Crew.Fail(Slot,"离开当前页面后不能再操作原菜单");
                    return;
                }
                if (steps.Where(s=>s.ExclusiveGroup!=null)
                    .GroupBy(s=>s.ExclusiveGroup!,ReferenceEqualityComparer.Instance).Any(g=>g.Count()>1))
                {
                    Crew.Fail(Slot,"同一组奖励在单次计划中只能选择一项");
                    return;
                }
                input.Plan=new(new(steps),answer);
                answer.Accept(Slot);
            }
            var button=input.Plan.Steps.Peek();
            if (button.Ping && Godot.Time.GetTicksMsec()<pingAt) return;
            if (button.Valid?.Invoke()==false)
            {
                Invalidate(input,"未执行，选项或资源已变化 "+button.Label);
                return;
            }
            input.Sent=input.Plan.Steps.Dequeue();
            try { button.Press(); }
            catch
            {
                Invalidate(input,"发送操作失败 "+button.Label);
                throw;
            }
        }

        public void RevealSphere(Divination sphere)
        {
            var game=sphere.Game;
            if (sphere.Plan is { Steps.Count:0 } done)
            {
                sphere.Plan=null;
                done.Answer.Complete(Slot);
            }
            if (game.IsFinished)
            {
                Crew.CancelDecision(Slot,game);
                LocalPlayers.SendAs(player.NetId,sphere.Report);
                Sphere=null;
                return;
            }
            if (sphere.Plan==null || Crew.Revisit(Slot,game))
            {
                if (!Crew.Decide(Slot,game,"sphere",()=>$"ROOM sphere slot={Slot} count={game.DivinationCount}\n{sphere.Board()}",
                    ["observe"],out var answer,sphere.Plan!=null)) return;
                int[][]? clicks;
                try { clicks=answer.Action.Deserialize<int[][]>(); }
                catch (JsonException) { clicks=null; }
                if (!sphere.Valid(clicks))
                {
                    Crew.Fail(Slot,"水晶球操作的坐标、工具或次数无效");
                    return;
                }
                sphere.Plan=new(new(clicks!),answer);
                answer.Accept(Slot);
            }
            var click=sphere.Plan.Steps.Dequeue();
            if (!sphere.Valid([click])) { sphere.Plan=null; Crew.Record(Slot,"格子已变化，剩余操作已撤销"); return; }
            game.SetTool((CrystalSphereMinigame.CrystalSphereToolType)click[2]);
            Effect=game.CellClicked(game.cells[click[0],click[1]]);
        }

        private void Enqueue(GameAction action) => LocalPlayers.SendAs(player.NetId,
            new RequestEnqueueActionMessage { location=Location,action=action.ToNetAction() });

        private bool Follows(Follow flag)
        {
            if ((Crew.Config(Slot).Follow & flag)==0) return false;
            Close(visit.Screen);
            visit.Screen=null;
            Crew.Status(Slot,"等真人选择");
            return true;
        }

        private int HumanPick(Func<Player,int> vote) => Majority(player.RunState.Players
            .Where(p=>!LocalPlayers.IsSeat(p.NetId))
            .Select(p=>(vote(p),LocalPlayers.BelongsTo(player.NetId,p.NetId))));

        private bool CanProceed(AbstractRoom room)
        {
            var run=player.RunState;
            return ActReady(Game.ActChangeSynchronizer).Contains(true) ||
                visit.Terminal!=null && (room.RoomType==RoomType.Boss || room.IsVictoryRoom)
                && run.CurrentMapPoint==(run.Map.SecondBossMapPoint ?? run.Map.BossMapPoint);
        }

        private void NextAct()
        {
            var act=player.RunState.CurrentActIndex;
            if (IsReady(player,act)) { Close(visit.Screen); return; }
            Play(Open("act",act),()=>new("终局奖励已结算。准备后不可撤回。"+ReadyPlayers(),
                [new("准备进入下一幕",()=>Enqueue(new VoteToMoveToNextActAction(player,act)),
                    ()=>player.RunState.CurrentActIndex==act && !IsReady(player,act),()=>IsReady(player,act),true)]));
            string ReadyPlayers()
            {
                var ready=ActReady(Game.ActChangeSynchronizer);
                return "已准备 "+string.Join("、",player.RunState.Players.Where((p,i)=>ready[i]).Select(Crew.PlayerName));
            }
        }

        private MapPoint[] AvailableRoutes()
        {
            var run=player.RunState;
            var map=run.Map;
            if (run.CurrentMapPoint is not {} from) return [map.StartingMapPoint];
            if (from==map.BossMapPoint && map.SecondBossMapPoint!=null) return [map.SecondBossMapPoint];
            if (from.coord.row==map.GetRowCount()-1) return [map.BossMapPoint];
            return MapTravel.GetTravelablePointsFrom(run,from).OrderBy(p=>p.coord.col).ToArray();
        }

        private (List<Button> Buttons,string Graph) BuildRouteButtons(int firstIndex,Action? beforeVote=null)
        {
            var sync=Game.MapSelectionSynchronizer;
            var run=player.RunState;
            var location=run.MapLocation;
            int generation=sync.MapGenerationCount;
            bool voted=ConfirmedDestination(player)!=null;
            void Vote(MapPoint? p)
            {
                if (p!=null) beforeVote?.Invoke();
                Enqueue(new VoteForMapCoordAction(player,location,p==null ? null :
                    new MapVote { coord=p.coord,mapGenerationCount=generation }));
            }
            var points=AvailableRoutes();
            bool Live()=>!MapClosed(sync) && run.MapLocation==location && sync.MapGenerationCount==generation;
            var buttons=points.Select((p,idx)=>new Button($"投票 {p.coord.col+1}列 {p.PointType}（同位置标点编号 {firstIndex+points.Length+idx}）",
                ()=>Vote(p),()=>Live() && AvailableRoutes().Contains(p),()=>ConfirmedDestination(player)==p)).ToList();
            var markers=points.Concat(run.Map.GetAllMapPoints()).Distinct().ToArray();
            var graph=Graph(markers,firstIndex+buttons.Count);
            foreach (var p in markers)
                buttons.Add(new($"标点 {p.coord.row}行{p.coord.col+1}列",()=>{
                    LocalPlayers.SendAs(player.NetId,new MapPingMessage { coord=p.coord });
                    pingAt=Godot.Time.GetTicksMsec()+200;
                },Live,Ping:true));
            if (voted) buttons.Add(new("撤票",()=>Vote(null),Live,()=>ConfirmedDestination(player)==null));
            return (buttons,graph);
        }

        private void Route()
        {
            var sync=Game.MapSelectionSynchronizer;
            var run=player.RunState;
            if (MapClosed(sync)) { Close(visit.Screen); return; }
            bool voted=ConfirmedDestination(player)!=null;
            // Step has already yielded to every outstanding room input. After
            // closing our own menu we needn't wait for another player's map UI.
            if (visit.Room is CombatRoom { ShouldResumeParentEventAfterCombat:not false } &&
                Game.DebugOnlyGetState() is {CurrentRoomCount:>1}) return;
            if (!voted && visit.Screen==null && visit.Terminal==null && !visit.LeftShop &&
                NMapScreen.Instance is not { IsOpen:true,IsTravelEnabled:true,IsTraveling:false } &&
                !run.Players.Any(p=>!LocalPlayers.IsSeat(p.NetId) && ConfirmedDestination(p)!=null)) return;
            var location=run.MapLocation;
            int generation=sync.MapGenerationCount;
            void Vote(MapPoint? p) => Enqueue(new VoteForMapCoordAction(player,location,p==null ? null :
                new MapVote { coord=p.coord,mapGenerationCount=generation }));
            if (Follows(Follow.Route))
            {
                if (voted) return;
                var paths=AvailableRoutes();
                int index=paths.Length==1 ? 0 : HumanPick(p=>Array.IndexOf(paths,ConfirmedDestination(p)));
                if (index>=0) Vote(paths[index]);
                return;
            }
            Play(Open("map",generation),()=>
            {
                bool Live()=>!MapClosed(sync) && run.MapLocation==location && sync.MapGenerationCount==generation;
                var (buttons,graph)=BuildRouteButtons(0);
                if (visit.LeftShop && visit.Room is MerchantRoom)
                    buttons.Add(new("回商店（自动撤票）",()=>{ if (ConfirmedDestination(player)!=null) Vote(null); },Live,
                        ()=>{
                            if (ConfirmedDestination(player)!=null) return false;
                            visit.LeftShop=false;
                            return true;
                        },true));
                return new("地图。投票可改。标点也用 action，编号见 routes。",buttons,graph);
            },voted);
        }

        private bool Event()
        {
            var sync=Game.EventSynchronizer;
            var model=sync.GetEventForPlayer(player);
            if (model.IsFinished) return false;
            bool shared=model.IsShared;
            bool voted=shared && sync.GetPlayerVote(player)!=null;
            var options=model.CurrentOptions;
            var choices=options.Where(o=>!o.IsLocked && !o.IsProceed && !o.WasChosen).ToArray();
            if (choices.Length==0) return false;
            uint page=EventPage(sync);
            void Select(uint index)
            {
                if (shared)
                    LocalPlayers.SendAs(player.NetId,new VotedForSharedEventOptionMessage
                        {optionIndex=index,pageIndex=page,location=Location});
                else
                    LocalPlayers.SendAs(player.NetId,new OptionIndexChosenMessage
                        {type=OptionIndexType.Event,optionIndex=index,location=Location});
            }
            if (shared && Follows(Follow.Event))
            {
                if (voted) return true;
                int vote=HumanPick(p=>sync.GetPlayerVote(p) is {} v ? (int)v : -1);
                if (vote<0) return true;
                if (vote<options.Count && choices.Contains(options[vote]))
                {
                    Select((uint)vote);
                    Crew.Record(Slot,$"公共事件 {model.Id.Entry} 提交跟票 {vote}");
                    return true;
                }
            }
            Play(Open("event",(int)page),()=>{
                var votes=shared ? " 同页可改票，-1 未投 "+
                    string.Join(", ",player.RunState.Players.Select(p=>$"{Crew.PlayerName(p)}="+
                        (sync.GetPlayerVote(p) is {} n && n<options.Count ? Array.IndexOf(choices,options[(int)n]) : -1))) : "";
                var buttons=choices.Select(o=>{
                    int i=options.ToList().IndexOf(o);
                    return new Button(Describe(model,o)+(o.WillKillPlayer?.Invoke(player)==true ? " 致死" : ""),
                        ()=>{ Effect=null; Select((uint)i); },
                        ()=>!model.IsFinished && !o.IsLocked && !o.WasChosen && model.CurrentOptions.ElementAtOrDefault(i)==o && EventPage(sync)==page,
                        ()=>shared ? EventPage(sync)!=page || sync.GetPlayerVote(player)==i : Effect?.IsCompletedSuccessfully==true,!shared);
                });
                return new("事件 "+model.Id.Entry+votes,buttons);
            },voted);
            return true;
        }

        private bool Rest()
        {
            var sync=Game.RestSiteSynchronizer;
            var options=sync.GetOptionsForPlayer(player);
            if (options.Count==0) return false;
            Play(Open("rest"),()=>{
                // Native options may survive a selection but move to another index.
                var buttons=options.Where(o=>o.IsEnabled).Select(o=>{
                    int Index()=>sync.GetOptionsForPlayer(player).ToList().IndexOf(o);
                    return new Button(o.OptionId+" "+Format(o.Description),()=>{
                        Effect=null;
                        LocalPlayers.SendAs(player.NetId,new OptionIndexChosenMessage {
                            type=OptionIndexType.RestSite,optionIndex=(uint)Index(),location=Location });
                    },()=>o.IsEnabled && Index()>=0,
                    ()=>Effect is Task<bool>{ IsCompletedSuccessfully:true,Result:true });
                });
                return new("营火",[..buttons,new("跳过营火",()=>LocalPlayers.SendAs(player.NetId,new RestSiteSkippedMessage { Location=Location }),
                    Confirmed:()=>sync.GetOptionsForPlayer(player).Count==0,EndsBatch:true)]);
            });
            return true;
        }

        private bool Chest()
        {
            if (!visit.Opened) { OpenChest(player); return true; }
            var sync=Game.TreasureRoomRelicSynchronizer;
            if (sync.CurrentRelics is not { Count:>0 } relics) return false;
            bool voted=sync.GetPlayerVote(player).voteReceived;
            int round=ChestRound(sync);
            void Pick(int? index)=>Enqueue(new PickRelicAction(player,index,round));
            if (Follows(Follow.Relic))
            {
                if (voted) return true;
                var votes=RelicVotes(sync);
                var players=player.RunState.Players;
                int rank=0,self=player.RunState.GetPlayerSlotIndex(player);
                for (int i=0;i<players.Count;i++)
                {
                    if (votes[i].voteReceived) continue;
                    if (!LocalPlayers.IsSeat(players[i].NetId)) return true;
                    if (i<self) rank++;
                }
                var taken=votes.Where(v=>v.voteReceived && v.index.HasValue).Select(v=>v.index!.Value).ToHashSet();
                int? index=Enumerable.Range(0,relics.Count).Where(i=>!taken.Contains(i)).Select(i=>(int?)i).ElementAtOrDefault(rank);
                Crew.Record(Slot,"真人优先 · 宝箱投票 "+(index.HasValue ? relics[index.Value].Id.Entry : "无剩余"));
                Pick(index);
                return true;
            }
            Play(Open("chest",round),()=>{
                string Votes(Player p)
                {
                    var v=RelicVotes(sync)[p.RunState.GetPlayerSlotIndex(p)];
                    return $"{Crew.PlayerName(p)}="+(v.voteReceived ? v.index?.ToString() ?? "放弃" : "未投");
                }
                Button Option(string label,int? i,RelicModel? relic)=>new(label,()=>Pick(i),
                    ()=>ChestRound(sync)==round && (!i.HasValue || sync.CurrentRelics?.ElementAtOrDefault(i.Value)==relic),
                    ()=>ChestRound(sync)!=round || sync.GetPlayerVote(player) is {voteReceived:true} v && v.index==i);
                var buttons=relics.Select((r,i)=>Option(r.Id.Entry+" "+Format(r.DynamicDescription),i,r));
                return new("宝箱。同轮可改票。遗物编号 "+string.Join(", ",player.RunState.Players.Select(Votes)),
                    [..buttons,Option("放弃遗物",null,null)]);
            },voted);
            return true;
        }

        private IEnumerable<Button> Potions()
        {
            if (!player.CanUseOrRemovePotions || CombatManager.Instance.IsInProgress) yield break;
            for (int i=0;i<Math.Min(16,player.PotionSlots.Count);i++)
            {
                if (player.PotionSlots[i] is not { IsQueued:false } p || p.Owner!=player) continue;
                int slot=i;
                bool Present()=>!CombatManager.Instance.IsInProgress && player.CanUseOrRemovePotions &&
                    player.PotionSlots.ElementAtOrDefault(slot)==p && !p.IsQueued;
                bool Used()=>BottleAction is {State:GameActionState.Finished,Exception:null} && !player.PotionSlots.Contains(p);
                yield return new($"丢弃栏位 {slot} 的 {p.Id.Entry}",()=>{
                    BottleAction=null;
                    Enqueue(new DiscardPotionGameAction(player,(uint)slot,false));
                },Present,Used);
                bool Usable(Player? target)=>Present() && !Game.IsPotionUseLocked && p.Usage==PotionUsage.AnyTime &&
                    p.PassesCustomUsabilityCheck && p.IsValidTarget(target?.Creature);
                Button Use(Player? target)=>new($"使用栏位 {slot} 的 {p.Id.Entry} → "+
                    (target==null ? "无目标" : Crew.PlayerName(target))+" "+Format(p.DynamicDescription),()=>{
                        BottleAction=null;
                        Enqueue(new UsePotionAction(p,target?.Creature,false));
                    },()=>Usable(target),Used);
                if (Usable(null)) yield return Use(null);
                else foreach (var target in player.RunState.Players)
                    if (Usable(target)) yield return Use(target);
            }
        }

        private void Shop()
        {
            Play(Open("shop"),()=>{
                var stock=Game.MerchantSynchronizer.GetInventoryFor(player);
                bool Affordable(MerchantEntry e)=>e.Id!=null && e.IsStocked && e.EnoughGold &&
                    (!stock.IsBlitzShop || stock.BlitzChoicesRemaining>0);
                var entries=stock.AllEntries.Where(e=>e.Id!=null && e.IsStocked).ToArray();
                var buttons=entries.Where(Affordable).Select(e=>{
                    uint id=e.Id!.Value;
                    string label=Describe(e);
                    return new Button(label,()=>{
                        Effect=null;
                        LocalPlayers.SendAs(player.NetId,new MerchantEntryPurchasedMessage { Location=Location,id=id });
                    },()=>stock.AllEntries.Contains(e) && e.Id==id && Affordable(e) && Describe(e)==label &&
                        (e is not MerchantPotionEntry || player.HasOpenPotionSlots),
                        ()=>Effect is Task<bool>{ IsCompletedSuccessfully:true,Result:true });
                });
                string caption=stock.IsBlitzShop ? $"商店，最多还能买 {stock.BlitzChoicesRemaining} 件" : "商店";
                var blocked=string.Join("、",entries.Where(e=>!Affordable(e)).Select(Describe));
                if (blocked!="") caption+=" 当前不可选："+blocked;
                return new(caption,[..buttons,new("离开商店",()=>visit.LeftShop=true,EndsBatch:true)]);
            });
        }

        private bool CanInlineMap(Offer offer) =>
            Rewards.Count==1 && ReferenceEquals(offer.Set,visit.Terminal) &&
            visit.Room is CombatRoom room && !CombatManager.Instance.IsInProgress && !CanProceed(room) &&
            !(room.ShouldResumeParentEventAfterCombat!=false && Game.DebugOnlyGetState() is {CurrentRoomCount:>1}) &&
            !MapClosed(Game.MapSelectionSynchronizer) && (Crew.Config(Slot).Follow & Follow.Route)==0;

        private bool TakeRewards()
        {
            while (Rewards.TryPeek(out var offer))
            {
                if (offer.Taking is {IsCompleted:false}) return true;
                Confirm(offer.Screen);
                bool mapClosed=MapClosed(Game.MapSelectionSynchronizer);
                if (offer.Done.IsCompleted && (mapClosed || offer.Screen.Plan is not {Steps.Count:>0}))
                {
                    if (!mapClosed && ConfirmedDestination(player)!=null)
                        Crew.TransferReview(Slot,offer.Screen,Open("map",Game.MapSelectionSynchronizer.MapGenerationCount));
                    Close(offer.Screen);
                    Rewards.Pop();
                    continue;
                }
                var set=offer.Set;
                if (set.AllRewardsSuccessfullySelected && offer.Screen.Plan is not {Steps.Count:>0}) return true;
                Play(offer.Screen,()=>{
                    var buttons=new List<Button>();
                    foreach (var r in set.Rewards.Where(r=>!r.SuccessfullySelected))
                    {
                        if (r is CardReward cardReward && ChoiceBots.PeekRewardCards(cardReward) is {Count:>0} cards)
                        {
                            foreach (var picked in cards)
                            {
                                var card=picked;
                                buttons.Add(new($"CardReward 选牌 {ChoiceBots.DescribeItem(card)}",()=>{
                                    offer.Taking=null;
                                    ChoiceBots.Preselect(player,cardReward,[card]);
                                    LocalPlayers.SendAs(player.NetId,new RewardSelectedMessage {
                                        location=Location,setId=set.Id,rewardIndex=set.Rewards.IndexOf(cardReward) });
                                },()=>set.Rewards.Contains(cardReward) && !cardReward.SuccessfullySelected &&
                                    ChoiceBots.PeekRewardCards(cardReward).Contains(card,ReferenceEqualityComparer.Instance),
                                    ()=>cardReward.SuccessfullySelected,ExclusiveGroup:cardReward));
                            }
                            foreach (var alt in CardRewardAlternative.Generate(cardReward))
                            {
                                if (alt.OptionId=="SKIP" || !cardReward.CanReroll && alt.OptionId=="REROLL") continue;
                                string optId=alt.OptionId;
                                bool reroll=optId=="REROLL";
                                buttons.Add(new($"CardReward {optId} {Format(alt.Title)}",()=>{
                                    offer.Taking=null;
                                    ChoiceBots.Preselect(player,cardReward,alternativeId:optId);
                                    LocalPlayers.SendAs(player.NetId,new RewardSelectedMessage {
                                        location=Location,setId=set.Id,rewardIndex=set.Rewards.IndexOf(cardReward) });
                                },()=>set.Rewards.Contains(cardReward) && !cardReward.SuccessfullySelected && (!reroll || cardReward.CanReroll),
                                    ()=>reroll ? offer.Taking is {IsCompletedSuccessfully:true} :
                                        cardReward.SuccessfullySelected || offer.Taking is {IsCompletedSuccessfully:true},
                                    EndsBatch:reroll,ExclusiveGroup:cardReward));
                            }
                            continue;
                        }
                        var reward=r;
                        buttons.Add(new(Describe(reward),()=>{
                            offer.Taking=null;
                            LocalPlayers.SendAs(player.NetId,new RewardSelectedMessage {
                                location=Location,setId=set.Id,rewardIndex=set.Rewards.IndexOf(reward) });
                        },()=>set.Rewards.Contains(reward) && !reward.SuccessfullySelected &&
                            (reward is not PotionReward || player.HasOpenPotionSlots),()=>reward.SuccessfullySelected));
                    }
                    bool inlineMap=CanInlineMap(offer);
                    if (!set.DisallowSkipping)
                        buttons.Add(new("放弃剩余奖励",()=>LocalPlayers.SendAs(player.NetId,new RewardSetSkippedMessage {
                            location=Location,setId=set.Id }),()=>!set.DisallowSkipping,()=>offer.Done.IsCompletedSuccessfully,
                            EndsBatch:!inlineMap));
                    string? graph=null;
                    string caption="奖励（每组 CardReward 最多选 1 项，不选即跳过）。";
                    if (inlineMap)
                    {
                        var (mapButtons,mapGraph)=BuildRouteButtons(buttons.Count,()=>{
                            if (!offer.Done.IsCompleted && !set.DisallowSkipping)
                                LocalPlayers.SendAs(player.NetId,new RewardSetSkippedMessage { location=Location,setId=set.Id });
                        });
                        buttons.AddRange(mapButtons);
                        graph=mapGraph;
                        caption+="可把领奖、选牌与下一层地图投票/标点排进同一批 action（投票前未领的可跳过奖励将自动放弃）。";
                    }
                    return new(caption,buttons,graph);
                });
                return true;
            }
            return false;
        }
    }

    internal static string? Routes(Player player)
    {
        var seat=For(player);
        return (seat.Rewards.TryPeek(out var offer) ? offer.Screen.Routes : null) ?? seat.Visit.Screen?.Routes;
    }

    private static string Graph(MapPoint[] markers,int first)
    {
        static string At(MapPoint p)=>$"{p.coord.row}/{p.coord.col+1}";
        return "标点编号 行/列 类型>后续坐标 "+string.Join(" | ",markers.Select((p,i)=>
            $"{first+i} {At(p)} {p.PointType}>{string.Join(',',p.Children.Select(At))}"));
    }

    private static string Describe(Reward reward) =>
        reward.GetType().Name + " " + Format(reward.Description);

    internal static string CardText(CardModel card)
    {
        try { return card.GetDescriptionForPile(PileType.Deck); }
        catch { return Format(card.Description); }
    }

    internal static string Format(LocString? value)
    {
        try { return value?.GetFormattedText() ?? ""; }
        catch (Exception) { return ""; }
    }

    private static string Describe(EventModel model, EventOption o)
    {
        // A local NEventOptionButton normally binds amounts on display. Remote
        // seats have no button, so format a separate copy with their own values.
        string Render(LocString value)
        {
            var copy = new LocString(value.LocTable, value.LocEntryKey);
            copy.AddVariablesFrom(value);
            model.DynamicVars.AddTo(copy);
            return Format(copy);
        }
        return $"{o.Relic?.Id.Entry ?? o.TextKey} {Render(o.Title)} {Render(o.Description)}";
    }

    private static string Describe(MerchantEntry entry) => entry.Cost + "金币 " + (entry switch
    {
        MerchantCardEntry c => "卡牌 " + (c.CreationResult?.Card is {} card ? card.Id.Entry+" "+CardText(card) : ""),
        MerchantPotionEntry p => "药水 " + p.Model?.Id.Entry+" "+Format(p.Model?.DynamicDescription),
        MerchantRelicEntry r => "遗物 " + r.Model?.Id.Entry+" "+Format(r.Model?.DynamicDescription),
        MerchantCardRemovalEntry => "移除卡牌",
        BlitzMerchantEntry b => $"{b.MerchantEntryType} {Format(b.Description)}",
        _ => entry.GetType().Name
    });
}
