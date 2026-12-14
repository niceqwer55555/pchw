# 编译桌面模式（MinGW-w64，静态链接；PE 导入表只留系统 DLL）
$ErrorActionPreference = 'Stop'

# 编译器发现：不写死单一路径，按优先级依次尝试
#   1) 显式指定:  $env:DM_CXX="D:\Tools\mingw64\bin\g++.exe" .\build.ps1
#   2) 工具链根:  $env:TOOLS_ROOT="D:\Tools"（兼容 F:\Tools 镜像）
#   3) PATH 中已有的 MinGW-w64（包括 ...\Tools\mingw64\bin）
#   4) 常见 Tools 根（D:\Tools、F:\Tools）
function Find-Gpp {
    $cands = New-Object System.Collections.Generic.List[string]
    if ($env:DM_CXX) { $cands.Add($env:DM_CXX) }

    $roots = New-Object System.Collections.Generic.List[string]
    if ($env:TOOLS_ROOT) { $roots.Add($env:TOOLS_ROOT) }
    foreach ($p in ($env:PATH -split ';')) {
        if (-not $p) { continue }
        if ($p -match '[\\/]Tools[\\/]mingw64[\\/]bin$') { $roots.Add((Split-Path (Split-Path (Split-Path $p -Parent) -Parent) -Parent)) }
    }
    $roots.Add('D:\Tools')
    $roots.Add('F:\Tools')
    foreach ($r in $roots) {
        if ($r) { $cands.Add((Join-Path $r 'mingw64\bin\g++.exe')) }
    }

    foreach ($c in $cands) {
        if ($c -and (Test-Path -LiteralPath $c -PathType Leaf)) {
            return (Resolve-Path -LiteralPath $c).Path
        }
    }
    $fromPath = Get-Command g++.exe -ErrorAction SilentlyContinue
    if ($fromPath) { return $fromPath.Source }
    throw '找不到 g++.exe：请设置 DM_CXX 或 TOOLS_ROOT，或把 MinGW-w64 的 bin 目录加入 PATH。'
}

$gpp = Find-Gpp
Write-Host ("使用编译器: " + $gpp)

# 老版 MinGW-w64（如 8.1）的头文件默认 _WIN32_WINNT=0x0600，缺少 QueryDisplayConfig /
# GetTickCount64 / SetProcessDPIAware 等 Vista~Win10 API 声明；显式抬到 Win10。
$src = Get-ChildItem -Path "$PSScriptRoot\src" -Filter *.cpp | ForEach-Object { $_.FullName }
& $gpp -O2 -s -static -municode -mwindows -D_WIN32_WINNT=0x0A00 -DNTDDI_VERSION=0x0A000000 -o "$PSScriptRoot\HwVRDesktop.exe" $src `
    -I"$PSScriptRoot\src" -I"$PSScriptRoot\.." `
    -ld3d11 -ldxgi -ld3dcompiler -lwindowscodecs -lole32 -luuid -lsetupapi -lhid -lstrmiids `
    -lshell32 -ladvapi32 -lcomctl32 -lwbemuuid -loleaut32 -lpdh -static-libgcc -static-libstdc++
if ($LASTEXITCODE -ne 0) { throw "编译失败 exit=$LASTEXITCODE" }
Write-Host ("编译完成: HwVRDesktop.exe  " + (Get-Item "$PSScriptRoot\HwVRDesktop.exe").Length + " 字节")
