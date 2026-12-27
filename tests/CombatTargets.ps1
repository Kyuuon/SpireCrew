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
internal static class ChoiceBots { public static bool Busy(Player player) => false; }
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
            "{\"plays\":[[0,2],[1,7]]}", "{\"plays\":[[0,2.5]]}", "{\"plays\":[0]}"
        }) if (Parse(invalid, [before,self]) != null) throw new Exception("Bad plan accepted: " + invalid);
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
