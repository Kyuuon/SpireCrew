using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// The transport, synchronizers and engine keep the original local ID. Only
// input and display methods explicitly marked by the UI adapters use Viewer.
[HarmonyPatch]
internal static class Manual
{
    private static Player? controlled;
    public static int Slot => controlled==null ? 0 : LocalPlayers.Slot(controlled.NetId);
    public static ulong Viewer => controlled?.NetId ?? LocalContext.NetId ?? 0;
    public static bool Controls(ulong id) => controlled?.NetId==id;

    private static ulong? NetId => controlled?.NetId ?? LocalContext.NetId;
    private static Player? GetMe(IPlayerCollection? state) => controlled==null ? LocalContext.GetMe(state) : state?.GetPlayer(Viewer);
    private static Player? GetMe(ICombatState? state) => controlled==null ? LocalContext.GetMe(state) : state?.GetPlayer(Viewer);
    private static Player? GetMe(IEnumerable<Player> players) => players.FirstOrDefault(IsMe);
    private static Creature? GetMe(IEnumerable<Creature> creatures) => creatures.FirstOrDefault(IsMe);
    private static bool IsMe(Player? player) => player!=null && player.NetId==NetId;
    private static bool IsMe(Creature? creature) => IsMe(creature?.Player);
    private static bool ContainsMe(IEnumerable<Player> players) => players.Any(IsMe);
    private static bool ContainsMe(IEnumerable<Creature> creatures) => creatures.Any(IsMe);
    private static bool IsMine(CardModel? card) => card is { IsMutable:true } && IsMe(card.Owner);
    private static bool IsMine(PotionModel? potion) => potion is { IsMutable:true } && IsMe(potion.Owner);
    private static bool IsMine(RelicModel? relic) => relic is { IsMutable:true } && IsMe(relic.Owner);
    private static bool IsMine(EventModel? item) => item is { IsMutable:true } && IsMe(item.Owner);

    public static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var code in instructions)
        {
            if (code.operand is MethodInfo m && m.DeclaringType==typeof(LocalContext) &&
                typeof(Manual).GetMethod(m.Name,BindingFlags.Static|BindingFlags.NonPublic,
                    m.GetParameters().Select(p=>p.ParameterType).ToArray()) is {} replacement)
                code.operand=replacement;
            yield return code;
        }
    }

    public static bool Switch(int slot)
    {
        if (QuickReload.Loading || slot == Slot || (slot != 0 && !SeatControl.CanControl(slot))) return false;
        if (slot != 0 && !LocalPlayers.Owns(slot))
        {
            if (Slot != 0 && !Switch(0)) return false;
            return SeatControl.Request(slot);
        }
        if (slot != 0 && !SeatControl.Drives(slot))
        {
            CrewPanel.Toast("该席位正在交接或已由队友接管，请先收回授权");
            return false;
        }
        if (Slot != 0 && !LocalPlayers.Owns(Slot) && !SeatControl.Return(Slot)) return false;
        return Apply(slot);
    }

    // Only enter a delegated view after the host has confirmed the transfer.
    internal static bool Apply(int slot)
    {
        if (RunManager.Instance.DebugOnlyGetState() is not { IsGameOver:false } run ||
            LocalContext.NetId is not ulong self || run.GetPlayer(self) is not {} human ||
            slot!=0 && !SeatControl.CanControl(slot)) return false;
        var to=slot==0 ? human : run.GetPlayer(LocalPlayers.Id(slot));
        var from=controlled ?? human;
        if (to==null || from==to) return false;
        ChoiceBots.ReleaseManual();
        if (controlled!=null)
        {
            var seat=Crew.Get(Slot);
            seat.Chat?.Cancel();
            seat.Paused=false;
            seat.Ready();
            Crew.Record(Slot,"已交还控制，按现在的局面继续");
        }
        else ParkOverlays();

        controlled=slot==0 ? null : to;
        if (controlled!=null)
        {
            var seat=Crew.Get(slot);
            seat.Chat?.Cancel();
            seat.StopDecision();
            seat.ReleaseInput();
            seat.Ready();
            Crew.Record(slot,"真人已接管");
        }
        CombatControl.Switch(from,to);
        MapControl.Switch(from,to);
        RoomControl.Switch(from,to);
        HudControl.Switch(from,to);
        if (controlled==null) RestoreOverlays();
        ActiveScreenContext.Instance.Update();
        CrewPanel.Changed();
        return true;
    }

    // Hide the original overlays without resolving their tasks, clearing
    // selections or changing any reserved choice ID.
    private static readonly AccessTools.FieldRef<NOverlayStack,List<IOverlayScreen>> Screens =
        AccessTools.FieldRefAccess<NOverlayStack,List<IOverlayScreen>>("_overlays");
    private static NOverlayStack? parkedStack;
    private static readonly List<IOverlayScreen> parked=[];
    private static void ParkOverlays()
    {
        if (NOverlayStack.Instance is not {} stack || stack.ScreenCount==0) return;
        parkedStack=stack;
        stack.HideOverlays();
        stack.HideBackstop();
        if (stack.Peek() is CanvasItem active) active.Hide();
        parked.AddRange(Screens(stack));
        Screens(stack).Clear();
    }


    public static void ParkHumanOverlay(IOverlayScreen screen)
    {
        if (controlled==null || NOverlayStack.Instance is not {} stack) return;
        var list=Screens(stack);
        if (!list.Contains(screen)) return;
        parkedStack=stack;
        bool active=stack.Peek()==screen;
        if (active) { stack.HideOverlays(); stack.HideBackstop(); }
        list.Remove(screen);
        if (screen is CanvasItem item) item.Hide();
        parked.Add(screen);
        if (active)
        {
            stack.ShowOverlays();
            if (stack.Peek()?.UseSharedBackstop==true) stack.ShowBackstop();
            ActiveScreenContext.Instance.Update();
        }
    }

    private static void RestoreOverlays()
    {
        if (parkedStack is {} stack && GodotObject.IsInstanceValid(stack) && NOverlayStack.Instance==stack)
        {
            Screens(stack).InsertRange(0,parked.Where(s=>s is Node n && GodotObject.IsInstanceValid(n) && n.IsInsideTree() && !n.IsQueuedForDeletion()));
            if (stack.Peek() is CanvasItem top && MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance?.IsOpen!=true) top.Show();
            stack.ShowOverlays();
            if (stack.Peek()?.UseSharedBackstop==true) stack.ShowBackstop();
        }
        parked.Clear();
        parkedStack=null;
    }

    public static void Reset()
    {
        controlled=null;
        parked.Clear();
        parkedStack=null;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(ActionQueueSynchronizer),nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static bool RouteInput(ActionQueueSynchronizer __instance,GameAction action)
    {
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction or UndoEndPlayerTurnAction or
            DiscardPotionGameAction or VoteForMapCoordAction or PickRelicAction or VoteToMoveToNextActAction)) return true;
        if (!LocalPlayers.IsSeat(action.OwnerId)) return true;
        if (!Controls(action.OwnerId) || !SeatControl.Drives(Slot)) return false;
        if (LocalPlayers.Hosting) CombatBots.Submit(__instance,action,action.OwnerId);
        else LocalPlayers.SendAs(action.OwnerId,new RequestEnqueueActionMessage {
            action=action.ToNetAction(), location=RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation
        });
        return false;
    }
}
