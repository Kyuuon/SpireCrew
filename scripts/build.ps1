using namespace System.IO.Compression

[CmdletBinding()]
param(
    [string] $GameDir = $env:STS2_GAME_DIR,
    [switch] $Install,
    [switch] $Smoke,
    [switch] $PlayerOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath "$root\SpireCrew.json" -Raw | ConvertFrom-Json

function New-SpireCrewArchive([string]$Name, [string]$Version, [string[]]$Sources, [string]$Prefix = '') {
    foreach ($file in $Sources) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing package file: $file" }
    }
    New-Item -ItemType Directory -Path "$root\dist" -Force | Out-Null
    $path = "$root\dist\$Name.zip"
    $archive = [ZipArchive]::new([IO.File]::Create($path), [ZipArchiveMode]::Create)
    try {
        foreach ($file in $Sources) {
            $entry = $Prefix + [IO.Path]::GetFileName($file)
            [void][ZipFileExtensions]::CreateEntryFromFile($archive, $file, $entry)
        }
    } finally { $archive.Dispose() }
    Copy-Item -LiteralPath $path -Destination "$root\dist\$Name-$Version.zip" -Force
    Write-Output "$Name $Version -> $path"
}

function New-SpireCrewPlayerArchive {
    $playerFiles = @(
        "$root\player\start.cmd"
        "$root\player\start.mjs"
        "$root\player\gateways.cmd"
        "$root\player\gateways.mjs"
        "$root\player\smol-toml.cjs"
        "$root\player\cli.mjs"
        "$root\player\codex.mjs"
        "$root\player\server.mjs"
    )
    New-SpireCrewArchive -Name 'SpireCrew-Player' -Version "$($manifest.version)-gateway" -Sources $playerFiles
}

if ($PlayerOnly) {
    if ($Install -or $Smoke) { throw 'PlayerOnly cannot be combined with Install or Smoke.' }
    New-SpireCrewPlayerArchive
    return
}

$GameDir = & "$PSScriptRoot\game-path.ps1" $GameDir
if ($Smoke -and $Install) { throw 'A sandbox test build cannot be installed.' }
$version = (Get-Content -LiteralPath "$GameDir\release_info.json" -Raw | ConvertFrom-Json).version
if ($version -ne 'v0.115.0') { Write-Warning "Built for v0.115.0, found $version. Verify compatibility before playing." }
$dotnet = "$root\.tools\sdk\dotnet.exe"
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet=(Get-Command dotnet.exe).Source }
$config = if ($Smoke) { 'Debug' } else { 'Release' }
$suite = if ($Smoke) { 'Smoke' } else { '' }
& $dotnet build "$root\SpireCrew.csproj" --nologo -v:q -c $config "-p:GameDir=$GameDir" "-p:CrewTest=$suite"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$modFiles = "$root\bin\$config\net9.0\SpireCrew.dll","$root\SpireCrew.json"
$built = [Reflection.AssemblyName]::GetAssemblyName($modFiles[0]).Version.ToString(3)
if ($built -ne $manifest.version) { throw "DLL $built and manifest $($manifest.version) disagree." }
function Copy-SpireCrewPackage([string]$Target) {
    New-Item -ItemType Directory -Path $Target -Force | Out-Null
    Copy-Item -LiteralPath $modFiles -Destination $Target -Force
}
if ($Smoke) {
    Copy-SpireCrewPackage "$root\.tools\sandbox\mods\SpireCrew"
    return
}

New-SpireCrewArchive -Name 'SpireCrew' -Version $built -Sources $modFiles -Prefix 'SpireCrew/'
New-SpireCrewPlayerArchive
if ($Install) { Copy-SpireCrewPackage "$GameDir\mods\SpireCrew" }
