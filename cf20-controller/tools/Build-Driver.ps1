param(
    [Parameter(Mandatory = $true)][string]$Zig,
    [string]$Python = 'python',
    [string]$BuildDir
)

$ErrorActionPreference = 'Stop'
$zig = (Get-Command $Zig -ErrorAction Stop).Source
$root = Split-Path -Parent $PSScriptRoot
if (-not $BuildDir) { $BuildDir = Join-Path $root '.build\driver' }
[void](New-Item -Path $BuildDir -ItemType Directory -Force)
$BuildDir = (Resolve-Path -LiteralPath $BuildDir).Path
$native = Join-Path $root 'driver\native'
$bin = Join-Path $root 'driver\cf20vive\bin\win64'
[void](New-Item -Path $bin -ItemType Directory -Force)
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $BuildDir 'zig-global-cache'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $BuildDir 'zig-local-cache'

function Ensure-Exit([string]$Step) {
    if ($LASTEXITCODE -ne 0) { throw "$Step failed with exit code $LASTEXITCODE." }
}

$header = Join-Path $root 'third_party\openvr\openvr_driver.h'
if (-not (Test-Path -LiteralPath $header -PathType Leaf)) { throw 'Run python tools/fetch_deps.py openvr first.' }
& $Python (Join-Path $PSScriptRoot 'prepare_openvr.py') $header (Join-Path $BuildDir 'openvr_driver_abi.h')
Ensure-Exit 'OpenVR header preparation'

foreach ($library in @('ws2_32', 'kernel32')) {
    & $zig dlltool -m 'i386:x86-64' -d (Join-Path $native "$library.def") -l (Join-Path $BuildDir "$library.lib")
    Ensure-Exit "Import library $library"
}

$object = Join-Path $BuildDir 'cf20_driver.obj'
$builtinHeaders = Join-Path (Split-Path -Parent $zig) 'lib\include'
$compile = @(
    'clang', '-cc1', '-triple', 'x86_64-pc-windows-msvc', '-x', 'c++',
    '-emit-obj', '-std=c++20', '-O2', '-ffreestanding', '-fno-builtin', '-fno-rtti',
    '-fms-extensions', '-fms-compatibility', '-fms-compatibility-version=19.40',
    '-DOPENVR_NO_STL', '-internal-isystem', $builtinHeaders, '-isystem', $BuildDir,
    '-o', $object, (Join-Path $native 'cf20_driver.cpp')
)
& $zig @compile
Ensure-Exit 'Driver compilation'

$built = Join-Path $BuildDir 'driver_cf20vive.dll'
& $zig lld-link /machine:x64 /dll /noentry /nodefaultlib "/out:$built" $object (Join-Path $BuildDir 'ws2_32.lib') (Join-Path $BuildDir 'kernel32.lib')
Ensure-Exit 'Driver linking'
Copy-Item -LiteralPath $built -Destination (Join-Path $bin 'driver_cf20vive.dll') -Force
Get-Item -LiteralPath (Join-Path $bin 'driver_cf20vive.dll') | Select-Object FullName, Length
