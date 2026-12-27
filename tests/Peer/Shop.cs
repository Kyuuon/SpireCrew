using System.Text.Json;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;

namespace SpireCrew;

internal static partial class Smoke
{
    private static bool shop, invalid, heardSuggestion;
    private static readonly HashSet<int> Bought = [], Asked = [], Retried = [];
    private static TaskCompletionSource release = new();
    private static int ForeignSeat => Slots.First(s => Owner(s) != Role);
    private static string Peer => isHost ? "Client" : "Host";
    private static ulong PeerId => isHost ? 2UL : 1UL;

    private static async Task Until(Func<bool> done, string operation)
    {
        var end = Time.GetTicksMsec() + 14000;
        while (!done())
        {
            if (wrongCall != null) throw new Exception(wrongCall);
            if (Time.GetTicksMsec() > end) throw new TimeoutException(operation);
            await Task.Delay(35);
        }
    }

    private static async Task<string> ShopReply(Observation request)
    {
        int slot = request.Seat;
        if (!LocalPlayers.Owns(slot)) throw new Exception("Foreign agent received a local model request");
        if (request.Kind=="shop" && !invalid && slot==MySlots.First() && !heardSuggestion)
        {
            if (request.Message==null) return """{"next":"wait","action":[]}""";
            if (!request.Message.EndsWith($"suggest-{Peer}") || request.Next!.Contains("pause") ||
                SeatControl.CanControl(slot,PeerId) || !request.Options.Contains("移除卡牌"))
                throw new Exception("Invalid guest authority or missing live menu");
            heardSuggestion=true;
            Log("PASS guest suggestion reopened the shop without pause or control authority");
        }
        Receive(request);
        switch (request.Kind)
        {
            case "chat":
                if (request.Speaker == null && request.Message == $"passive-{Role}") return """{"say":null}""";
                if (slot != MySlots.First() || request.Speaker == null || request.Message != $"cross-{Peer}" ||
                    request.Team?.Any(x => x.Contains($"passive-{Peer}")) != true ||
                    request.Team.Any(x => x.Contains("private-")) || !ChatCalls.Add(slot))
                    throw new Exception($"Unexpected cross chat for {slot}: {JsonSerializer.Serialize(request)}");
                return JsonSerializer.Serialize(new { say = $"heard-{Role}" });
            case "map":
                return """{"action":[],"next":"wait"}""";
            case "shop":
                if (!Bought.Add(slot)) return JsonSerializer.Serialize(new {action=new[]{
                    int.Parse(Regex.Match(request.Options,@"(?m)^(\d+) 离开商店").Groups[1].Value)},next="submit"});
                var item = Regex.Match(request.Options, @"(?m)^(\d+) \d+金币 移除卡牌");
                if (!item.Success) throw new Exception("Removal missing: " + request.Options);
                return JsonSerializer.Serialize(new { action = new[] { int.Parse(item.Groups[1].Value) }, next="observe" });
            case "choice":
                if (!Asked.Add(slot))
                {
                    if (!invalid || !Retried.Add(slot) || Submitted.Contains(slot) || !release.Task.IsCompleted)
                        throw new Exception("Duplicate prompt or premature commit for shop removal");
                    Log($"automatic retry={slot} explicitly canceling");
                    return """{"action":[],"next":"skip"}""";
                }
                Log($"pending removal={slot} invalid={invalid}");
                await release.Task;
                return invalid ? """{"action":[-42],"next":"submit"}""" : """{"action":[1],"next":"submit"}""";
            default:
                throw new Exception($"Unexpected {request.Kind} in merchant test");
        }
    }

