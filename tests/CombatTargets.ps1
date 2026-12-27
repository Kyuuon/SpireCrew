# Run with PowerShell 7.5+ and the .NET 9 reference pack. Nothing is emitted to disk.
param([string] $GameDir)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$GameDir) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $root 'SpireCrew.csproj') -Raw)
    $GameDir = $project.Project.PropertyGroup[0].GameDir.InnerText
}
$data = Join-Path $GameDir 'data_sts2_windows_x86_64'
$pack = Get-Item (Join-Path $root '.tools/sdk/packs/Microsoft.NETCore.App.Ref/9.*/ref/net9.0') |
    Sort-Object FullName -Descending | Select-Object -First 1
if (!$pack) { throw 'Missing local .NET 9 reference pack' }
Add-Type -AssemblyName Microsoft.CodeAnalysis.CSharp
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach ($file in Get-ChildItem -LiteralPath $pack.FullName -Filter '*.dll') {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($file.FullName))
}
foreach ($name in '0Harmony.dll','GodotSharp.dll','sts2.dll') {
    $path = Join-Path $data $name
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($path))
    [void][Reflection.Assembly]::LoadFrom($path)
}

# Isolate CombatBots from network, inference, and other agents.
$checks = @'
global using System;
global using System.Collections.Generic;
global using System.Linq;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Entities.Players;
using static SpireCrew.CombatBots;
namespace SpireCrew;
internal static class LocalPlayers {
    public static bool Owns(int slot) => false;
    public static bool IsSeat(ulong id) => false;
    public static bool Hosting => false;
    public static int Slot(ulong id) => 0;
    public static void SendAs(ulong id, INetMessage message) => throw new Exception();
}
internal static class SeatActions { public static bool Busy(ulong id) => false; }
internal static class SeatControl { public static bool Drives(int slot) => true; }
internal static class Pacing { public static bool HumansDone(MegaCrit.Sts2.Core.Runs.RunState? run) => false; }
internal static class SpireCrewMod { public static void Warn(string source,Exception ex) => throw ex; }
internal static class Manual { public static bool Controls(ulong id) => false; }
internal static class ChoiceBots {
    public static bool Busy(Player player) => false;
    public static void Preselect(Player player, object source, object[]? targets = null, string? alternativeId = null) {}
    public static void ClearPreselect(Player player) {}
}
internal static class Crew {
    public sealed class Seat { public void Ready() => throw new Exception(); }
    public static Seat Get(int i) => throw new Exception();
    public static void Status(int i, string s) => throw new Exception();
    public static void Fail(int i, string s) => throw new Exception();
    public static bool Paused(int i) => false;
    public static (int StartDelayMs, int PlayDelayMs, bool ViewHands) Config(int i) => (3000,600,false);
    public static void TurnEnded(int slot, double seconds) => throw new Exception();
    public static void Record(int i, string fact) => throw new Exception();
    public static void CancelDecision(int i, object source) => throw new Exception();
    public static string PlayerName(Player p) => throw new Exception();
    public static void TeamActed(Player actor,string fact) => throw new Exception();
    public static bool Revisit(int i,object source) => throw new Exception();
    public sealed record Batch<T>(Queue<T> Steps,Decision Answer);
    public sealed record Decision(string Next,System.Text.Json.JsonElement Action) {
        public void Accept(int i) => throw new Exception();
        public void Complete(int i,bool closed=false) => throw new Exception();
    }
    public static bool Decide(int i,object source,string kind,Func<string> describe,string[] next,out Decision action,bool keep=false,Func<System.Text.Json.JsonElement,bool>? idle=null) => throw new Exception();
}
public static class TargetChecks {
    private static Queue<(int,int)>? Parse(string? text, Option[] options) {
        if (string.IsNullOrEmpty(text)) return null;
        try { return CombatBots.Parse(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(text),options); }
        catch (System.Text.Json.JsonException) { return null; }
    }
    public static void Run() {
        // Only IDs and playability matter. No game entities need construction.
        var before = new Option(null!, new() { [2]=null, [7]=null }, true);
        var after = new Option(null!, new() { [7]=null }, true);
        var self = new Option(null!, new() { [-1]=null }, true);
        var locked = before with { Playable=false };
        var two = before with { Cost=2, Energy=2 };
        if (!two.NewOpportunity([locked]) || !(two with { Cost=1 }).NewOpportunity([two]) ||
            !(two with { Energy=3 }).NewOpportunity([two]) || !(before with { StarCost=1, Stars=2 }).NewOpportunity([before with { StarCost=1, Stars=1 }]))
            throw new Exception("Failed to detect resources or discount on an existing card");
        if (two.NewOpportunity([two]) || locked.NewOpportunity([two]) ||
            (two with { Targets=new() }).NewOpportunity([locked]) || (before with { Energy=4 }).NewOpportunity([before]))
            throw new Exception("Unchanged, inaccessible or resource-independent card retriggered the turn");
        const string answer = "{\"plays\":[[0,2],[1,-1]]}";
        var plan = Parse(answer, [before,self]);
        if (plan?.Count != 2 || plan.Dequeue() != (0,2) || plan.Dequeue() != (1,-1))
            throw new Exception("Ordered plan lost the selected target");
        if (!before.TryTarget(2,out _) || after.TryTarget(2,out _) || !after.TryTarget(7,out _))
            throw new Exception("Stale target silently changed to a surviving enemy");
        if (Parse(answer, [after,self]) != null || Parse(answer, [locked,self]) != null)
            throw new Exception("Invalid target or unplayable first move accepted");
        if (Parse("{\"plays\":[[0,7]]}", [after])?.Dequeue() != (0,7))
            throw new Exception("Fresh plan cannot explicitly choose the survivor");
        if (Parse("{\"plays\":[]}", [])?.Count != 0 || Parse("{\"plays\":[]}", [before])?.Count != 0)
            throw new Exception("Model's explicit end-turn decision rejected");
        foreach (var invalid in new string?[] {
            null, "", "[]", "{}", "null", "{\"plays\":null}", "{\"plays\":[]} extra",
            "{\"plays\":[],\"plays\":[]}", "{\"plays\":[[0,2],[0,7]]}",
            "{\"plays\":[[0,-1]]}", "{\"plays\":[[1,2]]}", "{\"plays\":[[2,2]]}",
            "{\"plays\":[[0,2],[1,7]]}", "{\"plays\":[[0,2.5]]}", "{\"plays\":[0]}",
            "{\"plays\":[],\"picks\":\"bad\"}"
        }) if (Parse(invalid, [before,self]) != null) throw new Exception("Bad plan accepted: " + invalid);

        var genCard = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.BladeDance));
        var handCard = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.Survivor));
        var dumpCard = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeSilent));
        var shivProto = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.Shiv));
        var optDump = new Option(dumpCard, new() { [2]=null }, true);
        var optSurv = new Option(handCard, new() { [-1]=null }, true);
        var optDance = new Option(genCard, new() { [-1]=null }, true);
        var optShiv1 = new Option(shivProto, new() { [2]=null }, false, Generator: genCard, GeneratorIndex: 2);
        var optShiv2 = new Option(shivProto, new() { [2]=null }, false, Generator: genCard, GeneratorIndex: 2);
        Option[] silentOpts = [optDump, optSurv, optDance, optShiv1, optShiv2];
        if (Parse("{\"plays\":[[3,2]]}", silentOpts) != null || Parse("{\"plays\":[[1,-1],[3,2]]}", silentOpts) != null)
            throw new Exception("Accepted generated Shiv before its generator card");
        var comboJson = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            "{\"undoEnd\":false,\"plays\":[[1,-1],[2,-1],[3,2],[4,2]],\"picks\":[[1,0]]}");
        var comboPlan = CombatBots.Parse(comboJson, silentOpts);
        if (comboPlan?.Count != 4) throw new Exception("Rejected valid Survivor + BladeDance + Shivs single-batch plan");
        var parsedPicks = CombatBots.ParsePicks(comboJson, silentOpts, comboPlan);
        if (parsedPicks.Count != 1 || parsedPicks[1].Length != 1 || !ReferenceEquals(parsedPicks[1][0], dumpCard))
            throw new Exception("Failed to bind Survivor discard pick to Strike");
        var badPickJson = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            "{\"plays\":[[0,2],[1,-1]],\"picks\":[[1,0]]}");
        var badPickPlan = CombatBots.Parse(badPickJson, silentOpts)!;
        if (CombatBots.ParsePicks(badPickJson, silentOpts, badPickPlan).Count != 0)
            throw new Exception("Allowed preselecting an already-played card for later discard");

        var refine = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.RefineBlade));
        var wrought = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.WroughtInWar));
        var summon = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.SummonForth));
        var blade = (MegaCrit.Sts2.Core.Models.CardModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.SovereignBlade));
        Option[] regentTurn1 = [
            new Option(refine, new() { [-1]=null }, true, Cost: 1),
            new Option(wrought, new() { [2]=null }, true, Cost: 1),
            new Option(summon, new() { [-1]=null }, true, Cost: 1),
            new Option(blade, new() { [2]=null }, false, Cost: 2, Generator: refine, GeneratorIndex: 0),
            new Option(blade, new() { [2]=null }, false, Cost: 2, Generator: wrought, GeneratorIndex: 1),
            new Option(blade, new() { [2]=null }, false, Cost: 2, Generator: summon, GeneratorIndex: 2)
        ];
        // Forge + Forge + single SovereignBlade swing works in one batch.
        if (Parse("{\"plays\":[[0,-1],[1,2],[3,2]]}", regentTurn1)?.Count != 3)
            throw new Exception("Rejected Forge + Forge + SovereignBlade single-batch plan");
        // Two non-SummonForth Forge cards cannot play SovereignBlade twice in one batch.
        if (Parse("{\"plays\":[[0,-1],[3,2],[1,2],[4,2]]}", regentTurn1) != null)
            throw new Exception("Accepted duplicate SovereignBlade play without SummonForth recall");
        // Forge -> swing SovereignBlade -> SummonForth recall -> swing SovereignBlade again works!
        if (Parse("{\"plays\":[[0,-1],[3,2],[2,-1],[5,2]]}", regentTurn1)?.Count != 4)
            throw new Exception("Rejected valid Forge -> SovereignBlade -> SummonForth -> SovereignBlade double swing");

        Option[] regentBladeInHand = [
            new Option(blade, new() { [2]=null }, true, Cost: 2),
            new Option(summon, new() { [-1]=null }, true, Cost: 1),
            new Option(blade, new() { [2]=null }, false, Cost: 2, Generator: summon, GeneratorIndex: 1)
        ];
        if (Parse("{\"plays\":[[0,2],[1,-1],[2,2]]}", regentBladeInHand)?.Count != 3)
            throw new Exception("Rejected in-hand SovereignBlade -> SummonForth -> recalled SovereignBlade double swing");
        if (Parse("{\"plays\":[[1,-1],[0,2],[2,2]]}", regentBladeInHand) != null ||
            Parse("{\"plays\":[[1,-1],[2,2],[0,2]]}", regentBladeInHand) != null)
            throw new Exception("Accepted playing both in-hand and virtual recalled SovereignBlade after one SummonForth");
    }
}
'@

$source = Get-Content -Raw -LiteralPath (Join-Path $root 'src/Agents/CombatBots.cs')
$trees = [Microsoft.CodeAnalysis.SyntaxTree[]] @(
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($checks)
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
)
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$build = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('CheckCombat', $trees, $refs, $options)
$stream = [IO.MemoryStream]::new()
$result = $build.Emit($stream)
if (!$result.Success) {
    $result.Diagnostics | Where-Object Severity -eq 'Error' | ForEach-Object { $_.ToString() }
    throw 'Failed to compile CombatBots'
}
$assembly = [Reflection.Assembly]::Load($stream.ToArray())
$assembly.GetType('SpireCrew.TargetChecks').GetMethod('Run').Invoke($null, $null)
Write-Output 'PASS ordered plan, stale target, explicit replacement, assistance, discount, unplayable card, pass, invalid replies'
