# TouchCenter 一键打包脚本（x64 + ARM64）
# 用法（在 PowerShell 里，于仓库根目录）：
#   .\build_release.ps1
#   （如果提示禁止运行脚本：powershell -ExecutionPolicy Bypass -File .\build_release.ps1）
#
# 需要：
#   - .NET 8 SDK：dotnet 在 PATH 中，或环境变量 DOTNET_ROOT 指向 SDK 目录，或默认安装位置。
#   - Inno Setup 6：ISCC 在 PATH 中，或环境变量 ISCC_EXE 指向 ISCC.exe，或默认安装位置，
#     或把便携版解压到仓库同级的 _tools\InnoSetup6\（放在仓库外，避免 dotnet 把里面的示例 .cs 编进项目）。
#   - 安装包使用仓库内 installer\Languages\ChineseSimplified.isl（Inno Setup 6.5+ 的中文语言文件）。
#
# 产物：
#   publish\x64\TouchCenter.exe
#   publish\arm64\TouchCenter.exe
#   dist\TouchCenter-<版本>-portable-x64.zip
#   dist\TouchCenter-<版本>-portable-arm64.zip
#   dist\TouchCenterSetup-<版本>-x64.exe
#   dist\TouchCenterSetup-<版本>-arm64.exe
#
# 打包前如果要替换 publish\<架构>\TouchCenter.exe，请先从托盘右键「退出触控中心」，
# 否则脚本会提示并停止（不会去结束正在使用的进程）。

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'TouchCenter.csproj'

function Resolve-Dotnet {
    $candidates = @()
    if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT 'dotnet.exe') }
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    if ($env:ProgramFiles) { $candidates += (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe') }
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ($pf86) { $candidates += (Join-Path $pf86 'dotnet\dotnet.exe') }
    if ($env:LOCALAPPDATA) { $candidates += (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe') }
    foreach ($c in $candidates) { if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path } }
    throw '找不到 dotnet.exe：请先安装 .NET 8 SDK（https://dotnet.microsoft.com/download/dotnet/8.0），确认 dotnet 在 PATH 中，或设置环境变量 DOTNET_ROOT。'
}

function Resolve-Iscc {
    $candidates = @()
    if ($env:ISCC_EXE) { $candidates += $env:ISCC_EXE }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $parent = Split-Path $root -Parent
    $candidates += (Join-Path $parent '_tools\InnoSetup6\ISCC.exe')
    $candidates += (Join-Path $root '_tools\InnoSetup6\ISCC.exe')
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ($pf86) { $candidates += (Join-Path $pf86 'Inno Setup 6\ISCC.exe') }
    if ($env:ProgramFiles) { $candidates += (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe') }
    foreach ($c in $candidates) { if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path } }
    throw '找不到 ISCC.exe：请安装 Inno Setup 6（https://jrsoftware.org/isdl.php），或设置环境变量 ISCC_EXE 指向 ISCC.exe。'
}

$dotnet = Resolve-Dotnet
$dotnetRoot = Split-Path $dotnet -Parent
$iscc = Resolve-Iscc

# 版本号以 TouchCenter.csproj 里的 <Version> 为准
[xml]$xml = Get-Content $proj -Raw -Encoding UTF8
$version = @($xml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ }) | Select-Object -First 1
if (-not $version) { throw '无法从 TouchCenter.csproj 读取 <Version>' }
$version = "$version".Trim()

$publishRoot = Join-Path $root 'publish'
$dist = Join-Path $root 'dist'
$archs = @(
    @{ Id = 'x64';   Rid = 'win-x64' },
    @{ Id = 'arm64'; Rid = 'win-arm64' }
)

foreach ($a in $archs) {
    $exe = Join-Path (Join-Path $publishRoot $a.Id) 'TouchCenter.exe'
    if (Test-Path $exe) {
        $inUse = Get-Process TouchCenter -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
        if ($inUse) {
            throw "publish\$($a.Id)\TouchCenter.exe 正在运行（PID $(@($inUse.Id) -join ', ')），请先从托盘「退出触控中心」再打包。"
        }
    }
}

$env:DOTNET_ROOT = $dotnetRoot
$env:DOTNET_ROOT_X64 = $dotnetRoot
$env:DOTNET_ROOT_ARM64 = $dotnetRoot

New-Item -ItemType Directory -Force $dist | Out-Null

# [1/3] 按架构发布自包含单文件
$step = 0
foreach ($a in $archs) {
    $step++
    $publishDir = Join-Path $publishRoot $a.Id
    $publishExe = Join-Path $publishDir 'TouchCenter.exe'
    Write-Host "[1/3] ($step/$($archs.Count)) 发布自包含单文件到 publish\$($a.Id)\ ($($a.Rid)) ..." -ForegroundColor Cyan
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    & $dotnet publish $proj -c Release -r $a.Rid --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false -o $publishDir
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $publishExe)) { throw "dotnet publish ($($a.Rid)) 失败（退出码 $LASTEXITCODE）" }
}

# [2/3] 生成便携版 zip
Write-Host "[2/3] 生成便携版 zip ..." -ForegroundColor Cyan
foreach ($a in $archs) {
    $publishExe = Join-Path (Join-Path $publishRoot $a.Id) 'TouchCenter.exe'
    $zip = Join-Path $dist "TouchCenter-$version-portable-$($a.Id).zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    $stage = Join-Path $env:TEMP "TouchCenter_portable_stage_${PID}_$($a.Id)"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force $stage | Out-Null
    try {
        Copy-Item $publishExe (Join-Path $stage 'TouchCenter.exe') -Force
        foreach ($r in @((Join-Path $root 'portable-README.txt'), (Join-Path $dist 'README.txt'))) {
            if (Test-Path -LiteralPath $r) { Copy-Item -LiteralPath $r (Join-Path $stage 'README.txt') -Force; break }
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    } finally {
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# [3/3] 编译安装包（同一份 iss 按架构传入 /DMyArch）
Write-Host "[3/3] 编译安装包 ..." -ForegroundColor Cyan
foreach ($a in $archs) {
    $setup = Join-Path $dist "TouchCenterSetup-$version-$($a.Id).exe"
    if (Test-Path $setup) { Remove-Item $setup -Force }
    & $iscc "/DMyArch=$($a.Id)" (Join-Path $root 'installer\TouchCenter.iss')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $setup)) { throw "ISCC 编译失败（$($a.Id)，退出码 $LASTEXITCODE）" }
}

Write-Host ""
Write-Host "打包完成（v$version）：" -ForegroundColor Green
$outputs = @()
foreach ($a in $archs) { $outputs += (Join-Path (Join-Path $publishRoot $a.Id) 'TouchCenter.exe') }
foreach ($a in $archs) { $outputs += (Join-Path $dist "TouchCenter-$version-portable-$($a.Id).zip") }
foreach ($a in $archs) { $outputs += (Join-Path $dist "TouchCenterSetup-$version-$($a.Id).exe") }
foreach ($f in $outputs) {
    $item = Get-Item $f
    $hash = (Get-FileHash $f -Algorithm SHA256).Hash
    "{0,12:N0} 字节  {1}`n              SHA256 {2}`n              {3}" -f $item.Length, $item.Name, $hash, $item.FullName
}
