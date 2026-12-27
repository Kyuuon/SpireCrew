using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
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
    private static AbstractRoom? nextActFrom;
    private static ActionQueueSet? queue;

    // GetVote/GetPlayerVote include the local click prediction. Only follow
    // votes already applied by the native action queue, including an explicit skip.
    private static readonly AccessTools.FieldRef<MapSelectionSynchronizer,List<MapVote?>> MapVotes =
        AccessTools.FieldRefAccess<MapSelectionSynchronizer,List<MapVote?>>("_votes");
    private static readonly AccessTools.FieldRef<TreasureRoomRelicSynchronizer,List<TreasureRoomRelicSynchronizer.PlayerVote>> RelicVotes =
        AccessTools.FieldRefAccess<TreasureRoomRelicSynchronizer,List<TreasureRoomRelicSynchronizer.PlayerVote>>("_votes");

    internal static MapPoint? ConfirmedDestination(Player player)
    {
        var sync = Game.MapSelectionSynchronizer;
        var votes = MapVotes(sync);
        int slot = player.RunState.GetPlayerSlotIndex(player);
        return (uint)slot < votes.Count && votes[slot] is { } vote && vote.mapGenerationCount == sync.MapGenerationCount
            ? player.RunState.Map.GetPoint(vote.coord) : null;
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
        if (queue != null) queue.ActionEnqueued -= Enqueued;
        queue = null;
        Seats.Clear();
        nextActFrom = null;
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

    private static void Enqueued(GameAction action)
    {
        if (action is not (DiscardPotionGameAction or VoteForMapCoordAction or VoteToMoveToNextActAction or PickRelicAction)
            || Game.DebugOnlyGetState()?.GetPlayer(action.OwnerId) is not {} player || !LocalPlayers.IsSeat(player.NetId)) return;
        var seat = For(player);
        if (action is DiscardPotionGameAction) seat.DiscardAction = action;
        else seat.Movement = action;
    }

    public static void Tick(Player player)
    {
        if (queue != Game.ActionQueueSet)
        {
            if (queue != null) queue.ActionEnqueued -= Enqueued;
            queue = Game.ActionQueueSet;
            queue.ActionEnqueued += Enqueued;
        }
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

    [HarmonyPrefix, HarmonyPatch(typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.OnPlayerReady))]
    private static void LeavingAct(Player player, int actIndex)
    {
        if (LocalPlayers.IsSeat(player.NetId) && actIndex == player.RunState.CurrentActIndex) For(player).Visit.LeftAct = true;
        if (LocalPlayers.Count > 0 && !LocalPlayers.IsSeat(player.NetId) && actIndex == player.RunState.CurrentActIndex)
            nextActFrom = player.RunState.CurrentRoom;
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
        public Queue<Reward>? Picks;
        public Menu<Reward>? Menu;
    }

    private sealed record Drop(int Slot, PotionModel Potion);
    private sealed record Menu<T>(T[] Items, Drop[] Drops, string Unavailable);
    private sealed record Listing(MerchantEntry Entry, uint Id, int Cost, string Label);

    private sealed class Divination
    {
        public readonly CrystalSphereMinigame Game;
        public readonly CrystalSphereRewardsMessage Report = new() { Location = Location };
        public Queue<int[]> Clicks = new();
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
        public readonly AbstractRoom? Room = room;
        public bool Opened, LeftShop, LeftAct;
        public RewardsSet? Terminal;
        public object[]? Choices;
        public Menu<Listing>? Menu;
        public Queue<Listing>? Cart;
        public Listing? Buying;
    }

    private sealed class Seat(Player player)
    {
        public readonly int Slot = LocalPlayers.Slot(player.NetId);
        public readonly Stack<Offer> Rewards = new();
        public Task? Effect;
        public GameAction? DiscardAction;
        public GameAction? Movement;
        public Divination? Sphere;
        private Visit visit = new(null);
        private Drop? discarding;

        public Visit Visit
        {
            get
            {
                if (!ReferenceEquals(visit.Room, player.RunState.CurrentRoom)) visit = new(player.RunState.CurrentRoom);
                return visit;
            }
        }

        public void ClearPlan()
        {
            visit.Menu = null;
            visit.Choices = null;
            visit.Cart = null;
            Sphere?.Clicks.Clear();
            foreach (var offer in Rewards)
            {
                offer.Picks = null;
                offer.Menu = null;
            }
        }

        public void Step()
        {
            var room = Visit.Room;
            if (discarding is {} drop)
            {
                // An echo only confirms queuing. Wait until the original action
                // finishes before offering a potion in the newly empty slot.
                if (DiscardAction is { State: not (GameActionState.Finished or GameActionState.Canceled) }) return;
                discarding = null;
                if (player.PotionSlots.Contains(drop.Potion))
                {
                    Crew.Fail(Slot, "未确认药水丢弃");
                    return;
                }
                Crew.Record(Slot, $"已丢弃药水 {drop.Potion.Id.Entry}（栏位 {drop.Slot}）");
            }
            if (TakeRewards() || Effect is { IsCompleted: false } || ChoiceBots.Busy(player)) return;
            if (Game.IsChangingRooms || Game.IsCleaningUp ||
                room is CombatRoom && CombatManager.Instance.IsInProgress) return;
            if (Sphere != null) { RevealSphere(Sphere); return; }
            if (room != null && ReferenceEquals(nextActFrom, room))
            {
                if (!visit.LeftAct)
                {
                    Enqueue(new VoteToMoveToNextActAction(player, player.RunState.CurrentActIndex));
                }
                return;
            }
            switch (room)
            {
                case EventRoom when Event(): return;
                case RestSiteRoom when Rest(): return;
                case MerchantRoom when Shop(): return;
                case TreasureRoom when Chest(): return;
            }
            Route();
        }

        public void RevealSphere(Divination sphere)
        {
            var game = sphere.Game;
            if (game.IsFinished)
            {
                LocalPlayers.SendAs(player.NetId, sphere.Report);
                Sphere = null;
                return;
            }
            if (sphere.Clicks.Count == 0)
            {
                if (!Crew.Decide(Slot, game, "sphere", () =>
                    $"ROOM sphere slot={Slot} count={game.DivinationCount}\n{sphere.Board()}", out var text)) return;
                var clicks = Parse<int[][]>(text);
                if (!sphere.Valid(clicks))
                {
                    Crew.Fail(Slot, "水晶球操作的坐标、工具或次数无效");
                    return;
                }
                Crew.Get(Slot).Ready();
                sphere.Clicks = new Queue<int[]>(clicks!);
            }
            var click = sphere.Clicks.Dequeue();
            game.SetTool((CrystalSphereMinigame.CrystalSphereToolType)click[2]);
            Effect = game.CellClicked(game.cells[click[0], click[1]]);
        }

        private void Enqueue(GameAction action) => LocalPlayers.SendAs(player.NetId,
            new RequestEnqueueActionMessage { location = Location, action = action.ToNetAction() });

        private bool Follows(Follow flag)
        {
            if ((Crew.Config(Slot).Follow & flag)==0) return false;
            Crew.Status(Slot,"等真人选择");
            return true;
        }

        private int HumanPick(Func<Player,int> vote) => Majority(player.RunState.Players
            .Where(p=>!LocalPlayers.IsSeat(p.NetId))
            .Select(p=>(vote(p),LocalPlayers.BelongsTo(player.NetId,p.NetId))));

        private void Route()
        {
            var sync = Game.MapSelectionSynchronizer;
            if (sync.GetVote(player) != null) return;
            var run = player.RunState;
            var humanVotes = run.Players.Where(p => !LocalPlayers.IsSeat(p.NetId)).Select(sync.GetVote)
                .OfType<MapVote>().Where(v => v.mapGenerationCount == sync.MapGenerationCount).ToArray();
            if (humanVotes.Length == 0 &&
                NMapScreen.Instance is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false }) return;
            var map = run.Map;
            MapPoint[] points;
            if (run.CurrentMapPoint is not { } from) points = [map.StartingMapPoint];
            else if (from == map.BossMapPoint && map.SecondBossMapPoint != null) points = [map.SecondBossMapPoint];
            else if (from.coord.row == map.GetRowCount() - 1) points = [map.BossMapPoint];
            else points = MapTravel.GetTravelablePointsFrom(run, from).OrderBy(p => p.coord.col).ToArray();
            if (points.Length == 0) return;
            int index=0;
            if (points.Length>1 && Follows(Follow.Route))
            {
                var confirmed=MapVotes(sync);
                index=HumanPick(p=>confirmed[run.GetPlayerSlotIndex(p)] is {} v && v.mapGenerationCount==sync.MapGenerationCount
                    ? Array.FindIndex(points,x=>x.coord.Equals(v.coord)) : -1);
                if (index<0) return;
            }
            else if (points.Length>1)
            {
                if (!Plan("map", "地图", points, i =>
                    $"{points[i].coord.col + 1}列 {points[i].PointType} → {string.Join(',', points[i].Children.Select(p => p.PointType))} 真人投票数 {humanVotes.Count(v => v.coord.Equals(points[i].coord))}",
                    out var pick)) return;
                index=pick[0];
            }
            var vote = new MapVote { coord = points[index].coord, mapGenerationCount = sync.MapGenerationCount };
            Enqueue(new VoteForMapCoordAction(player, run.MapLocation, vote));
            Crew.Record(Slot, $"地图投票 · 第 {vote.coord.col + 1} 列");
            Crew.Status(Slot, $"地图已投票 · 第 {vote.coord.col + 1} 列");
        }

        private bool Event()
        {
            var sync = Game.EventSynchronizer;
            var model = sync.GetEventForPlayer(player);
            if (model.IsFinished) return false;
            if (model.IsShared && sync.GetPlayerVote(player) != null) return true;
            var options = model.CurrentOptions;
            var choices = options.Where(o => !o.IsLocked && !o.IsProceed && !o.WasChosen).ToArray();
            if (choices.Length == 0) return false;
            uint index;
            bool follow=model.IsShared && Follows(Follow.Event);
            int vote=follow ? HumanPick(p=>sync.GetPlayerVote(p) is {} v ? (int)v : -1) : -1;
            if (follow && vote<0) return true;
            if (vote>=0 && vote<options.Count && choices.Contains(options[vote]))
            {
                index=(uint)vote;
                Crew.Record(Slot,$"公共事件 {model.Id.Entry} 跟票 {index}");
                Crew.Status(Slot,"公共事件已跟票");
            }
            else
            {
                if (!Plan("event", "事件 " + model.Id.Entry, choices, i =>
                    Describe(model, choices[i]) + (choices[i].WillKillPlayer?.Invoke(player) == true ? " 致死" : ""),
                    out var pick)) return true;
                index=(uint)options.ToList().IndexOf(choices[pick[0]]);
            }
            if (model.IsShared)
            {
                var page = Traverse.Create(sync).Field<uint>("_pageIndex").Value;
                LocalPlayers.SendAs(player.NetId, new VotedForSharedEventOptionMessage
                { optionIndex = index, pageIndex = page, location = Location });
            }
            else
                LocalPlayers.SendAs(player.NetId, new OptionIndexChosenMessage
                { type = OptionIndexType.Event, optionIndex = index, location = Location });
            return true;
        }

        private bool Rest()
        {
            var options = Game.RestSiteSynchronizer.GetOptionsForPlayer(player);
            if (options.Count == 0) return false;
            var choices = options.Where(o=>o.IsEnabled).ToArray();
            if (!Plan("rest", "营火", choices, i =>
                choices[i].OptionId + " " + Format(choices[i].Description),
                out var pick, optional: true)) return true;
            if (pick.Length == 0)
                LocalPlayers.SendAs(player.NetId, new RestSiteSkippedMessage { Location = Location });
            else
                LocalPlayers.SendAs(player.NetId, new OptionIndexChosenMessage
                { type = OptionIndexType.RestSite, optionIndex = (uint)options.ToList().IndexOf(choices[pick[0]]), location = Location });
            return true;
        }

        private bool Chest()
        {
            if (!visit.Opened)
            {
                OpenChest(player);
                return true;
            }
            var sync = Game.TreasureRoomRelicSynchronizer;
            if (sync.CurrentRelics is not { Count: > 0 } relics) return false;
            if (sync.GetPlayerVote(player).voteReceived) return true;
            int round = Traverse.Create(sync).Field<int>("_currentRound").Value;
            int? index;
            if (Follows(Follow.Relic))
            {
                // Sharing a human's index starts a fight. Pair the remaining seats
                // with unclaimed relics in native order, without waiting on agents.
                var votes=RelicVotes(sync);
                var players=player.RunState.Players;
                int rank=0, self=player.RunState.GetPlayerSlotIndex(player);
                for (int i=0;i<players.Count;i++)
                {
                    if (votes[i].voteReceived) continue;
                    if (!LocalPlayers.IsSeat(players[i].NetId)) return true;
                    if (i<self) rank++;
                }
                var taken=votes.Where(v=>v.voteReceived && v.index.HasValue).Select(v=>v.index!.Value).ToHashSet();
                index=Enumerable.Range(0,relics.Count).Where(i=>!taken.Contains(i)).Select(i=>(int?)i).ElementAtOrDefault(rank);
                var result=index.HasValue ? relics[index.Value].Id.Entry : "无剩余";
                Crew.Record(Slot,$"真人优先 · 宝箱投票 {result}");
                Crew.Status(Slot,"宝箱已跟选");
            }
            else
            {
                if (!Plan("chest", "宝箱", relics.ToArray(), i =>
                    $"{relics[i].Id.Entry} {Format(relics[i].DynamicDescription)}", out var pick, optional: true)) return true;
                index=pick.Length==0 ? null : pick[0];
            }
            Enqueue(new PickRelicAction(player,index,round));
            return true;
        }

        private Drop[] Drops()
        {
            if (player.HasOpenPotionSlots || !player.CanUseOrRemovePotions || CombatManager.Instance.IsInProgress) return [];
            // NetDiscardPotionGameAction encodes the slot in four bits.
            return player.PotionSlots.Take(16).Select((p, i) => p is { IsQueued: false } && p.Owner == player ?
                new Drop(i, p) : null).OfType<Drop>().ToArray();
        }

        private void Discard(Drop drop)
        {
            if (!Drops().Contains(drop)) return; // slot changed, request a new observation
            discarding = drop;
            DiscardAction = null;
            Enqueue(new DiscardPotionGameAction(player, (uint)drop.Slot, false));
        }

        private bool Shop()
        {
            if (visit.LeftShop) return false;
            var stock = Game.MerchantSynchronizer.GetInventoryFor(player);
            bool Available(MerchantEntry e) => e.Id != null && e.IsStocked && e.EnoughGold &&
                (e is not MerchantPotionEntry || player.HasOpenPotionSlots) &&
                (!stock.IsBlitzShop || stock.BlitzChoicesRemaining > 0);

            if (visit.Buying is {} previous)
            {
                visit.Buying = null;
                if (Effect is Task<bool> { IsCompletedSuccessfully: true, Result: true })
                    Crew.Record(Slot, "已购 " + previous.Label);
                else visit.Cart = null;
            }
            if (visit.Cart is not { Count: > 0 })
            {
                if (visit.Menu == null)
                {
                    var entries = stock.AllEntries.Where(e => e.Id != null && e.IsStocked).ToArray();
                    var items = entries.Where(Available)
                        .Select(e => new Listing(e, e.Id!.Value, e.Cost, Describe(e))).ToArray();
                    visit.Menu = new(items, Drops(), string.Join("、", entries.Where(e => !Available(e)).Select(Describe)));
                }
                string label = stock.IsBlitzShop ? $"商店，最多还能买 {stock.BlitzChoicesRemaining} 件" : "商店";
                if (!Pick("shop", label, ref visit.Menu, e => e.Label, true, out var plan)) return true;
                if (plan.Length == 0)
                {
                    visit.LeftShop = true;
                    return false;
                }
                visit.Cart = new Queue<Listing>(plan);
            }

            // Earlier purchases can grant gold, restock a slot or change prices.
            // Never apply an old index to a replacement or precharge an entire batch.
            var buy = visit.Cart.Dequeue();
            if (!stock.AllEntries.Contains(buy.Entry) || !Available(buy.Entry) ||
                buy.Entry.Id != buy.Id || buy.Entry.Cost != buy.Cost || Describe(buy.Entry) != buy.Label)
            {
                visit.Cart = null;
                return true;
            }
            visit.Buying = buy;
            Effect = null;
            LocalPlayers.SendAs(player.NetId, new MerchantEntryPurchasedMessage { Location = Location, id = buy.Id });
            return true;
        }

        private bool TakeRewards()
        {
            while (Rewards.TryPeek(out var offer))
            {
                if (offer.Done.IsCompleted)
                {
                    if (offer.Menu != null) Crew.CancelDecision(Slot, offer.Menu);
                    Rewards.Pop();
                    continue;
                }
                if (offer.Taking is { IsCompleted: false }) return true;
                var set = offer.Set;
                if (set.AllRewardsSuccessfullySelected) return true;
                bool Available(Reward reward) => !reward.SuccessfullySelected &&
                    (reward is not PotionReward || player.HasOpenPotionSlots);
                if (offer.Picks == null)
                {
                    offer.Menu ??= new(set.Rewards.Where(Available).ToArray(), Drops(),
                        string.Join("、", set.Rewards.Where(r => !r.SuccessfullySelected && !Available(r)).Select(Describe)));
                    if (!Pick("reward", "奖励", ref offer.Menu, Describe, !set.DisallowSkipping, out var plan)) return true;
                    offer.Picks = new Queue<Reward>(plan);
                }
                if (offer.Picks.TryDequeue(out var reward))
                {
                    int index = set.Rewards.IndexOf(reward);
                    if (index < 0 || !Available(reward))
                    {
                        offer.Picks = null;
                        return true;
                    }
                    // A card reward opens a separate model decision in ChoiceBots.
                    LocalPlayers.SendAs(player.NetId, new RewardSelectedMessage
                    { location = Location, setId = set.Id, rewardIndex = index });
                }
                else if (set.DisallowSkipping)
                {
                    offer.Picks = null;
                }
                else
                    LocalPlayers.SendAs(player.NetId, new RewardSetSkippedMessage { location = Location, setId = set.Id });
                return true;
            }
            return false;
        }

        // A discard is its own native action. It never commits the player to
        // a replacement, a purchase or skipping any reward.
        private bool Pick<T>(string kind, string label, ref Menu<T>? current, Func<T, string> describe,
            bool optional, out T[] picks)
        {
            picks = [];
            var menu = current!;
            int n = menu.Items.Length, count = n + menu.Drops.Length;
            string Prompt()
            {
                string format = kind == "shop" ?
                    "商品按数组顺序购买。本批买完或后续商品变化后更新商品列表。[] 表示离开商店。" :
                    optional ? "奖励按数组顺序领取，未列出的奖励将放弃。[] 表示放弃全部。" :
                    "奖励按数组顺序领取，所有可领奖励均为必选。";
                if (menu.Drops.Length > 0)
                    format += "丢弃药水时数组只能包含一个丢弃编号，丢弃后选项列表更新。";
                var lines = menu.Items.Select((item, i) => $"{i} {describe(item)}")
                    .Concat(menu.Drops.Select((d, i) => $"{n+i} 丢弃栏位 {d.Slot} 的 {d.Potion.Id.Entry}"));
                var blocked = menu.Unavailable == "" ? "" : "\n当前不可选：" + menu.Unavailable;
                return $"ROOM {kind} slot={Slot} count={count}\n{label}\n" + string.Join('\n', lines) + blocked +
                    "\naction = [编号,...]，编号不可重复。" + format;
            }
            if (!Crew.Decide(Slot, menu, kind, Prompt, out var text)) return false;
            current = null;
            var plan = Crew.ParseIndexes(text, optional ? 0 : 1, Math.Max(n, 1), count);
            if (plan is [var index] && index >= n)
            {
                Crew.Get(Slot).Ready();
                Discard(menu.Drops[index - n]);
                return false;
            }
            if (plan == null || plan.Any(i => i >= n) || !optional && plan.Length != n)
            {
                Crew.Fail(Slot, $"{label}选择无效");
                return false;
            }
            Crew.Get(Slot).Ready();
            picks = plan.Select(i => menu.Items[i]).ToArray();
            return true;
        }

        private bool Plan(string key, string label, object[] choices, Func<int, string> describe,
            out int[] result, bool optional = false)
        {
            result = [];
            // An index refers to the whole ordered list, not just its first item.
            if (visit.Choices==null || !visit.Choices.SequenceEqual(choices,ReferenceEqualityComparer.Instance))
                visit.Choices=choices;
            int count=choices.Length;
            string Prompt() =>
                $"ROOM {key} slot={Slot} count={count}\n{label}\n" +
                string.Join('\n', Enumerable.Range(0, count).Select(i => $"{i} {describe(i)}")) +
                "\naction = [编号]，单选。" + (optional ? "[] 表示放弃。" : "不可跳过。");
            if (!Crew.Decide(Slot, visit.Choices, key, Prompt, out var text)) return false;
            visit.Choices=null;
            var picks = Crew.ParseIndexes(text, optional ? 0 : 1, 1, count);
            if (picks == null)
            {
                Crew.Fail(Slot, $"{label}选择无效");
                return false;
            }
            Crew.Get(Slot).Ready();
            result = picks;
            Crew.Status(Slot, label + " · " + (picks.Length == 0 ? "放弃" : string.Join(",", picks)));
            return true;
        }
    }

    private static T? Parse<T>(string text) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(text); }
        catch (JsonException) { return null; }
    }

    private static string Describe(Reward reward) =>
        reward.GetType().Name + " " + Format(reward.Description);

    private static string Format(LocString? value)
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
        MerchantCardEntry c => "卡牌 " + c.CreationResult?.Card.Id.Entry,
        MerchantPotionEntry p => "药水 " + p.Model?.Id.Entry,
        MerchantRelicEntry r => "遗物 " + r.Model?.Id.Entry,
        MerchantCardRemovalEntry => "移除卡牌",
        BlitzMerchantEntry b => $"{b.MerchantEntryType} {Format(b.Description)}",
        _ => entry.GetType().Name
    });
}