    private static async Task VisitShop(RunManager run, RunState state)
    {
        var me = LocalContext.GetMe(state)!;
        var bots = Slots.Select(slot => state.GetPlayer(LocalPlayers.Id(slot))!).ToArray();
        // SyncWithSerializedPlayer recreates remote card objects at room entry.
        // Check the actual references within each shop, and deck contents across syncs.
        var humans = state.Players.Except(bots).ToDictionary(p => p, p =>
            (p.Gold, Deck: p.Deck.Cards.Select(c => (c.Id.Entry,c.IsUpgraded)).ToArray()));
        var beforeVisit = new Dictionary<Player,CardModel[]>();
        void OpenShop()
        {
            beforeVisit=humans.Keys.ToDictionary(p=>p,p=>p.Deck.Cards.ToArray());
            NMerchantRoom.Instance!.OpenInventory();
        }
        void CheckHumans()
        {
            foreach (var (p,orig) in humans)
                if (p.Gold!=orig.Gold || !beforeVisit[p].SequenceEqual(p.Deck.Cards) ||
                    !orig.Deck.SequenceEqual(p.Deck.Cards.Select(c=>(c.Id.Entry,c.IsUpgraded))))
                    throw new Exception($"Human {p.NetId} changed, gold {orig.Gold}->{p.Gold}, cards {orig.Deck.Length}->{p.Deck.Cards.Count}");
        }
        foreach (var bot in bots) bot.Gold = 1000;
        await Wire.Barrier("roster ready");
        foreach (bool send in new[]{isHost, !isHost})
        {
            if (send)
            {
                CrewPanel.Prefs.ShareChat=false;
                TeamChat.Send($"private-{Role} /go");
                CrewPanel.Prefs.ShareChat=true;
                TeamChat.Send($"passive-{Role}");
                TeamChat.Send($"@{ForeignSeat} cross-{Role}");
                await Until(() => CrewPanel.Transcript.Contains($"heard-{Peer}"), "Cross-player chat");
            }
            else await Until(() => ChatCalls.Count == 1, "Receiving a mention");
            await Wire.Barrier("messages delivered");
        }
        Log("PASS remote mention, passive chat and opt-out");
        await Wire.Barrier("chat verified");
        await run.EnterMapCoordDebug(state.Map.StartingMapPoint.coord, RoomType.Shop, showTransition:false);
        await Round(false);
        if (control)
        {
            await run.EnterRoomDebug(RoomType.Shop, showTransition:false);
            OpenShop();
            await DelegateShop(run, state);
            CheckHumans();
        }
        await run.EnterRoomDebug(RoomType.Shop, showTransition:false);
        await Round(true);
        await run.EnterRoomDebug(RoomType.RestSite, showTransition:false);
        if (state.CurrentRoom is not RestSiteRoom) throw new Exception("Leaving shop failed");
        await Wire.Barrier("both left shop");
        Log("PASS left shop with both human inventories intact");
        if (AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="QuickSL") is {} quick)
            await ReloadPeers(quick,run,state);

