using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// The peer transport uses a local pipe. This fixture stands in for the external player.
[HarmonyPatch]
internal static partial class Smoke
{
    public static bool Fixture => true;
    private static string Role => isHost ? "Host" : "Client";
    private static int HostCount => requested - requested / 2;
    private static int LocalCount => isHost ? HostCount : requested / 2;
    private static IEnumerable<int> Slots => Enumerable.Range(1, requested);
    private static string Owner(int slot) => slot <= HostCount ? "Host" : "Client";
    private static readonly HashSet<int> ChatCalls = [];
    private static string? wrongCall;

    private static readonly Dictionary<int,int> Replies = [];
    private static readonly Dictionary<int,(CardModel? Card, int Target)> Plans = [];
    private static readonly HashSet<int> Played = [], Ended = [], Voted = [], Submitted = [];
    private static readonly Dictionary<int,int[]> Choices = [];
    private static readonly Dictionary<int,string> LastActions = [];
    private static readonly Dictionary<int,MapCoord> Votes = [];
    private static readonly Dictionary<int,MapCoord> SubmittedVotes = [];
    private static readonly Dictionary<int,int> Events = [];
    private static bool observing, interrupted, resumed;
    private static int verified, events, choices, forcedChoices, singleRouteVotes, mapChecks, contextChecks;
    private static IEnumerable<int> MySlots => Slots.Where(s => Owner(s) == Role);
    private static bool control;
    private static int TakenSeat => control ? MySlots.Last() : 0;
    private static string Goal(int slot, int turn) => $"goal-{Role}-{slot}-turn{turn}";

    // This memory belongs to the simulated external process, never to the mod.
    private sealed class ExternalPlayer(int seat)
    {
        public readonly int Seat = seat;
        public readonly List<string> Results = [];
        public readonly List<string> Chat = [];
        public string Plan = "";
    }
    private static readonly Dictionary<string,ExternalPlayer> Sessions = new(StringComparer.Ordinal);

    private static ExternalPlayer Receive(Observation request)
    {
        int slot = request.Seat;
        if (string.IsNullOrWhiteSpace(request.Session)) throw new Exception($"Missing session for slot {slot}");
        if (request.Settings.Model != "mock") throw new Exception($"Unexpected agent settings for slot {slot}");
        if (!Sessions.TryGetValue(request.Session, out var agent))
        {
            if (Sessions.Values.Any(a => a.Seat == slot)) throw new Exception($"Changed session for slot {slot}");
            Sessions.Add(request.Session, agent = new(slot));
            Log($"session seat={slot} key={JsonSerializer.Serialize(request.Session)}");
        }
        if (agent.Seat != slot) throw new Exception($"Session shared by {agent.Seat} and {slot}");
        if (request.Kind is not ("chat" or "combat") && request.Message != null &&
            !(shop && request.Kind=="shop" && request.Message.EndsWith($"suggest-{Peer}")))
            throw new Exception($"Unexpected message in {request.Kind} request for slot {slot}");
        // Results may arrive on a chat, a decision that times out, or the next turn.
        foreach (string fact in request.Results)
        {
            // This battle has one play at most and one end per seat and turn.
            if (fact.StartsWith("turn=") && agent.Results.Contains(fact))
                throw new Exception($"Duplicate result on {slot}: {fact}");
            agent.Results.Add(fact);
        }
        return agent;
    }

    private static void CheckContext(Observation request, ExternalPlayer agent)
    {
        int slot = request.Seat;
        var results = agent.Results;
        if (finished == 0)
        {
            var run = RunManager.Instance.DebugOnlyGetState()!;
            var state = JsonSerializer.SerializeToElement(request.State);
            if (!SubmittedVotes.TryGetValue(slot, out var vote) ||
                results.Count(s => s.Contains($"地图投票 · 第 {vote.col+1} 列")) != 1 ||
                state.GetProperty("room").GetString() != run.CurrentRoom?.GetType().Name ||
                state.GetProperty("floor").GetInt32() != run.TotalFloor)
                throw new Exception($"Lost or repeated map-to-combat observation for slot={slot}: {string.Join(" | ", results)}");
            mapChecks++;
            return;
        }
        bool manual = slot == TakenSeat && finished == 1;
        var plays = results.Where(s => s.StartsWith($"turn={finished} ") && s.Contains(" played card=")).ToArray();
        bool actual = LastActions.TryGetValue(slot, out string? prior)
            ? plays.Length == 1 && plays[0] == prior : plays.Length == 0;
        if (agent.Plan != (manual ? "" : Goal(slot, finished)) || !actual || results.Count(s => s == $"turn={finished} ended") != 1 ||
            !agent.Chat.SequenceEqual(new[] { $"peer-test-{Role}", $"fixture-{Role}-{slot}" }))
            throw new Exception($"Missing or repeated prior action, plan or chat for slot={slot} after turn={finished}: {string.Join(" | ", results)}");
        if (manual) Log($"agent resumed seat={slot} turn=2");
        contextChecks++;
        Log($"context slot={slot} next={finished+1} plan={agent.Plan} previous={string.Join(" | ", results)}");
    }

