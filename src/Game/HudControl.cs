using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

[HarmonyPatch]
internal static class HudControl
{
    [HarmonyTargetMethods]
    private static IEnumerable<MethodBase> Targets()
    {
        yield return AccessTools.Method(typeof(AscensionHelper), nameof(AscensionHelper.GetPortraitHoverTip));
        yield return AccessTools.Method(typeof(NPotionContainer), nameof(NPotionContainer.Initialize));
        yield return AccessTools.Method(typeof(NPotionContainer), nameof(NPotionContainer.AnimatePotion));
        // The sole IsMe checks here re-enable the visible holder after cancellation.
        yield return AccessTools.Method(typeof(UsePotionAction), "CancelAction");
        yield return AccessTools.Method(typeof(DiscardPotionGameAction), "CancelAction");
        yield return AccessTools.Method(typeof(NRelicInventory), nameof(NRelicInventory.Initialize));
        yield return AccessTools.Method(typeof(NRelicInventory), nameof(NRelicInventory.AnimateRelic));
        yield return AccessTools.Method(typeof(NRelicInventory), "Remove");
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions) =>
        Manual.Redirect(instructions);

    private static T Handler<T>(Node node, string name) where T : Delegate =>
        AccessTools.Method(node.GetType(), name).CreateDelegate<T>(node);

    private static void Remove(Node node)
    {
        node.GetParent().RemoveChild(node);
        node.QueueFree();
    }

    public static void Switch(Player from, Player to)
    {
        if (NRun.Instance?.GlobalUi is not { } ui || to.RunState is not RunState run) return;
        var bar = ui.TopBar;
        // These controls subscribe on Initialize and normally keep the same player for the run.
        var hp = Handler<Action<int, int>>(bar.Hp, "UpdateHealth");
        from.Creature.CurrentHpChanged -= hp;
        from.Creature.MaxHpChanged -= hp;
        bar.Hp.Initialize(to);
        var cards = Handler<Action>(bar.Deck, "OnPileContentsChanged");
        from.Deck.CardAddFinished -= cards;
        from.Deck.CardRemoveFinished -= cards;
        bar.Deck.Initialize(to);
        from.GoldChanged -= Handler<Action>(bar.Gold, "UpdateGold");
        AccessTools.Field(bar.Gold.GetType(), "_additionalGold").SetValue(bar.Gold, 0);
        bar.Gold.Initialize(to);
        if (bar.Portrait.GetChildCount() > 0) Remove(bar.Portrait.GetChild(-1));
        bar.Portrait.Initialize(to);
        bar.PortraitTip.Initialize(run);

        var relicChanged = Handler<Action<RelicModel>>(bar, "OnRelicsUpdated");
        var slotsChanged = Handler<Action<int>>(bar, "MaxPotionsChanged");
        from.RelicObtained -= relicChanged;
        from.RelicRemoved -= relicChanged;
        from.MaxPotionCountChanged -= slotsChanged;
        AccessTools.Field(typeof(NTopBar), "_player").SetValue(bar, to);
        to.RelicObtained += relicChanged;
        to.RelicRemoved += relicChanged;
        to.MaxPotionCountChanged += slotsChanged;

        // Native Initialize rebinds events but only appends holders.
        var belt = bar.PotionContainer;
        var unfocus = Handler<Action<NPotionHolder>>(belt, "OnPotionHolderUnfocused");
        foreach (var holder in belt.Holders) { unfocus(holder); Remove(holder); }
        ((List<NPotionHolder>)belt.Holders).Clear();
        belt.Initialize(run);
        var relics = ui.RelicInventory;
        foreach (var holder in relics.RelicNodes) Remove(holder);
        ((List<NRelicInventoryHolder>)relics.RelicNodes).Clear();
        relics.Initialize(run);
        Callable.From(bar.UpdateNavigation).CallDeferred();
    }
}

// RelicCmd plays the reveal animation only for the underlying local identity.
[HarmonyPatch(typeof(NRelicInventory), "OnRelicObtained")]
internal static class HudRelicReveal
{
    [HarmonyPostfix]
    private static void Reveal(NRelicInventory __instance, RelicModel relic)
    {
        if (Manual.Controls(relic.Owner.NetId)) __instance.AnimateRelic(relic);
    }
}
