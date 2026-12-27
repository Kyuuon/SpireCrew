param(
    [Parameter(Mandatory)][string] $GameDir,
    [ValidateSet('Host','Client','QuickSL')][string] $Role
)
$ErrorActionPreference='Stop'
$tools=Join-Path (Split-Path -Parent $PSScriptRoot) '.tools'
$box=if ($Role) { Join-Path $tools "peer\$Role" } else { Join-Path $tools 'sandbox' }
$userDir=if ($Role) { "SpireCrew085Peer$Role" } else { 'SpireCrew085Sandbox' }
if (Get-Process SlayTheSpire2 -ErrorAction Ignore | Where-Object { $_.Path -eq "$box\SlayTheSpire2.exe" }) {
    throw "Sandbox already running: $box"
}

# Copy only the runtime. Never inherit the game's mods or user settings.
New-Item -ItemType Directory -Path $box -Force | Out-Null
if (!(Test-Path -LiteralPath "$box\SlayTheSpire2.exe") -or !(Test-Path -LiteralPath "$box\SlayTheSpire2.pck") -or
    !(Test-Path -LiteralPath "$box\data_sts2_windows_x86_64\sts2.dll") -or !(Test-Path -LiteralPath "$box\release_info.json") -or
    (Get-Content -LiteralPath "$box\release_info.json" -Raw) -ne (Get-Content -LiteralPath "$GameDir\release_info.json" -Raw)) {
    Get-ChildItem -LiteralPath $GameDir -File | Where-Object { $_.Extension -in '.exe','.pck','.dll' } | Copy-Item -Destination $box -Force
    Copy-Item -LiteralPath "$GameDir\data_sts2_windows_x86_64" -Destination $box -Force -Recurse
    Copy-Item -LiteralPath "$GameDir\release_info.json" -Destination $box -Force
}
@"
[application]
config/use_custom_user_dir=true
config/custom_user_dir_name="$userDir"
[debug]
file_logging/enable_file_logging=false
[display]
window/size/mode=0
[sentry]
config/dsn=""
"@ | Set-Content -LiteralPath "$box\override.cfg" -Encoding utf8NoBOM

$settings=Join-Path $env:APPDATA "$userDir\default\1"
New-Item -ItemType Directory -Path $settings -Force | Out-Null
if (!$Role -or !(Test-Path -LiteralPath "$settings\settings.save")) {
    '{"schema_version":8,"language":"zhs","mod_settings":{"mods_enabled":true},"skip_intro_logo":true,"seen_ea_disclaimer":true,"fullscreen":false,"volume_master":0,"window_size":{"X":1440,"Y":810}}' |
        Set-Content -LiteralPath "$settings\settings.save" -Encoding utf8NoBOM
}
$box
