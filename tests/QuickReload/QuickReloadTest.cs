using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// Runs inside the actual multiplayer game with the installed QuickSL and
// JmcModLib. Only the host transport and external model replies are fixtures.
internal static class QuickReloadTest
{
    public static readonly bool Enabled = OS.GetEnvironment("CREW_QUICKSL") == "1";
    private static Task? reload;
    private static RunState? previous;
    private static PlayerSeat? oldSeat;
    private static CancellationTokenSource? chat;
    private static int completed;

    public static bool Step(RunManager game, RunState state)
    {
        if (completed == 2) return false;
        if (reload != null)
        {
            if (!reload.IsCompleted) return true;
            reload.GetAwaiter().GetResult();
            if (state == previous || QuickReload.Loading || Crew.NeedsApproval ||
                !game.RunLobby!.PlayerIds.ToHashSet().SetEquals(state.Players.Select(p => p.NetId)))
                throw new Exception("QuickSL lost roster, failed to replace run or lost local permission");
            var seat = Crew.Get(1);
            if (seat.Id != oldSeat!.Id || seat.Session == oldSeat.Session || seat.Tokens < oldSeat.Tokens ||
                seat.Alias != oldSeat.Alias || !chat!.IsCancellationRequested || !Crew.Paused(2))
                throw new Exception("QuickSL reused stale session or lost seat metadata");
            chat.Dispose();
            Crew.Pause(2, false);
            reload = null;
            GD.Print($"[CrewTest] QuickSL resumed #{++completed} seats={LocalPlayers.Count}");
            return true;
        }
        if (NGame.Instance!.Transition.InTransition) return true;
        previous = state;
        Crew.Pause(2, true);
        oldSeat = Crew.Get(1);
        oldSeat.Chat = chat = new CancellationTokenSource();
        var service = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "QuickSL")
            .GetType("QuickSL.Core.QuickSlService", throwOnError: true)!;
        reload = (Task)service.GetMethod("RequestQuickSlAsync")!.Invoke(null, null)!;
        return true;
    }
}