    public static async Task<string> FixtureReply(Observation request)
    {
        try
        {
            if (shop) return await ShopReply(request);
            if (request.Kind == "map") await Until(HumanVoted, "Human map vote");
            if (request.Kind == "combat" && !interrupted && request.Seat == MySlots.Last())
            {
                interrupted = true;
                if (control)
                {
                    // Take control while an answer is in flight. The late response
                    // must neither consume this turn nor be applied after release.
                    CheckContext(request, Receive(request));
                    var player = RunManager.Instance.DebugOnlyGetState()!.GetPlayer(LocalPlayers.Id(request.Seat))!;
                    await Task.Delay(450);
                    selecting = TakeControl(request.Seat, player);
                    await selecting;
                    return """{"action":{"plays":[]},"next":"end_turn"}""";
                }
                await Until(() => RunManager.Instance.DebugOnlyGetState()!.Players
                    .Where(p => !LocalPlayers.IsSeat(p.NetId)).All(CombatManager.Instance.IsPlayerReadyToEndTurn),
                    "Both humans ending their turn");
                resumed = true;
            }
            return FixtureSync(request);
        }
        catch (Exception e) { wrongCall ??= e.ToString(); return ""; }
    }

    private static string FixtureSync(Observation request)
    {
        try
        {
            if (requested == 0) throw new Exception("Unexpected inference in human-only chat");
            int slot = request.Seat;
            if (!LocalPlayers.Owns(slot) || Owner(slot) != Role)
                throw new Exception($"Foreign agent call on {Role} for {slot}");
            var agent = Receive(request);
            string kind = request.Kind, answer;
            string? speech=null;
            if (request.Message!=null)
            {
                if (request.Message!=$"创建者 · peer-test-{Role}" || !ChatCalls.Add(slot))
                    throw new Exception($"Misrouted or duplicate chat for {slot}");
                speech=$"fixture-{Role}-{slot}";
                agent.Chat.Add($"peer-test-{Role}");
                agent.Chat.Add(speech);
            }
            if (kind=="chat") answer=JsonSerializer.Serialize(new {say=speech});
            else if (kind=="combat" && speech!=null && request.Next!.Contains("keep"))
            {
                Replies[slot]=Replies.GetValueOrDefault(slot)+1;
                return JsonSerializer.Serialize(new {say=speech,action=new {plays=Array.Empty<int[]>()},next="keep"});
            }
            else if (kind == "combat")
            {
                if (Manual.Controls(LocalPlayers.Id(slot))) throw new Exception($"Agent called while controlling {slot}");
                answer = CombatAnswer(slot, request.Options);
                if (answer.Length != 0)
                {
                    CheckContext(request, agent);
                    agent.Plan = Goal(slot, finished + 1);
                }
            }
            else if (kind == "choice")
            {
                var choose = Regex.Match(request.Options, @"^Choose (\d+)\.\.(\d+) unique indexes");
                if (!choose.Success) throw new Exception($"Invalid choice options for {slot}");
                var picks = Enumerable.Range(0, int.Parse(choose.Groups[1].Value)).ToArray();
                Choices.Add(slot, picks);
                answer = JsonSerializer.Serialize(picks);
            }
            else
            {
                if (!request.Options.StartsWith($"ROOM {kind} slot={slot} count="))
                    throw new Exception($"Unexpected room request {kind} for {slot}");
                answer = RoomAnswer(slot, kind);
                if (answer=="[]")
                {
                    var skip=Regex.Match(request.Options,@"(?m)^(\d+) (离开商店|放弃剩余奖励|放弃遗物|跳过营火)");
                    answer="["+skip.Groups[1].Value+"]";
                }
            }
            if (answer.Length != 0)
            {
                if (kind != "chat")
                    answer = JsonSerializer.Serialize(new { say=speech,action = JsonSerializer.Deserialize<JsonElement>(answer),
                        next=kind switch { "combat"=>"end_turn",
                            _=>answer=="[]" ? "skip" : "submit" } });
                Replies[slot] = Replies.GetValueOrDefault(slot) + 1;
            }
            Log($"fixture slot={slot} kind={kind} turn={finished+1} delta={request.Results.Length} answer={answer}");
            return answer;
        }
        catch (Exception e) { wrongCall ??= e.Message; return ""; }
    }

    private static bool HumanVoted()
    {
        var game = RunManager.Instance;
        var sync = game.MapSelectionSynchronizer;
        return game.DebugOnlyGetState()!.Players.Any(p => !LocalPlayers.IsSeat(p.NetId) &&
            sync.GetVote(p) is { } vote && vote.mapGenerationCount == sync.MapGenerationCount);
    }

