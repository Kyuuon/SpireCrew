using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

// The room scene ships a fixed set of layouts indexed by relic count. Supply
// the missing grid before the game's own initialize, votes and navigation run.
[HarmonyPatch]
internal static class RoomTreasureLayout
{
    // Unlike remote humans, the bots do not stream mouse positions. Establish
    // their input states before the room both subscribes to StateAdded and adds
    // one hand per seat. A lazy first lookup there would add every bot twice.
    [HarmonyPrefix, HarmonyPatch(typeof(NHandImageCollection), nameof(NHandImageCollection.Initialize))]
    private static void BindSeats(IRunState runState)
    {
        foreach (var player in runState.Players)
            if (LocalPlayers.IsSeat(player.NetId)) RunManager.Instance.InputSynchronizer.GetScreenType(player.NetId);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.InitializeRelics))]
    private static void SupplyGrid(NTreasureRoomRelicCollection __instance, IRunState ____runState,
        List<Control> ____holderLayouts, Control ____relicContainer)
    {
        int count = RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics?.Count ?? 0;
        if (count <= ____holderLayouts.Count || !____runState.Players.Any(p => LocalPlayers.IsSeat(p.NetId))) return;

        var area = __instance.GetViewportRect();
        int cols = Math.Min(count, (int)Math.Ceiling(Math.Sqrt(count * 2.3)));
        int rows = (count + cols - 1) / cols;
        float scale = Math.Min(1f, Math.Min(area.Size.X * .82f / (174 * cols), area.Size.Y * .64f / (192 * rows)));
        var grid = new Control { Name = "SpireCrewRelics", MouseFilter = Control.MouseFilterEnum.Ignore };
        for (int i = 0; i < count; ++i)
        {
            int row = i / cols;
            int width = Math.Min(cols, count - row * cols);
            var center = new Vector2((i % cols - (width - 1) * .5f) * 174, (row - (rows - 1) * .5f) * 192);
            var holder = new NTreasureRoomRelicHolder {
                Size = new Vector2(136, 136), Position = (center - new Vector2(68, 68)) * scale,
                Scale = Vector2.One * scale
            };
            var votes = new NMultiplayerVoteContainer {
                Name = "MultiplayerVoteContainer", Position = new Vector2(48, 132),
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            holder.AddChild(votes);
            votes.Owner = holder;
            votes.UniqueNameInOwner = true;
            grid.AddChild(holder);
        }
        __instance.AddChild(grid);
        __instance.MoveChild(grid, ____relicContainer.GetIndex());
        grid.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.Center);

        // The layout lookup walks the list once, unhiding only the last index.
        // Fill the sparse gap with the already hidden layout, without creating
        // hundreds of scenes that would never be shown for this chest.
        while (____holderLayouts.Count < count) ____holderLayouts.Add(grid);
    }
}
