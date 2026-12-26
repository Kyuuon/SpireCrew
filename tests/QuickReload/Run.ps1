#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $GameDir = $env:STS2_GAME_DIR,
    [string] $WorkshopDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$GameDir = & "$root\scripts\game-path.ps1" $GameDir
if (!$WorkshopDir) {
    $steamapps = Split-Path -Parent (Split-Path -Parent $GameDir)
    $WorkshopDir = Join-Path $steamapps 'workshop\content\2868840'
}
$box = & "$root\scripts\sandbox.ps1" -GameDir $GameDir -Role QuickSL
foreach ($entry in @{ JmcModLib = '3747526103'; QuickSL = '3747539544' }.GetEnumerator()) {
    $source = Join-Path $WorkshopDir $entry.Value
    if (!(Test-Path -LiteralPath "$source\$($entry.Key).dll")) { throw "Missing $($entry.Key) in $source" }
    $target = New-Item -ItemType Directory -Path "$box\mods\$($entry.Key)" -Force
    Get-ChildItem -LiteralPath $source | Copy-Item -Destination $target.FullName -Recurse -Force
}
$dotnet = "$root\.tools\sdk\dotnet.exe"
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
$build = Join-Path $root '.tools\quickslbuild'
& $dotnet build "$root\SpireCrew.csproj" --nologo -v:q -c Release -o "$build\bin" "-p:GameDir=$GameDir" "-p:CrewTest=Smoke" "-p:BaseIntermediateOutputPath=$build\obj\"
if ($LASTEXITCODE -ne 0) { throw 'Failed to build QuickSL test.' }
New-Item -ItemType Directory -Path "$box\mods\SpireCrew" -Force | Out-Null
Copy-Item -LiteralPath "$root\SpireCrew.json","$build\bin\SpireCrew.dll" -Destination "$box\mods\SpireCrew" -Force
$variables = @{ CREW_QUICKSL='1'; CREW_BOTS='2'; CREW_HUMAN_MS='800'; CREW_ROOMS='0'; CREW_CONTROL='0'; CREW_UI='0' }
$proc = Start-Process -WindowStyle Hidden -FilePath "$box\SlayTheSpire2.exe" -PassThru -WorkingDirectory $box -Environment $variables `
    -ArgumentList '--headless --force-steam=off --max-fps 60 --audio-driver Dummy --log-file quicksl-godot.log' `
    -RedirectStandardOutput "$box\quicksl.log" -RedirectStandardError "$box\quicksl.err"
try {
    if (!$proc.WaitForExit(180000)) { throw "QuickSL timed out. Check $box\quicksl.log" }
    $proc.WaitForExit()
    $log = Get-Content -LiteralPath "$box\quicksl.log" -Encoding utf8
    $log | Select-String 'CrewTest|^\[SpireCrew\]|\[QuickSL v' | ForEach-Object Line
    if ($proc.ExitCode -ne 0 -or !($log -match 'exit=0 PASS') -or !($log -match 'QuickSL resumed #2 seats=2') -or
        (Select-String -LiteralPath "$box\quicksl.err" -Pattern '\[SpireCrew\]|\[ERROR\]|Unhandled exception')) {
        throw "QuickSL test failed. Check $box\quicksl.err and $box\quicksl.log"
    }
} finally {
    if (!$proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(5000) }
    $proc.Dispose()
}
