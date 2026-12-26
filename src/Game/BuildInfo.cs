using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;

namespace SpireCrew;

// Let the game's mod mismatch handling stop incompatible peers before the lobby.
// The module ID belongs to the assembly already in memory, even during Steam updates.
[HarmonyPatch(typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault))]
internal static class BuildInfo
{
    private static readonly string Version=typeof(BuildInfo).Assembly.GetName().Version!.ToString(3);
    private static readonly string Module=typeof(BuildInfo).Module.ModuleVersionId.ToString("N");
    public static string Full => Version+"+"+Module;
    public static string Display => Version+" · "+Module[..8];

    private static void Postfix(ref PeerVersionInfo __result)
    {
        if (__result.gameplayAffectingMods is not {} mods) return;
        int index=mods.FindIndex(name=>name.StartsWith("SpireCrew-",StringComparison.Ordinal));
        if (index>=0) mods[index]="SpireCrew-"+Full;
    }
}
