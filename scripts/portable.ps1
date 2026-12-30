#Requires -Version 7.4
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$version=(Get-Content "$root/SpireCrew.json" -Raw | ConvertFrom-Json).version
$cache="$root/.tools/portable"
New-Item -ItemType Directory -Force $cache,"$root/dist" | Out-Null
function Get-PortableSource($file, $url, $digest) {
    $path=Join-Path $cache $file
    if (!(Test-Path -LiteralPath $path)) {
        curl.exe -fSL --retry 2 -o "$path.part" $url
        if ($LASTEXITCODE) { throw "Download failed: $url" }
        Move-Item -LiteralPath "$path.part" -Destination $path
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $digest) { throw "Unexpected download: $path" }
}
Get-PortableSource node.zip https://nodejs.org/dist/v24.24.0/node-v24.24.0-win-x64.zip 97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc
Get-PortableSource codex.tgz https://registry.npmjs.org/@openai/codex/-/codex-0.177.3-win32-x64.tgz F519573DB75B9A5174D8E28339E7A5D523C663AB5D66B1FDAEE822092324DCC3
$stage=New-Item -ItemType Directory "$cache/build-$([guid]::NewGuid())"
try {
    $player=New-Item -ItemType Directory "$stage/player"
    tar.exe -xf "$cache/node.zip" -C $player --strip-components 1 node-v24.24.0-win-x64/node.exe node-v24.24.0-win-x64/LICENSE
    if ($LASTEXITCODE) { throw 'Node extraction failed' }
    tar.exe -xf "$cache/codex.tgz" -C $player --strip-components 4 package/vendor/x86_64-pc-windows-msvc/bin/codex.exe
    if ($LASTEXITCODE) { throw 'Codex extraction failed' }
    foreach ($file in 'LICENSE','NOTICE') {
        Invoke-WebRequest "https://raw.githubusercontent.com/openai/codex/rust-v0.177.3/$file" -OutFile "$player/Codex-$file.txt"
    }
    Copy-Item "$root/player/*.mjs","$root/player/smol-toml.cjs" -Destination $player
    Copy-Item "$root/player/gateways.cmd" -Destination $stage
    Get-Content "$PSScriptRoot/portable.cmd" | Set-Content "$stage/start.cmd" -Encoding utf8NoBOM
    $zip="$root/dist/SpireCrew-Player-$version-win-x64.zip"
    Compress-Archive -Path "$stage/*" -DestinationPath $zip -Force
    Get-Item $zip
} finally {
    if ($stage.Parent.FullName -eq (Resolve-Path $cache).Path) { Remove-Item -LiteralPath $stage.FullName -Recurse -Force }
}
