using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// Pace submissions only. Animation and effect timing belong to the game.
internal static class Pacing
{
    internal static bool HumansDone(RunState? state)
    {
        if (state == null || !CombatManager.Instance.IsInProgress) return false;
        foreach (var player in state.Players)
            if (!LocalPlayers.IsSeat(player.NetId) && player.Creature.IsAlive &&
                CombatManager.Instance.IsPartOfPlayerTurn(player) &&
                !CombatManager.Instance.IsPlayerReadyToEndTurn(player)) return false;
        return true;
    }
}
