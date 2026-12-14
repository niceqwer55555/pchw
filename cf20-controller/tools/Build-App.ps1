param(
    [string]$Python = 'python',
    [string]$BuildDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $BuildDir) { $BuildDir = Join-Path $root '.build\app' }
[void](New-Item -Path $BuildDir -ItemType Directory -Force)
$BuildDir = (Resolve-Path -LiteralPath $BuildDir).Path
$dist = Join-Path $BuildDir 'dist'
$work = Join-Path $BuildDir 'work'
$src = Join-Path $root 'src'
if (-not (Test-Path -LiteralPath (Join-Path $root 'driver\cf20vive\bin\win64\driver_cf20vive.dll') -PathType Leaf)) {
    throw 'Build the Vive driver with tools/Build-Driver.ps1 first.'
}
if (-not (Test-Path -LiteralPath (Join-Path $root 'third_party\vigem\ViGEmClient.dll') -PathType Leaf)) {
    throw 'Run python tools/fetch_deps.py vigem first.'
}
[void](New-Item -Path $work -ItemType Directory -Force)
$app = Join-Path $dist 'CF20-Controller'
if (Test-Path -LiteralPath $app) { throw 'This build output already exists. Choose a new BuildDir.' }

& $Python -m PyInstaller --noupx --onedir --windowed --name CF20-Controller --paths $src --collect-submodules winrt --hidden-import bleak.backends.winrt.client --hidden-import bleak.backends.winrt.scanner --distpath $dist --workpath $work --specpath $work (Join-Path $src 'main.py')
if ($LASTEXITCODE -ne 0) { throw "Application packaging failed with exit code $LASTEXITCODE." }
[void](New-Item -Path (Join-Path $app 'driver') -ItemType Directory)
Copy-Item -LiteralPath (Join-Path $root 'driver\cf20vive') -Destination (Join-Path $app 'driver') -Recurse
Copy-Item -LiteralPath (Join-Path $root 'third_party') -Destination $app -Recurse
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $app
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $app
Get-Item -LiteralPath (Join-Path $app 'CF20-Controller.exe') | Select-Object FullName, Length
