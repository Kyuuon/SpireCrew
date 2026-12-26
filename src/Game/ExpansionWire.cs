using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace SpireCrew;

// Gameplay mod. All participants use the same field widths. No global patch to
// PacketReader/Writer: these changes apply only to the named packet fields.
[HarmonyPatch]
internal static class ExpansionWire
{
    // ClientLoadJoinResponseMessage already writes its participant count in a byte.
    public const int MaxParty = byte.MaxValue;

    private static readonly Dictionary<Type, (string Field, int OldBits, int Bits)> Fields = new()
    {
        [typeof(StartRunLobbyPlayer)] = ("Int", 2, 8),
        [typeof(LobbyBeginRunMessage)] = ("List", 3, 8),
        [typeof(ClientLobbyJoinResponseMessage)] = ("List", 3, 8),
        // Players, pets and monsters share one monotonically increasing uint ID.
        [typeof(NetPlayCardAction)] = ("UInt", 6, 32),
        [typeof(NetUsePotionAction)] = ("UInt", 6, 32),
        // Blitz can generate two relics per participant. Leave roundIndex alone.
        [typeof(NetPickRelicAction)] = ("Int", 8, 9)
    };

    [HarmonyTargetMethods]
    private static IEnumerable<MethodBase> Targets()
    {
        foreach (var type in Fields.Keys)
        {
            yield return AccessTools.Method(type, nameof(IPacketSerializable.Serialize));
            yield return AccessTools.Method(type, nameof(IPacketSerializable.Deserialize));
        }
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Widen(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var (field, oldBits, bits) = Fields[original.DeclaringType!];
        bool writing = original.Name == nameof(IPacketSerializable.Serialize);
        var codec = writing ? typeof(PacketWriter) : typeof(PacketReader);
        var operation = (writing ? "Write" : "Read") + field;
        var code = new List<CodeInstruction>(instructions);
        for (var i = 1; i < code.Count; i++)
        {
            if (code[i].operand is not MethodInfo method || method.DeclaringType != codec ||
                method.Name != operation || !code[i - 1].LoadsConstant(oldBits)) continue;
            // Action packets are also embedded in the game's combat replays.
            // The replay's own roster, read before its first event, determines
            // whether it needs expanded fields. No live run is needed to read it.
            if (typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.INetAction).IsAssignableFrom(original.DeclaringType))
            {
                code.Insert(i, new CodeInstruction(OpCodes.Ldc_I4, bits));
                code.Insert(i + 1, new CodeInstruction(OpCodes.Call,
                    AccessTools.Method(typeof(ExpansionReplay), nameof(ExpansionReplay.ActionBits))));
            }
            else
            {
                code[i - 1].opcode = OpCodes.Ldc_I4;
                code[i - 1].operand = bits;
            }
            return code;
        }
        throw new NotSupportedException($"SpireCrew 无法识别 {original.DeclaringType!.Name}.{original.Name} 的网络格式");
    }
}

[HarmonyPatch]
internal static class ExpansionReplay
{
    [ThreadStatic] private static CombatReplay? _replay;

    [HarmonyTargetMethods]
    private static IEnumerable<MethodBase> Targets()
    {
        yield return AccessTools.Method(typeof(CombatReplay), nameof(CombatReplay.Serialize));
        yield return AccessTools.Method(typeof(CombatReplay), nameof(CombatReplay.Deserialize));
    }

    [HarmonyPrefix]
    private static void Enter(CombatReplay __instance, out CombatReplay? __state)
    {
        __state = _replay;
        _replay = __instance;
    }

    [HarmonyFinalizer]
    private static void Leave(CombatReplay? __state) => _replay = __state;

    internal static int ActionBits(int normal, int expanded) =>
        _replay?.serializableRun?.Players?.Count <= 4 ? normal : expanded;
}
