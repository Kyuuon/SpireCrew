using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

[HarmonyPatch]
internal static class ExpansionLayout
{
    // The room appends four named anchors, then immediately indexes a slot per
    // player. Supply the missing anchors before it creates any character nodes.
    [HarmonyPrefix, HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready))]
    private static void Campfire(NRestSiteRoom __instance, IRunState ____runState,
        List<Control> ____characterContainers)
    {
        int count = ____runState.Players.Count;
        if (count <= 4 || ____characterContainers.Count > 0 ||
            !____runState.Players.Any(p => LocalPlayers.IsSeat(p.NetId))) return;
        var background = __instance.GetNode<Control>("BgContainer");
        var anchors = Enumerable.Range(1, 4).Select(i => background.GetNode<Control>($"Character_{i}")).ToArray();
        float midX = anchors.Average(a => a.Position.X);
        float centerY = anchors.Average(a => a.Position.Y);
        float span = Math.Max(480f, anchors.Max(a => Math.Abs(a.Position.X - midX)));
        float direction = Math.Sign(anchors[0].Position.X - midX);
        if (direction == 0) direction = -1;

        int columns = Math.Max(2, (int)Math.Ceiling(Math.Sqrt(count * 0.75)));
        int rows = (count + columns * 2 - 1) / (columns * 2);
        float scale = Math.Min(2f / columns, 2f / rows);
        for (int i = 0; i < count; i++)
        {
            Control anchor;
            if (i < count - 4)
            {
                anchor = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
                background.AddChild(anchor);
                ____characterContainers.Add(anchor);
            }
            else anchor = anchors[i - (count - 4)];
            int row = i / 2 / columns;
            int col = i / 2 % columns;
            float side = i % 2 == 0 ? direction : -direction;
            float offset = 0.32f + (0.87f * col / (columns - 1));
            anchor.Position = new Vector2(midX + side * span * offset,
                centerY + ((rows - 1) / 2f - row) * 155f * scale);
            anchor.Scale = Vector2.One * scale;
            background.MoveChild(anchor, 0);
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerPlayerStateContainer), nameof(NMultiplayerPlayerStateContainer.Initialize))]
    private static void FitHealthBars(NMultiplayerPlayerStateContainer __instance, RunState runState)
    {
        // Six full rows fit between the relic bar and the default chat position.
        if (runState.Players.Count > 6 && runState.Players.Any(p => LocalPlayers.IsSeat(p.NetId)))
            __instance.Scale = Vector2.One * (6f / runState.Players.Count);
    }
}