    private static MapCoord[] Routes()
    {
        var run = RunManager.Instance.DebugOnlyGetState()!;
        return run.CurrentMapPoint is { } from
            ? MapTravel.GetTravelablePointsFrom(run, from).OrderBy(p => p.coord.col).Select(p => p.coord).ToArray()
            : [run.Map.StartingMapPoint.coord];
    }

    private static string RoomAnswer(int slot, string kind)
    {
        var game = RunManager.Instance;
        var run = game.DebugOnlyGetState()!;
        if (kind == "map")
        {
            var options = Routes();
            if (options.Length==0) throw new Exception($"No map options for {slot}");
            Votes.Add(slot, options[0]);
            return "[0]";
        }
        if (kind == "event")
        {
            var options = game.EventSynchronizer.GetEventForPlayer(run.GetPlayer(LocalPlayers.Id(slot))!).CurrentOptions;
            Events.Add(slot, options.ToList().FindIndex(o => !o.IsLocked && !o.IsProceed && !o.WasChosen));
            return "[0]";
        }
        if (kind is "shop" or "reward" or "chest" or "rest") return "[]";
        throw new Exception("Unexpected room: " + kind);
    }

    private static string CombatAnswer(int slot, string task)
    {
        var player = RunManager.Instance.DebugOnlyGetState()!.GetPlayer(LocalPlayers.Id(slot))!;
        var hand = player.PlayerCombatState!.Hand.Cards;
        // A deliberate pass with playable cards, otherwise exactly one card from the end of the prompt.
        var moves = Regex.Matches(task, @"(?m)^(\d+) \S+ cost=[^\n]*? targets=(-?\d+)")
            .Where(m => !m.Value.Contains("currently-unplayable")).ToList();
        if (moves.Count == 0) throw new Exception($"Expected playable cards for {slot}");
        if (finished == 0 && slot == 1)
        {
            Plans.Add(slot, (null, -1));
            return "{\"plays\":[]}";
        }
        var move = moves[^1];
        int index = int.Parse(move.Groups[1].Value), target = int.Parse(move.Groups[2].Value);
        Plans.Add(slot, (hand[index], target));
        Log($"planned slot={slot} card={hand[index].Id.Entry} index={index} target={target}");
        return JsonSerializer.Serialize(new { plays = new[] { new[] { index, target } } });
    }

