using namespace System.IO.Compression

[CmdletBinding()]
param(
    [string] $GameDir = $env:STS2_GAME_DIR,
    [switch] $Install,
    [switch] $Smoke
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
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
$manifest = Get-Content -LiteralPath $modFiles[1] -Raw | ConvertFrom-Json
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

function New-SpireCrewArchive([string]$Name, [string[]]$Sources, [string]$Prefix = '') {
    foreach ($file in $Sources) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing package file: $file" }
    }
    $path = "$root\dist\$Name.zip"
    $archive = [ZipArchive]::new([IO.File]::Create($path), [ZipArchiveMode]::Create)
    try {
        foreach ($file in $Sources) {
            $entry = $Prefix + [IO.Path]::GetFileName($file)
            [void][ZipFileExtensions]::CreateEntryFromFile($archive, $file, $entry)
        }
    } finally { $archive.Dispose() }
    Write-Output "$Name -> $path"
}

$playerFiles = @(
    "$root\player\start.cmd"
    "$root\player\start.mjs"
    "$root\player\cli.mjs"
    "$root\player\codex.mjs"
    "$root\player\server.mjs"
)
New-Item -ItemType Directory -Path "$root\dist" -Force | Out-Null
New-SpireCrewArchive -Name 'SpireCrew' -Sources $modFiles -Prefix 'SpireCrew/'
Copy-Item -LiteralPath "$root\dist\SpireCrew.zip" -Destination "$root\dist\SpireCrew-$built.zip" -Force
New-SpireCrewArchive -Name 'SpireCrew-Player' -Sources $playerFiles
Copy-Item -LiteralPath "$root\dist\SpireCrew-Player.zip" -Destination "$root\dist\SpireCrew-Player-$built.zip" -Force
if ($Install) { Copy-SpireCrewPackage "$GameDir\mods\SpireCrew" }
