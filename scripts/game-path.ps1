param([string]$GameDir)
if (!$GameDir) {
    $steam = (Get-ItemProperty -LiteralPath 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if ($steam) {
        $libraries = Get-Content -LiteralPath "$steam\steamapps\libraryfolders.vdf"
        foreach ($line in $libraries) {
            if ($line -match '"path"\s+"([^"]+)"') {
                $candidate = Join-Path ($Matches[1].Replace('\\','\')) 'steamapps\common\Slay the Spire 2'
                if (Test-Path -LiteralPath "$candidate\data_sts2_windows_x86_64\sts2.dll") { $GameDir=$candidate; break }
            }
        }
    }
}
if (!(Test-Path -LiteralPath "$GameDir\data_sts2_windows_x86_64\sts2.dll")) { throw 'Supply -GameDir with the Slay the Spire 2 install path.' }
(Resolve-Path -LiteralPath $GameDir).Path