    // Replace the first pending combat request on each peer
    // with a human turn. The shared action observer still checks every move.
    private static async Task TakeControl(int slot, Player bot)
    {
        static async Task Until(Func<bool> condition, string operation)
        {
            for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
            if (!condition()) throw new TimeoutException(operation);
        }
        var me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState()!)!;
        var ui = NCombatRoom.Instance!.Ui;
        var manager = CombatManager.Instance;
        var humanHand = me.PlayerCombatState!.Hand.Cards.ToArray();
        var humanEnergy = me.PlayerCombatState.Energy;
        var session = Crew.Get(slot).Session;
        var denied = Slots.First(s => Owner(s) != Role);
        if (Manual.Switch(denied) || Manual.Viewer != me.NetId || !Manual.Switch(slot) ||
            !Manual.Controls(bot.NetId) || Manual.Switch(denied) || Manual.Viewer != bot.NetId || LocalContext.NetId != me.NetId)
            throw new Exception($"Ownership mismatch on {Role}");
        var cards = bot.PlayerCombatState!.Hand.Cards.ToArray();
        await Until(() => ui.Hand.ActiveHolders.Select(h => h.CardNode?.Model).SequenceEqual(cards), "Agent hand");
        var enemy = manager.DebugOnlyGetState()!.HittableEnemies.FirstOrDefault();
        var card = cards.FirstOrDefault(c => c.Id.Entry.StartsWith("DEFEND") && c.CanPlayTargeting(null))
            ?? cards.First(c => c.Id.Entry.StartsWith("STRIKE") && c.CanPlayTargeting(enemy));
        var target = card.CanPlayTargeting(null) ? null : enemy;
        Plans.Add(slot, (card, target?.CombatId is { } id ? (int)id : -1));
        if (!card.TryManualPlay(target)) throw new Exception("Manual play rejected");
        await Until(() => manager.History.CardPlaysFinished.Any(e => e.CardPlay.Card == card), "Manual play not executed");
        ui.EndTurnButton.CallReleaseLogic();
        await Until(() => manager.IsPlayerReadyToEndTurn(bot), "Native end button did not end the controlled seat");
        if (manager.IsPlayerReadyToEndTurn(me) || me.PlayerCombatState.Energy != humanEnergy ||
            !humanHand.SequenceEqual(me.PlayerCombatState.Hand.Cards))
            throw new Exception("Human actions changed while controlling a teammate");
        if (!Manual.Switch(0) || Manual.Viewer != me.NetId || Crew.Paused(slot) || Crew.Get(slot).Session != session)
            throw new Exception("Failed to hand back the original session");
        await Until(() => ui.Hand.ActiveHolders.Select(h => h.CardNode?.Model).SequenceEqual(humanHand), "Human hand not restored");
        resumed = true;
        Log($"controlled seat={slot} denied={denied} card={card.Id.Entry} human=intact released={resumed}");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ChoiceBots), "Submit")]
    private static void ObserveSelection(Player __0, object __2, int[] __3)
    {
        int slot = LocalPlayers.Slot(__0.NetId);
        if (shop)
        {
            if (!Submitted.Add(slot)) wrongCall = $"Duplicate selection on {slot}";
            return;
        }
        var options = Traverse.Create(__2);
        int n = options.Property<string[]>("Items").Value.Length;
        bool forced = !options.Property<bool>("Cancelable").Value && n <= 1 &&
                      options.Property<int>("Min").Value == n;
        if (forced)
        {
            if (Choices.ContainsKey(slot) || !__3.SequenceEqual(Enumerable.Range(0,n)))
                wrongCall = $"Unexpected inference or selection for mandatory choice on {slot}";
            forcedChoices++;
        }
        else if (!Choices.Remove(slot, out var picks) || !picks.SequenceEqual(__3))
            wrongCall = $"Choice without matching model answer on {slot}";
        if (!Submitted.Add(slot)) wrongCall = $"Duplicate choice on {slot}";
    }

    // Record requests from the owning process before the host forwards them.
    [HarmonyPrefix, HarmonyPatch(typeof(LocalPlayers), nameof(LocalPlayers.SendAs))]
    private static void ObserveChoice(ulong __0, object __1)
    {
        int slot = LocalPlayers.Slot(__0);
        if (slot <= 0 || !LocalPlayers.Owns(slot)) return;
        if (shop) return;
        // A vote can be queued in the first frame before the smoke driver ticks.
        if (__1 is RequestEnqueueActionMessage { action: NetVoteForMapCoordAction }) ObserveQueue();
        if (__1 is PlayerChoiceMessage)
        {
            if (!Submitted.Remove(slot)) wrongCall = $"Unverified choice on {slot}";
            choices++;
        }
        int index = __1 switch {
            OptionIndexChosenMessage { type: OptionIndexType.Event } e => (int)e.optionIndex,
            VotedForSharedEventOptionMessage e => (int)e.optionIndex,
            _ => -1
        };
        if (index < 0) return;
        if (!Events.Remove(slot, out int planned) || planned != index)
            wrongCall = $"Unexpected event option {index} for {slot}";
        events++;
    }

    private static void ObserveQueue()
    {
        if (observing) return;
        RunManager.Instance.ActionQueueSet.ActionEnqueued += ObserveAction;
        observing = true;
    }

    private static void ObserveAction(GameAction action)
    {
        int slot = LocalPlayers.Slot(action.OwnerId);
        if (slot <= 0 || !LocalPlayers.Owns(slot)) return;
        if (action is VoteForMapCoordAction)
        {
            var vote = (NetVoteForMapCoordAction)action.ToNetAction();
            var routes = Routes();
            if (routes.Length == 1 && vote.destination?.coord == routes[0])
                singleRouteVotes++;
            if (!Votes.Remove(slot, out var expected) || vote.destination?.coord != expected)
                wrongCall = $"Vote without matching model answer for {slot}";
            if (vote.destination is { } targetVote) SubmittedVotes[slot] = targetVote.coord;
            Voted.Add(slot);
        }
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction)) return;
        if (!Plans.TryGetValue(slot, out var plan))
        {
            wrongCall = $"Action without model answer on {slot}: {action.GetType().Name}";
            return;
        }
        if (action is EndPlayerTurnAction)
        {
            if (!Ended.Add(slot) || Played.Contains(slot) != (plan.Card != null))
                wrongCall = $"Unexpected end of turn on {slot}";
        }
        else if (action is not PlayCardAction play || !Played.Add(slot) ||
            !ReferenceEquals(plan.Card, play.NetCombatCard.ToCardModelOrNull()) ||
            (play.TargetId is { } target ? (int)target : -1) != plan.Target)
            wrongCall = $"Unplanned card, target or potion on {slot}";
    }

    private static void VerifyTurn()
    {
        var history = CombatManager.Instance.History.CardPlaysFinished.Select(e => e.CardPlay)
            .Where(p => LocalPlayers.Owns(LocalPlayers.Slot(p.Card.Owner.NetId)) && !p.IsAutoPlay && p.IsFirstInSeries)
            .ToList();
        if (!Ended.SetEquals(MySlots) || Plans.Count != LocalCount || history.Count != verified + Played.Count ||
            history.Skip(verified).Any(p => !ReferenceEquals(Plans[LocalPlayers.Slot(p.Card.Owner.NetId)].Card, p.Card)))
            wrongCall = $"Executed plays differ from model plans on {Role}, turn={finished}";
        LastActions.Clear();
        foreach (var play in history.Skip(verified))
        {
            int slot = LocalPlayers.Slot(play.Card.Owner.NetId);
            var actor = finished == 1 && slot == TakenSeat ? "human " : "";
            LastActions[slot] = $"turn={finished} {actor}played card={play.Card.Id.Entry} target={Plans[slot].Target}";
        }
        verified = history.Count;
        Log($"verified turn={finished} planned={Plans.Count} played={Played.Count} passed={Plans.Count-Played.Count}");
        Plans.Clear(); Played.Clear(); Ended.Clear();
    }
    private static bool isHost, attemptedCard, said, requestedSeats, lobbySaid, lobbyChat;
    private static bool checkedVote;
    private static ulong lobbyChatAt;
    private static JoinFlow? flow;
    private static Task<JoinResult>? joining;
    private static ulong doneAt;
    private static int nCards;
    private static NCharacterSelectScreen? screen;
    private static int requested, finished, round = -1;
    private static bool checkedPath, ready, stopped, submitted;
    private static ulong started, next, turnAt, statusAt;
    private static CombatState? combat;

    private static bool allPlayed;
    private static string lastState = "";
    private static Task? selecting;
    private static readonly IScreenHandler[] SelectionHandlers = [
        new ChooseACardScreenHandler(), new ChooseABundleScreenHandler(), new ChooseARelicScreenHandler(),
        new DeckCardSelectScreenHandler(), new DeckUpgradeScreenHandler(), new DeckTransformScreenHandler(),
        new DeckEnchantScreenHandler(), new SimpleCardSelectScreenHandler(), new CardRewardScreenHandler()
    ];

    private static void Log(string text) => GD.Print($"[CrewTest] +{Time.GetTicksMsec() - started}ms {text}");

    public static void Tick()
    {
        if (stopped) return;
        if (!checkedPath)
        {
            var path = OS.GetUserDataDir().TrimEnd('/', '\\');
            isHost = Path.GetFileName(path).Equals("SpireCrew085PeerHost", StringComparison.OrdinalIgnoreCase);
            if (!isHost && !Path.GetFileName(path).Equals("SpireCrew085PeerClient", StringComparison.OrdinalIgnoreCase))
            {
                stopped = true;
                GD.Print("[CrewTest] Disabled outside peer sandbox");
                return;
            }
            checkedPath = true;

            started = Time.GetTicksMsec();
            requested = int.TryParse(OS.GetEnvironment("CREW_BOTS"), out var count) ? count : 2;
            control = OS.GetEnvironment("CREW_PEER_CONTROL") == "1";
            shop = OS.GetEnvironment("CREW_PEER_SHOP") == "1";
            Log($"sandbox={path} bots={requested} role={Role} local={LocalCount}");
        }
        var now = Time.GetTicksMsec();
        if (now < next) return;
        next = now + 100;
        try
        {
            if (wrongCall != null) throw new InvalidOperationException(wrongCall);
            if (requested == 0 && Crew.Models.Length != 0)
                throw new InvalidOperationException("Human-only chat loaded a model catalog");
            if (finished >= 3)
            {
                if (now - doneAt >= 1500)
                {
                    CheckOwnership();
                    if (Slots.Any(i=>TeamChat.Name(LocalPlayers.Id(i))!=$"夜航{i}号")) throw new Exception("Nickname not synchronized");
                    Log("PASS nicknames on both clients");
                    var tokens = Slots.Select(Crew.TokenText).ToArray();
                    bool status = Sessions.Count == LocalCount && MySlots.All(slot => Replies.GetValueOrDefault(slot) > 0 &&
                        Crew.Get(slot).Tokens == Replies[slot] * 15 && Crew.TokenText(slot) == $"{Replies[slot] * 15:N0} tok");
                    var transcript = CrewPanel.Transcript.Split('\n');
                    var expected = Slots.Select(s => $"fixture-{Owner(s)}-{s}")
                        .Append("peer-test-Host").Append("peer-test-Client");
                    // Only the last 80 lines are retained, even in very large test parties.
                    var messages = transcript.Select(line => line[(line.LastIndexOf(' ') + 1)..]);
                    bool chat = ChatCalls.SetEquals(Slots.Where(s => Owner(s) == Role)) &&
                        messages.Intersect(expected).Count() == Math.Min(80, requested + 2);
                    if (requested == 0)
                    {
                        chat &= lobbyChat;
                        Log($"human-only lobby={lobbyChat} combat={chat} models={Crew.Models.Length} inference=0");
                    }
                    else
                    {
                        var prefs = CrewPanel.Prefs;
                        if (!said || prefs.Chat || prefs.Danmaku || prefs.Bubbles || prefs.Speak)
                            throw new InvalidOperationException("Chat displays did not stay disabled");
                        if (LocalCount > 0 && (!resumed || !Voted.SetEquals(MySlots) ||
                            singleRouteVotes < LocalCount || mapChecks != LocalCount || contextChecks != 2 * LocalCount ||
                            Votes.Count > 0 || Events.Count > 0 || Choices.Count > 0 || Submitted.Count > 0 ||
                            verified != 3 * LocalCount - (isHost && TakenSeat != 1 ? 1 : 0)))
                            throw new Exception($"Incomplete decisions resumed={resumed} maps={Voted.Count} singleRoute={singleRouteVotes} context={contextChecks} events={events} plays={verified}");
                        if (!control && requested>1)
                            foreach (var agent in Sessions.Values)
                            {
                                var played=agent.Results.Where(x=>x.Contains(" · 打出 ")).ToArray();
                                var ended=agent.Results.Where(x=>x.Contains(" · 结束了回合")).ToArray();
                                if (played.Length==0 || ended.Length==0 || played.Concat(ended).Any(x=>x.StartsWith($"@{agent.Seat} ")))
                                    throw new Exception($"Missing teammate actions or self echo at seat {agent.Seat}");
                                Log($"teammate events for {agent.Seat}: {played[0]} / {ended[0]}");
                            }
                        Log($"model actions checked sessions={Sessions.Count} plays={verified} singleRouteVotes={singleRouteVotes} mapContext={mapChecks} turnContext={contextChecks} events={events} choices={choices} forcedChoices={forcedChoices} resumedAfterHumans={resumed}");
                        Log($"owned={string.Join(",", Slots.Where(LocalPlayers.Owns))} chatCalls={string.Join(",", ChatCalls)} tokens={string.Join(",", tokens)} displays=off");
                    }
                    if (!chat) Log($"chat transcript={string.Join(" | ", transcript)}");
                    Quit(allPlayed && status && chat ? 0 : 1, $"complete={finished} cards={nCards} allPlayed={allPlayed} status={status} tx={Wire.Tx} rx={Wire.Rx} chat={chat}");
                }
                return;
            }
            if (Wire.Failure != null) throw Wire.Failure;
            if (now - started > 105000) { Quit(1, $"timeout {lastState}"); return; }
            Step(now);
        }
        catch (Exception ex) { Quit(1, ex.ToString()); }
    }

    private static bool ExchangeLobbyChat(ulong now)
    {
        if (lobbyChatAt == 0) lobbyChatAt = now;
        // A message from the client proves its lobby handler has been registered.
        var lines = CrewPanel.Transcript;
        if (!lobbySaid && (!isHost || lines.Contains("peer-lobby-Client")))
        {
            TeamChat.Send($"peer-lobby-{Role}");
            lobbySaid = true;
        }
        if (lobbySaid && lines.Contains("peer-lobby-Client") && lines.Contains("peer-lobby-Host"))
        {
            Log("human-only lobby messages received");
            return true;
        }
        if (now - lobbyChatAt > 10000) throw new TimeoutException($"Lobby chat on {Role}: {lines}");
        return false;
    }

    private static void CheckOwnership()
    {
        if (LocalPlayers.Count != requested || LocalPlayers.MyCount != LocalCount ||
            Slots.Any(s => LocalPlayers.Owns(s) != (Owner(s) == Role)))
            throw new InvalidOperationException($"{Role} has {LocalPlayers.MyCount}/{LocalPlayers.Count} bots, owned slots={string.Join(",", Slots.Where(LocalPlayers.Owns))}");
    }

    private static void Quit(int code, string reason)
    {
        stopped = true;
        Log($"exit={code} {reason}");
        ((SceneTree)Engine.GetMainLoop()).Quit(code);
    }

    private static void Step(ulong now)
    {
        if (NGame.Instance is not { RootSceneContainer: not null } game) return;
        var run = RunManager.Instance;
        var state = run.DebugOnlyGetState();
        var modal = NModalContainer.Instance?.OpenModal as Node;
        var overlay = NOverlayStack.Instance?.Peek() as Node;
        var status = $"scene={game.RootSceneContainer.CurrentScene?.Name} room={state?.CurrentRoom?.RoomType} " +
            $"modal={modal?.Name} overlay={overlay?.Name} map={NMapScreen.Instance?.IsOpen} " +
            $"phase={run.ActionQueueSynchronizer?.CombatState}" +
            (!ready && screen != null ? $" bots={LocalPlayers.Count} local={LocalPlayers.MyCount}" : "");
        if (status != lastState || now >= statusAt)
        {
            Log(status);
            lastState = status;
            statusAt = now + 5000;
        }
        if (modal != null && UiHelper.FindAll<NFtueConfirmButton>(modal).FirstOrDefault(Active) is { } confirm)
        {
            Click(confirm, "tutorial");
            return;
        }
        if (!ready && screen == null)
        {
            if (game.MainMenu is not { SubmenuStack: not null } menu || !menu.IsVisibleInTree()) return;
            MegaCrit.Sts2.Core.Saves.SaveManager.Instance.Progress.EnableFtues = false;
            if (isHost)
            {
                var service = new NetHostGameService(PeerVersionInfo.LocalDefault());
                var error = service.StartTestHost(new TestHost(service), 4).GetAwaiter().GetResult();
                if (error.HasValue) throw new InvalidOperationException($"StartTestHost {error}");
                screen = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
                screen.InitializeMultiplayerAsHost(service, 4);
                menu.SubmenuStack.Push(screen);
                if (requested > 0)
                {
                    Log($"opened host lobby {LocalPlayers.SetCount(HostCount)}");
                    Log($"host remove {LocalPlayers.SetCount(HostCount - 1)}");
                    if (LocalPlayers.MyCount != HostCount - 1) throw new InvalidOperationException("Remove failed");
                    Log($"host restore {LocalPlayers.SetCount(HostCount)}");
                }
            }
            else
            {
                flow ??= new JoinFlow(new NetClientGameService(PeerVersionInfo.LocalDefault()), new ClientConnect());
                joining ??= flow.Begin(game.GetTree());
                if (!joining.IsCompleted) return;
                var result = joining.GetAwaiter().GetResult();
                screen = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
                screen.InitializeMultiplayerAsClient(flow.NetService, result.joinResponse!.Value);
                menu.SubmenuStack.Push(screen);
                Log($"client joined lobby players={screen.Lobby.Players.Count}");
            }
            next = now + 600;
            return;
        }
        if (!ready)
        {
            if (!screen!.IsVisibleInTree()) return;
            if (requested > 0 && !isHost && !requestedSeats)
            {
                if (!LocalPlayers.Editable || LocalPlayers.Count != HostCount) return;
                if (LocalPlayers.MyCount != 0) throw new InvalidOperationException("Client inherited host seats");
                requestedSeats = true;
                Log($"client add {LocalPlayers.SetCount(LocalCount)}");
                return;
            }
            if (screen.Lobby.Players.Count != requested + 2 || LocalPlayers.Count != requested ||
                LocalPlayers.MyCount != LocalCount || screen.Lobby.Players.Any(p => LocalPlayers.IsSeat(p.id) && !p.isReady)) return;
            if (requested == 0 && !lobbyChat)
            {
                lobbyChat = ExchangeLobbyChat(now);
                if (!lobbyChat) return;
            }
            if (isHost && !screen.Lobby.Players.Any(p => p.id == 2 && p.isReady)) return;
            CheckOwnership();
            if (shop) foreach (var slot in MySlots) Crew.Pause(slot, true);
            if (LocalCount > 0 && Crew.Models is not [{ Id: "mock" }])
                throw new InvalidOperationException("Peer test requires the offline mock model");
            var button = UiHelper.FindAll<NCharacterSelectButton>(screen).First(b => !b.IsRandom && !b.IsLocked);
            button.Select();
            Log($"roster={string.Join(",", screen.Lobby.Players.Select(p => $"{p.id}@{p.slotId}"))}");
            game.DebugSeedOverride = "SPIRECREW";
            var manager = CombatManager.Instance;
            manager.PlayerEndedTurn += (player, _) =>
                Log($"ended slot={LocalPlayers.Slot(player.NetId)} elapsed={Time.GetTicksMsec() - turnAt}ms");
            manager.AboutToSwitchToEnemyTurn += s =>
            {
                finished++;
                if (requested > 0)
                {
                    VerifyTurn();
                    if (finished == 3) foreach (var slot in MySlots) Crew.Pause(slot, true);
                }
                doneAt = Time.GetTicksMsec();
                var plays = manager.History.CardPlaysFinished.Select(e => e.CardPlay.Card).ToList();
                nCards = plays.Count(c => LocalPlayers.IsSeat(c.Owner.NetId));
                allPlayed = s.Players.All(p => plays.Any(c => c.Owner.NetId == p.NetId));
                Log($"checkpoint={finished} p={string.Join(",", s.Players.Select(p => $"{p.NetId}/{p.Creature.CurrentHp}/{p.Creature.Block}/{p.PlayerCombatState?.Energy}"))} enemies={string.Join(",", s.Enemies.Select(c => $"{c.CurrentHp}/{c.Block}"))} cards={string.Join(",", plays.Select(c => $"{c.Owner.NetId}-{c.Id.Entry}"))}");
                Log($"enemy transition #{finished} round={s.RoundNumber} elapsed={Time.GetTicksMsec() - turnAt}ms");
            };
            ready = true;
            Log($"ready host={isHost}");
            screen.Lobby.SetReady(true);
            // Exercise delivery while the client is still on character selection.
            if (!isHost) Wire.DelayUntil = now + 1500;
            return;
        }
        if (state == null || run.IsChangingRooms) return;
        if (state.Players.Count != requested + 2) throw new InvalidOperationException(
            $"Wrong run size, expected {requested+2}, got {string.Join(',',state.Players.Select(p=>p.NetId))}");
        if (shop)
        {
            if (selecting == null && state.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MapRoom && NMapScreen.Instance?.IsOpen == true)
                selecting = VisitShop(run, state);
            if (selecting is { IsCompleted:true })
            {
                selecting.GetAwaiter().GetResult();
                Quit(0, "shop completed");
            }
            return;
        }
        if (requested > 0) ObserveQueue();
        if (selecting is { IsCompleted: false }) return;
        if (selecting is { IsFaulted: true }) throw selecting.Exception!;
        if (overlay != null && SelectionHandlers.FirstOrDefault(h => h.ScreenType == overlay.GetType()) is { } handler)
        {
            Log($"{Role} selection {overlay.GetType().Name}");
            selecting = handler.HandleAsync(new MegaCrit.Sts2.Core.Random.Rng(42), CancellationToken.None);
            next = now + 500;
            return;
        }
        var me = LocalContext.GetMe(state)!;
        if (CombatManager.Instance.IsInProgress)
        {
            if (run.ActionQueueSynchronizer?.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                CombatManager.Instance.DebugOnlyGetState() is not { CurrentSide: CombatSide.Player } fight) return;
            if (control && !resumed) return;
            if (!said && (LocalCount == 0 || resumed))
            {
                CheckOwnership();
                foreach (var slot in MySlots) Crew.Rename(slot,$"夜航{slot}号");
                TeamChat.Send($"peer-test-{Role}");
                said = true;
                if (requested > 0)
                {
                    var prefs = CrewPanel.Prefs;
                    prefs.Chat = prefs.Danmaku = prefs.Bubbles = prefs.Speak = false;
                    CrewPanel.Update();
                    Log("all chat displays disabled after first combat message");
                }
            }
            if (combat != fight || round != fight.RoundNumber)
            {
                if (!checkedVote) throw new Exception("Missing confirmed map vote in team list");
                combat = fight;
                round = fight.RoundNumber;
                turnAt = now;
                submitted = false;
                attemptedCard = false;
                Log($"turn={round} players={state.Players.Count} enemies={string.Join(",", fight.Enemies.Select(c => c.CurrentHp))}");
            }
            if (!attemptedCard && now - turnAt >= 600)
            {
                attemptedCard = true;
                var enemy = fight.HittableEnemies.FirstOrDefault();
                var card = me.PlayerCombatState!.Hand.Cards.FirstOrDefault(c => c.CanPlay() && c.IsValidTarget(enemy));
                if (card != null)
                {
                    Log($"human-play={me.NetId}-{card.Id.Entry}");
                    run.ActionQueueSynchronizer!.RequestEnqueue(new PlayCardAction(card, enemy));
                }
            }
            if (!submitted && now - turnAt >= 4000 && !CombatManager.Instance.IsPlayerReadyToEndTurn(me))
            {
                submitted = true;
                Log($"human end turn={round} elapsed={now - turnAt}ms");
                foreach (var slot in Slots)
                    Log($"slot={slot} {Crew.Snapshot(slot)} error={Crew.Get(slot).Error}");
                run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, me.PlayerCombatState!.TurnNumber));
            }
            return;
        }
        if (overlay != null)
        {
            var proceed = UiHelper.FindAll<NProceedButton>(overlay).FirstOrDefault(Active);
            if (proceed != null) Click(proceed, "proceed");
            return;
        }
        if (NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } map)
        {
            // Leave the first ballot open until the client has seen the host's confirmed vote.
            if (!checkedVote)
            {
                var host=state.Players.Single(p=>p.NetId==1);
                if (RoomBots.ConfirmedDestination(host) is {} destination)
                {
                    CrewPanel.Update();
                    var row=NRun.Instance!.GlobalUi.MultiplayerPlayerContainer.GetChildren()
                        .OfType<NMultiplayerPlayerState>().Single(r=>r.Player==host);
                    var label=row.GetNode<Label>("CrewVote");
                    if (!label.Visible || !label.Text.StartsWith($"第{destination.coord.col+1}列"))
                        throw new Exception("Team vote label disagrees with the action queue");
                    Log($"PASS {Role} confirmed vote {label.Text}");
                    checkedVote=true;
                    if (!isHost) next=now+900;
                    return;
                }
                if (!isHost) return;
            }
            if (run.MapSelectionSynchronizer.GetVote(me) != null) return;
            var point = UiHelper.FindAll<NMapPoint>(map).FirstOrDefault(p => p.State == MapPointState.Travelable && p.IsEnabled);
            if (point != null)
            {
                Log($"vote {point.Point.coord}");
                map.OnMapPointSelectedLocally(point);
                next = now + 100;
            }
            return;
        }
        if (NEventRoom.Instance is { } room)
        {
            var option = UiHelper.FindAll<NEventOptionButton>(room).FirstOrDefault(b => Active(b) && !b.Option.IsLocked);
            if (option != null) Click(option, $"event {option.Event.Id.Entry} proceed={option.Option.IsProceed}");
            else if (UiHelper.FindFirst<NAncientEventLayout>(room)?.GetNodeOrNull<NButton>("%DialogueHitbox") is { } dialogue &&
                Active(dialogue)) Click(dialogue, "dialogue");
        }
    }

    private static bool Active(NButton b) => b.IsVisibleInTree() && b.IsEnabled;

    private static void Click(NButton button, string action)
    {
        Log(action);
        button.ForceClick();
        next = Time.GetTicksMsec() + 550;
    }
}


