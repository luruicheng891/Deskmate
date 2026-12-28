# DeskMate 安装包构建脚本
#
# 用法：在仓库根目录执行
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
#
# 流程：Release 自包含发布到 artifacts\publish → Inno Setup 编译成
#       artifacts\installer\DeskMate-Setup-<版本>.exe
# 前置：.NET 8 SDK、Inno Setup 6（未安装时脚本会提示 winget 安装命令）

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\DeskMate.App\DeskMate.App.csproj'
$guardProject = Join-Path $root 'src\DeskMate.Guard\DeskMate.Guard.csproj'
$publishDir = Join-Path $root 'artifacts\publish'
$iss = Join-Path $PSScriptRoot 'DeskMate.iss'

# ISCC 可能装在当前用户目录（winget 默认）或 Program Files。
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    throw '未找到 Inno Setup。先执行：winget install --id JRSoftware.InnoSetup -e'
}

Write-Host '== 1/2 发布自包含版本 ==' -ForegroundColor Cyan
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

dotnet publish $project -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false `
    -o $publishDir --nologo -v q

if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish 失败'
}

# 任务栏看门狗：独立 exe，和主程序一起发布到同一目录（必须不同名，理由见 DeskMate.Guard 的注释）。
dotnet publish $guardProject -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:PublishTrimmed=true `
    -o $publishDir --nologo -v q

if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish（DeskMateGuard）失败'
}

# 安装包里不需要符号文件，publish 后直接清掉。
Get-ChildItem $publishDir -Filter *.pdb -Recurse | Remove-Item -Force

Write-Host '== 2/2 编译安装包 ==' -ForegroundColor Cyan
& $iscc $iss
if ($LASTEXITCODE -ne 0) {
    throw 'ISCC 编译失败'
}

$setup = Get-ChildItem (Join-Path $root 'artifacts\installer') -Filter 'DeskMate-Setup-*.exe' |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

Write-Host ''
Write-Host ("安装包已生成：" + $setup.FullName) -ForegroundColor Green
Write-Host ("大小：{0:N1} MB" -f ($setup.Length / 1MB))
