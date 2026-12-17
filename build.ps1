<#
.SYNOPSIS
    编译 StrmGuard 并产出可直接丢进 Emby plugins 目录的安装包。

.DESCRIPTION
    产物：
      dist\StrmGuard-<版本>\StrmGuard.dll
      dist\StrmGuard-<版本>\System.Text.Encoding.CodePages.dll
      dist\StrmGuard-<版本>.zip
    需要 .NET SDK 8.0 或更高（只用于编译，不进入产物）。

.EXAMPLE
    .\build.ps1
    .\build.ps1 -DeployTo 'D:\emby\programdata\plugins'
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$EmbySdkVersion = '',
    [string]$DeployTo = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'StrmGuard\StrmGuard.csproj'

if (-not (Test-Path -LiteralPath $proj)) {
    throw "找不到工程文件：$proj"
}

$version = (Select-Xml -LiteralPath $proj -XPath '//Version' | Select-Object -First 1).Node.InnerText
if (-not $version) { $version = '0.1.1' }

Write-Host "==> 编译 StrmGuard $version ($Configuration)" -ForegroundColor Cyan

$buildArgs = @('build', $proj, '-c', $Configuration, '--nologo', '-v', 'm')
if ($EmbySdkVersion) { $buildArgs += "-p:EmbySdkVersion=$EmbySdkVersion" }

& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败（exit=$LASTEXITCODE）" }

$outDir = Join-Path $root "StrmGuard\bin\$Configuration"
$distDir = Join-Path $root "dist\StrmGuard-$version"

if (Test-Path -LiteralPath $distDir) { Remove-Item -LiteralPath $distDir -Recurse -Force }
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

$payload = @('StrmGuard.dll', 'System.Text.Encoding.CodePages.dll')
foreach ($file in $payload) {
    $src = Join-Path $outDir $file
    if (-not (Test-Path -LiteralPath $src)) {
        Write-Warning "缺少 $file（CodePages 缺失会影响 GBK 字幕转码）"
        continue
    }
    Copy-Item -LiteralPath $src -Destination $distDir -Force
}

Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $distDir -Force -ErrorAction SilentlyContinue

$zip = Join-Path $root "dist\StrmGuard-$version.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $distDir '*') -DestinationPath $zip -CompressionLevel Optimal

Write-Host "==> 产物：$distDir" -ForegroundColor Green
Write-Host "==> 压缩包：$zip" -ForegroundColor Green

if ($DeployTo) {
    if (-not (Test-Path -LiteralPath $DeployTo)) { throw "目标插件目录不存在：$DeployTo" }
    Get-ChildItem -LiteralPath $distDir -Filter *.dll | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $DeployTo -Force
        Write-Host "    已复制 $($_.Name) -> $DeployTo"
    }
    Write-Host "==> 部署完成，重启 Emby 生效" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "安装方式（任选其一）：" -ForegroundColor DarkGray
Write-Host "  Docker: 把 StrmGuard.dll 放到挂载的 .../config/plugins/ 后重启容器" -ForegroundColor DarkGray
Write-Host "  Windows: 把 dll 放到 %AppData%\Emby-Server\programdata\plugins\ 后重启服务" -ForegroundColor DarkGray
