#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateRange(0,253)][int] $Bots = 6,
    [string] $GameDir = $env:STS2_GAME_DIR,
    [switch] $Control,
    [switch] $Shop,
    [ValidateSet('None','Compatibility','Full')] [string] $ModSet = 'None',
    [string] $WorkshopDir
)

$ErrorActionPreference = 'Stop'
if ($Control -and $Bots -lt 2) { throw 'Control needs at least one locally owned seat on each peer.' }
if ($Shop -and $Bots -lt 2) { throw 'Shop needs a seat on each peer.' }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$GameDir = & "$root/scripts/game-path.ps1" $GameDir
$peer = Join-Path $root '.tools/peer'
$dotnet = "$root/.tools/sdk/dotnet.exe"
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
& $dotnet build "$root/SpireCrew.csproj" --nologo -v:q -o "$peer/build" "-p:GameDir=$GameDir" "-p:CrewTest=Peer" "-p:BaseIntermediateOutputPath=$peer/intermediate/"
if ($LASTEXITCODE -ne 0) { throw 'Failed to build the peer test.' }

$roles = 'Host', 'Client'
foreach ($role in $roles) {
    $dir = & "$root/scripts/sandbox.ps1" -GameDir $GameDir -Role $role
    New-Item -ItemType Directory -Path "$dir/mods/SpireCrew" -Force | Out-Null
    Copy-Item -LiteralPath "$root/SpireCrew.json","$peer/build/SpireCrew.dll" -Destination "$dir/mods/SpireCrew" -Force
}

