#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $GameDir=$env:STS2_GAME_DIR,
    [ValidateRange(1,254)][int] $Bots=4,
    [ValidateRange(50,45000)][int] $HumanMs=10000,
    [switch] $Rooms,
    [switch] $Control,
    [switch] $Interface
)
$ErrorActionPreference='Stop'
if ($Interface -and ($Rooms -or $Bots -lt 2)) { throw 'Interface checks need a combat test with two or more agents.' }
$external=!$Interface -and !$Rooms -and !$Control
if ($external) { $node=(Get-Command node.exe -CommandType Application -TotalCount 1).Source }
$GameDir=& "$PSScriptRoot\game-path.ps1" $GameDir
$box=& "$PSScriptRoot\sandbox.ps1" -GameDir $GameDir
& "$PSScriptRoot\build.ps1" -GameDir $GameDir -Smoke
$tag=if($Control){"control-$Bots-$([int]$Rooms.IsPresent)"}elseif($Interface){"ui-$Bots"}elseif($Rooms){"rooms-$Bots"} else {"combat-$Bots-$HumanMs"}
$display=if($Interface -or $Control){'--windowed --position 8000,8000 -wpos 8000 8000'}else{'--headless'}
$variables=@{
    CREW_BOTS="$Bots"; CREW_HUMAN_MS="$HumanMs"; CREW_ROOMS=[int]$Rooms.IsPresent
    CREW_UI=[int]$Interface.IsPresent; CREW_CONTROL=[int]$Control.IsPresent
}
$seats=Join-Path $env:APPDATA 'SpireCrew08Sandbox\SpireCrew\seats-0.8.json'
$originalSeats=$null
if (Test-Path -LiteralPath $seats) { $originalSeats=[IO.File]::ReadAllBytes($seats) }
$proc=$null
$peer=$null
try {
    if ($null -ne $originalSeats) { Set-Content -LiteralPath $seats -Value '{}' -Encoding utf8NoBOM }
    if ($external) {
        $peerLog="$box\$tag-external.log"
        $peerError="$box\$tag-external.err"
        $peer=Start-Process -WindowStyle Hidden -FilePath $node -PassThru -WorkingDirectory (Split-Path -Parent $PSScriptRoot) -Environment $variables -ArgumentList 'tests/External.mjs' -RedirectStandardOutput $peerLog -RedirectStandardError $peerError
    }
    $proc=Start-Process -WindowStyle Hidden -FilePath "$box\SlayTheSpire2.exe" -PassThru -WorkingDirectory $box -Environment $variables -ArgumentList "$display --force-steam=off --max-fps 60 --audio-driver Dummy --log-file $tag-godot.log" -RedirectStandardOutput "$box\$tag.log" -RedirectStandardError "$box\$tag.err"
    $timer=[Diagnostics.Stopwatch]::StartNew()
    while (!$proc.WaitForExit(250)) {
        if ($null -ne $peer -and $peer.HasExited -and $peer.ExitCode -ne 0) { break }
        if ($timer.ElapsedMilliseconds -ge 205000) { throw "Sandbox timed out. Check $box\$tag.log" }
    }
    if ($null -ne $peer) {
        if (!$peer.WaitForExit(5000)) { throw "External peer did not exit after sandbox shutdown. Check $peerLog" }
        $peer.WaitForExit()
        $peerLines=@(Get-Content -LiteralPath $peerLog -Encoding utf8)
        $peerLines
        $count=3*$Bots
        $expected="PASS external sessions=$Bots turns=3 requests=$count replies=$count peak=$Bots"
        if ($peer.ExitCode -ne 0 -or $peerLines -cnotcontains $expected) {
            Get-Content -LiteralPath $peerError -Encoding utf8
            throw "External peer failed (exit $($peer.ExitCode)). Check $peerLog and $peerError"
        }
    }
    $proc.WaitForExit()
    $lines=Get-Content -LiteralPath "$box\$tag.log" -Encoding utf8
    $lines | Select-String 'CrewTest|^\[SpireCrew\]' | ForEach-Object Line
    if ($proc.ExitCode -ne 0 -or !($lines -match 'exit=0 PASS') -or
        (Select-String -LiteralPath "$box\$tag.err" -Pattern '\[SpireCrew\]|\[ERROR\]|Unhandled exception')) {
        throw "Smoke failed. Check $box\$tag.err"
    }
    if (!$Rooms){
        $metrics=$lines | Where-Object { $_.StartsWith('[SpireCrew] {') } | ForEach-Object { $_.Substring(12) | ConvertFrom-Json }
        $metrics | Group-Object kind | ForEach-Object {
            $stats=$_.Group | Measure-Object seconds -Average -Maximum
            '{0}: n={1} average={2:N3}s max={3:N3}s' -f $_.Name,$stats.Count,$stats.Average,$stats.Maximum
        }
        $nModel=@($metrics | Where-Object { $_.kind -eq 'inference' -and $_.detail -eq 'ok' }).Count
        Write-Output "Model replies: $nModel."
    }
} finally {
    foreach ($child in $proc,$peer) {
        if ($null -eq $child) { continue }
        try {
            if (!$child.HasExited) { $child.Kill(); [void]$child.WaitForExit(5000) }
        } catch { Write-Warning "Cleanup failed for process $($child.Id). $_" }
        finally { $child.Dispose() }
    }
    if ($null -ne $originalSeats) { [IO.File]::WriteAllBytes($seats,$originalSeats) }
    elseif ($Interface -and (Test-Path -LiteralPath $seats)) { Remove-Item -LiteralPath $seats }
}