        async Task Round(bool fail)
        {
            invalid = fail;
            Bought.Clear(); Asked.Clear(); Submitted.Clear();
            release = new();
            var original = bots.ToDictionary(p => p, p => (
                Deck: p.Deck.Cards.ToArray(), p.Gold, Purchases: p.ExtraFields.CardShopRemovalsUsed,
                Cost: run.MerchantSynchronizer.GetInventoryFor(p).CardRemovalEntry!.Cost));
            OpenShop();
            await Wire.Barrier("merchants ready");
            foreach (var slot in MySlots) Crew.Pause(slot, false);
            if (!fail)
            {
                await Until(()=>Crew.Get(MySlots.First()).Waiting!=null,"shop waiting for peer");
                await Wire.Barrier("both shopping");
                TeamChat.Send($"@{ForeignSeat} suggest-{Role}");
                await Until(()=>heardSuggestion,"guest suggestion received in the active shop");
            }
            await Until(() => Asked.SetEquals(MySlots), "Pending removals on every local seat");
            await Wire.Barrier("all seats choosing");
            release.TrySetResult();
            await Until(() => Submitted.SetEquals(MySlots) && MySlots.All(s =>
                !ChoiceBots.Busy(bots[s-1]) && !RoomBots.Resolving(bots[s-1]) && !SeatActions.Busy(LocalPlayers.Id(s))),
                "Selection replies and native effects");
            await Wire.Barrier("all purchases completed");
            if (fail && !Retried.SetEquals(MySlots)) throw new Exception("Invalid model reply bypassed retry");
            await Task.Delay(350);
            foreach (var slot in MySlots)
            {
                if (Crew.Paused(slot)) throw new Exception($"Agent {slot} requires manual recovery");
                Crew.Pause(slot, true);
            }
            foreach (var (bot, before) in original)
            {
                var removed = before.Deck.Where(c => c.IsRemovable).OrderBy(c => c.Type == CardType.Curse ? 0 : 1).ElementAt(1);
                var expected = before.Deck.Where(c => fail || !ReferenceEquals(c, removed));
                if (!expected.SequenceEqual(bot.Deck.Cards) || bot.Gold != before.Gold - (fail ? 0 : before.Cost) ||
                    bot.ExtraFields.CardShopRemovalsUsed != before.Purchases + (fail ? 0 : 1) ||
                    run.MerchantSynchronizer.GetInventoryFor(bot).CardRemovalEntry!.Used == fail)
                    throw new Exception($"Unexpected deck, gold or removal count for {bot.NetId}, invalid={fail}");
            }
            Log($"checkpoint=shop invalid={fail} " + string.Join(";", bots.Select(p =>
                $"{p.NetId}/{p.Gold}/{p.ExtraFields.CardShopRemovalsUsed}/{string.Join(',', p.Deck.Cards.Select(c => c.Id.Entry))}")));
            CheckHumans();
            await Wire.Barrier("verified exact cards and cost");
        }
    }

    // Stand in for a human clicking "yes". QuickSL itself must carry the
    // vote, transfer the save, wait for both peers and restore their seats.
    private static bool ConfirmReload(ref Task<bool> __result)
    {
        __result=Task.FromResult(true);
        return false;
    }

    private static async Task ReloadPeers(System.Reflection.Assembly quick, RunManager game, RunState old)
    {
        int mine=MySlots.First();
        var seats=MySlots.ToDictionary(s=>s,Crew.Get);
        // EnterMapCoordDebug skips the normal autosave. Write this party's
        // native save before asking QuickSL to read the current slot.
        await MegaCrit.Sts2.Core.Saves.SaveManager.Instance.SaveRun(null);
        if (!isHost)
            new HarmonyLib.Harmony("spirecrew.peer.test").Patch(
                quick.GetType("QuickSL.UI.QuickSlPopupService")!.GetMethod("ShowClientConfirmationAsync")!,
                prefix:new HarmonyLib.HarmonyMethod(typeof(Smoke),nameof(ConfirmReload)));
        SeatControl.Grant(mine,PeerId);
        await Until(()=>SeatControl.CanControl(ForeignSeat) && SeatControl.Granted(mine)==PeerId,"Grant before QuickSL");
        await Wire.Barrier("ready to reload");
        if (isHost)
            await (Task)quick.GetType("QuickSL.Core.QuickSlService")!.GetMethod("RequestQuickSlAsync")!.Invoke(null,null)!;
        await Until(()=>game.DebugOnlyGetState() is {} state && state!=old && !QuickReload.Loading &&
            !game.IsChangingRooms && state.CurrentRoom!=null,"Both peers reload");
        await Until(()=>SeatControl.CanControl(ForeignSeat) && SeatControl.Granted(mine)==PeerId,"Grant after QuickSL");
        if (Crew.NeedsApproval || !game.RunLobby!.PlayerIds.ToHashSet().SetEquals(old.Players.Select(p=>p.NetId)) ||
            seats.Any(kv=>Crew.Get(kv.Key).Session==kv.Value.Session || !Crew.Paused(kv.Key) ||
                Crew.Get(kv.Key).Id!=kv.Value.Id || Crew.Get(kv.Key).Tokens!=kv.Value.Tokens))
            throw new Exception("QuickSL lost seat identity, prior pause or usage, or reused the abandoned session");
        await Wire.Barrier("confirmed new sessions");
        Log("PASS QuickSL with two peers, seats and grants preserved");
    }

    private static async Task DelegateShop(RunManager run, RunState state)
    {
        Submitted.Clear();
        int mine = MySlots.First(), other = ForeignSeat;
        var target = state.GetPlayer(LocalPlayers.Id(other))!;
        var ownSeat = state.GetPlayer(LocalPlayers.Id(mine))!;
        if (Manual.Switch(other)) throw new Exception("Access before grant");
        await Wire.Barrier("denied before grant");
        var removal = run.MerchantSynchronizer.GetInventoryFor(target).CardRemovalEntry!;
        int gold = target.Gold, count = target.Deck.Cards.Count, cost = removal.Cost;
        SeatControl.Grant(mine, PeerId);
        await Until(() => SeatControl.CanControl(other) && SeatControl.Granted(mine) == PeerId, "Mutual grants");
        await Wire.Barrier("grants visible");
        if (!Manual.Switch(other)) throw new Exception("Authorized takeover denied");
        await Until(() => Manual.Controls(target.NetId) && SeatControl.Driver(mine) == PeerId,
            "Both control leases active");
        if (LocalPlayers.Owns(other) || Manual.Viewer != target.NetId ||
            LocalContext.GetMe(state)!.NetId != LocalPlayers.Service!.NetId)
            throw new Exception("Transfer of account or identity");
        await Wire.Barrier("both agents controlled by the other player");
        var purchase = run.MerchantSynchronizer.PurchaseLocalEntry(removal);
        await Until(() => NOverlayStack.Instance?.Peek() is NDeckCardSelectScreen,
            "Remote removal reached native selection");
        await new DeckCardSelectScreenHandler().HandleAsync(new MegaCrit.Sts2.Core.Random.Rng(42), CancellationToken.None);
        await Until(() => purchase.IsCompleted && !ChoiceBots.Busy(target) && !ChoiceBots.Busy(ownSeat),
            "Delegated removal completed");
        if (!await purchase || !removal.Used || target.Gold != gold - cost || target.Deck.Cards.Count != count-1)
            throw new Exception("Delegated removal changed wrong deck or cost");
        await Wire.Barrier("delegate purchase finished");
        Log("checkpoint=delegated " + string.Join(";", Slots.Select(i => state.GetPlayer(LocalPlayers.Id(i))!)
            .Select(p => $"{p.NetId}/{p.Gold}/{string.Join(',', p.Deck.Cards.Select(c => c.Id.Entry))}")));
        if (!Manual.Switch(0)) throw new Exception("Hand-back failed");
        await Until(() => Manual.Slot == 0 && SeatControl.Driver(mine) == 0 && SeatControl.Driver(other) == 0,
            "Delegated control released");
        Crew.Pause(mine, true);
        SeatControl.Grant(mine, 0);
        await Until(() => !SeatControl.CanControl(other) && SeatControl.Granted(mine) == 0, "Mutual revocation");
        if (Manual.Switch(other)) throw new Exception("Access after revocation");
        await Wire.Barrier("revocation visible");
        Log("PASS cross-player shop purchase and release");
    }
}