# Bots is the total across both peers. Model calls stay on the creating peer.
# The Peer build simulates the external agent in memory. Neither process
# connects to an external service.
$jobs = @()
$staged = @()
$variables = @{
    CREW_PIPE = [Guid]::NewGuid().ToString('N')
    CREW_BOTS = "$Bots"
    CREW_PEER_CONTROL = [int]$Control.IsPresent
    CREW_PEER_SHOP = [int]$Shop.IsPresent
}
try {
    if ($ModSet -ne 'None') {
        if (!$WorkshopDir) {
            $steamApps = Split-Path -Parent (Split-Path -Parent $GameDir)
            $WorkshopDir = Join-Path $steamApps 'workshop/content/2868840'
        }
        $items = @(3779807977L,3747602295L,3748331824L,3747526103L,3747539544L)
        if ($ModSet -eq 'Full') {
            $items += @(3777276296L,3747670133L,3749627968L,3810696310L,3816316338L,3798368044L,
                3747952763L,3747611326L,3747497501L,3747767062L,3747751411L,3748603697L,
                3783173082L,3863513063L,3863515822L)
        }
        foreach ($role in $roles) {
            foreach ($id in $items) {
                $fixture = New-Item -ItemType Directory -Path "$peer/$role/mods/Peer-$id"
                $staged += $fixture
                # One Workshop item ships four manifests. The recorded room had three enabled.
                Get-ChildItem -LiteralPath "$WorkshopDir/$id" -Force |
                    Where-Object { $_.Name -notlike 'OrchisNecrobinderSkinMod.*' } |
                    Copy-Item -Destination $fixture.FullName -Recurse
            }
        }
    }
    foreach ($role in $roles) {
        $dir = Join-Path $peer $role
        $jobs += Start-Process -WindowStyle Hidden -PassThru -FilePath "$dir/SlayTheSpire2.exe" -WorkingDirectory $dir -Environment $variables `
            -ArgumentList '--headless','--force-steam=off','--audio-driver','Dummy','--max-fps','60','--log-file','peer-godot.log' `
            -RedirectStandardOutput "$dir/peer.log" -RedirectStandardError "$dir/peer.err"
    }
    foreach ($job in $jobs) {
        if (!$job.WaitForExit(125000)) { throw "Game timed out, see $peer" }
    }
    $states = @{}
    $usage = @{}
    $sessions = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($role in $roles) {
        $log = Join-Path $peer "$role/peer.log"
        $err = Join-Path $peer "$role/peer.err"
        foreach ($entry in Select-String -LiteralPath $log -Pattern '\[CrewTest\].*session seat=(\d+) key=(.+)$') {
            if (!$sessions.Add($entry.Matches[0].Groups[2].Value)) {
                throw "Agent session reused across seats, see $log"
            }
        }
        $states[$role] = @(Select-String -LiteralPath $log -Pattern 'checkpoint=' |
            ForEach-Object { $_.Line -replace '^.*?checkpoint=', '' })
        $resultText = if ($Shop) { 'shop completed' } else { 'complete=3 ' }
        $result = Select-String -LiteralPath $log -Pattern "\[CrewTest\].*exit=0 $resultText"
        $expected = if ($Shop -and !$Control) { 2 } else { 3 }
        if (!$result -or $states[$role].Count -ne $expected) { throw "Incomplete test, see $log and $err" }
        $loaded = switch ($ModSet) { 'Full' {23} 'Compatibility' {6} default {1} }
        if (!(Select-String -LiteralPath $log -SimpleMatch "Loaded $loaded mods (")) { throw "Expected $loaded loaded mods, see $log" }
        # Godot also lists successful callers in the stack of another mod's warning.
        if (Select-String -LiteralPath $err -Pattern '^(\[ERROR\]|ERROR:|WARNING:).*?(PlayerMessage|Seat(Edit|Action|Control)Message)|synchronization.*mismatch|desync|^ERROR: System\.|Unhandled exception') {
            throw "Unexpected message or sync errors, see $err"
        }
        if ($Shop) {
            if ($ModSet -ne 'None' -and !(Select-String -LiteralPath $log -SimpleMatch 'PASS QuickSL with two peers')) {
                throw "No successful multiplayer reload, see $log"
            }
            Select-String -LiteralPath $log -Pattern '\[CrewTest\].*(PASS|checkpoint=|exit=)' | ForEach-Object { "$role $($_.Line)" }
            continue
        }
        $evidence = if ($Bots -eq 0) { 'human-only lobby=True combat=True models=0 inference=0' } else { 'owned=.*displays=off' }
        $checks = Select-String -LiteralPath $log -Pattern "\[CrewTest\].*$evidence"
        if (!$checks) { throw "Missing chat checks, see $log" }
        if ($Bots -gt 0) {
            $decisions = Select-String -LiteralPath $log -Pattern '\[CrewTest\].*model actions checked'
            if (!$decisions -or $checks.Line -notmatch ' tokens=(.+) displays=off') {
                throw "Missing model execution or token evidence, see $log"
            }
            $usage[$role] = $Matches[1]
            Write-Output "$role $($decisions.Line)"
            if ($Control) {
                $take = @(Select-String -LiteralPath $log -Pattern '\[CrewTest\].*controlled seat=(\d+) denied=(\d+) card=\S+ human=intact released=True')
                $again = @(Select-String -LiteralPath $log -Pattern '\[CrewTest\].*agent resumed seat=(\d+) turn=2')
                if ($take.Count -ne 1 -or $again.Count -ne 1 -or
                    $take[0].Matches[0].Groups[1].Value -ne $again[0].Matches[0].Groups[1].Value) {
                    throw "Missing takeover or hand-back verification, see $log"
                }
                Write-Output "$role $($take[0].Line)"
                Write-Output "$role $($again[0].Line)"
            }
        }
        Write-Output "$role $($checks.Line)"
        Write-Output "$role $($result.Line)"
    }
    if ($sessions.Count -ne $Bots) { throw "Expected $Bots distinct agent sessions, found $($sessions.Count)" }
    if ($jobs.ExitCode -ne 0 -or $usage.Host -cne $usage.Client -or
        (Compare-Object $states.Host $states.Client -CaseSensitive -SyncWindow 0)) {
        throw "Host and client diverged, see $peer"
    }
    if ($Shop) {
        Write-Output "PASS. $Bots concurrent removals, exact decks and cost, automatic recovery after invalid choices, cross-peer chat. Mod set: $ModSet."
        return
    } elseif ($Bots -eq 0) {
        Write-Output 'PASS. Both humans exchanged lobby and combat messages without loading models or running inference.'
    } elseif ($Control) {
        Write-Output "PASS. Each peer controlled one of $Bots seats, rejected the other peer's seat and restored the original hand. Both agents resumed in the same session."
    } else {
        Write-Output "PASS. $Bots separate agent sessions, forced map travel without inference, incremental action results, local chat, explicit pass, delayed replies and matching token totals."
    }
    Write-Output 'All seats played and move history, HP, block and energy matched across three rounds.'
} finally {
    foreach ($job in $jobs) {
        if (!$job.HasExited) { $job.Kill($true) }
        $job.Dispose()
    }
    foreach ($fixture in $staged) {
        $resolved = (Resolve-Path -LiteralPath $fixture.FullName).Path
        if ($fixture.Name -notmatch '^Peer-\d+$' -or $resolved -notin @(
            [IO.Path]::GetFullPath("$peer/Host/mods/$($fixture.Name)"),
            [IO.Path]::GetFullPath("$peer/Client/mods/$($fixture.Name)")
        )) { throw "Unexpected staging path $resolved" }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
