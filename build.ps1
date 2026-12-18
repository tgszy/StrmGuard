<#
.SYNOPSIS
    编译 StrmGuard 并产出可直接丢进 Emby plugins 目录的安装包（4.9 / 4.10 双包）。

.DESCRIPTION
    产物（每个目标一份，后缀就是该包对应的 Emby 服务端版本号，避免装错）：
      dist\StrmGuard-<版本>-4.9.0.38\StrmGuard.dll + System.Text.Encoding.CodePages.dll + README.md
      dist\StrmGuard-<版本>-4.9.0.38.zip
      dist\StrmGuard-<版本>-4.9.1.90.zip
      dist\StrmGuard-<版本>-4.10.2.0.zip
    需要 .NET SDK 8.0 或更高（只用于编译，不进入产物）。

.PARAMETER Targets
    all（默认，三包全编）| 49（4.9.1.x / 4.8）| 490（4.9.0.x）| 410（4.10.x）

.PARAMETER EmbySdkVersion
    覆盖 SDK 版本，仅在与 Targets 互斥时使用（例如换成 4.10.0.31-beta 试探）。

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Targets 410
    .\build.ps1 -DeployTo 'D:\emby\programdata\plugins' -DeployFlavor 410
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [ValidateSet('both', '49', '490', '410', 'all')]
    [string]$Targets = 'all',
    [string]$EmbySdkVersion = '',
    [string]$DeployTo = '',
    [ValidateSet('', '49', '490', '410', '4.9.0.38', '4.9.1.90', '4.10.2.0')]
    [string]$DeployFlavor = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'StrmGuard\StrmGuard.csproj'

if (-not (Test-Path -LiteralPath $proj)) {
    throw "找不到工程文件：$proj"
}

$version = (Select-Xml -LiteralPath $proj -XPath '//Version' | Select-Object -First 1).Node.InnerText
if (-not $version) { $version = '0.1.5' }

$flavors = @()
if ($Targets -in 'all', 'both', '49') {
    $flavors += [pscustomobject]@{ Name = '4.9.1.90'; Sdk = '4.9.1.90'; Refs = ''; Label = 'Emby 4.9.1.x / 4.8.x（NuGet SDK 4.9.1.90；4.9.0.x 请用 4.9.0.38 包）' }
}
if ($Targets -in 'all', '490') {
    $flavors += [pscustomobject]@{ Name = '4.9.0.38'; Sdk = 'local'; Refs = (Join-Path $root 'refs\emby490'); Label = 'Emby 4.9.0.x（用服务端自带程序集编译，引用版本 4.9.0.38）' }
}
if ($Targets -in 'all', '410') {
    $flavors += [pscustomobject]@{ Name = '4.10.2.0'; Sdk = '4.10.0.24-beta2'; Refs = ''; Label = 'Emby 4.10.1.0 / 4.10.2.0 / 4.10.3.0（按 NuGet 4.10.0.24-beta2 编译，新 OpenMediaSource 签名）' }
}

$payload = @('StrmGuard.dll', 'System.Text.Encoding.CodePages.dll')
$built = @()

foreach ($flavor in $flavors) {
    $sdk = if ($EmbySdkVersion -and $flavors.Count -eq 1) { $EmbySdkVersion } else { $flavor.Sdk }

    Write-Host ""
    Write-Host "==> [$($flavor.Name)] 编译 StrmGuard $version ($Configuration, SDK $sdk)" -ForegroundColor Cyan
    Write-Host "    $($flavor.Label)" -ForegroundColor DarkGray

    $buildArgs = @('build', $proj, '-c', $Configuration, '--nologo', '-v', 'm', '--no-incremental')
    if ($flavor.Refs) {
        if (-not (Test-Path -LiteralPath $flavor.Refs)) {
            Write-Warning "缺少引用目录 $($flavor.Refs)，跳过 $($flavor.Name)"
            continue
        }
        $buildArgs += "-p:EmbyRefsDir=$($flavor.Refs)"
    }
    else {
        $buildArgs += "-p:EmbySdkVersion=$sdk"
    }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "编译失败（$($flavor.Name), exit=$LASTEXITCODE）" }

    $outDir = Join-Path $root "StrmGuard\bin\$Configuration"
    $distDir = Join-Path $root "dist\StrmGuard-$version-$($flavor.Name)"

    if (Test-Path -LiteralPath $distDir) { Remove-Item -LiteralPath $distDir -Recurse -Force }
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null

    foreach ($file in $payload) {
        $src = Join-Path $outDir $file
        if (-not (Test-Path -LiteralPath $src)) {
            Write-Warning "缺少 $file（CodePages 缺失会影响 GBK 字幕转码）"
            continue
        }
        Copy-Item -LiteralPath $src -Destination $distDir -Force
    }

    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $distDir -Force -ErrorAction SilentlyContinue

    # 版本指纹：装完想确认自己是哪一包，看这个文件
    $dllVersion = (Get-Item (Join-Path $distDir 'StrmGuard.dll')).VersionInfo.FileVersion
    @(
        "StrmGuard $version"
        "emby=$($flavor.Name)"
        "sdk=$sdk"
        "built=$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
        "assembly=$dllVersion"
    ) | Set-Content -LiteralPath (Join-Path $distDir 'build-info.txt') -Encoding UTF8

    $zip = Join-Path $root "dist\StrmGuard-$version-$($flavor.Name).zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $distDir '*') -DestinationPath $zip -CompressionLevel Optimal

    $size = [math]::Round((Get-Item $zip).Length / 1KB, 0)
    Write-Host "==> 产物：$distDir" -ForegroundColor Green
    Write-Host "==> 压缩包：$zip ($size KB)" -ForegroundColor Green

    $built += [pscustomobject]@{ Flavor = $flavor.Name; Dir = $distDir; Zip = $zip }
}

if ($DeployTo) {
    if (-not (Test-Path -LiteralPath $DeployTo)) { throw "目标插件目录不存在：$DeployTo" }

    $alias = @{ '49' = '4.9.1.90'; '490' = '4.9.0.38'; '410' = '4.10.2.0' }
    $pick = $DeployFlavor
    if ($pick -and $alias.ContainsKey($pick)) { $pick = $alias[$pick] }
    if (-not $pick) {
        $pick = if ($built.Count -eq 1) { $built[0].Flavor } else { '4.10.2.0' }
        Write-Host "==> 未指定 -DeployFlavor，默认部署 $pick" -ForegroundColor Yellow
    }

    $target = $built | Where-Object { $_.Flavor -eq $pick } | Select-Object -First 1
    if (-not $target) { throw "本次没有构建 $pick，无法部署" }

    Get-ChildItem -LiteralPath $target.Dir -Filter *.dll | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $DeployTo -Force
        Write-Host "    已复制 $($_.Name) -> $DeployTo"
    }
    Write-Host "==> 部署完成，重启 Emby 生效" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "选包对照（包名后缀就是该包对应的 Emby 服务端版本号）：" -ForegroundColor DarkGray
Write-Host "  Emby 4.9.0.x          -> StrmGuard-$($version)-4.9.0.38.zip（引用 4.9.0.38 程序集；装 4.9.1.90 包会报 Could not load MediaBrowser.Controller 4.9.1.90）" -ForegroundColor DarkGray
Write-Host "  Emby 4.9.1.x / 4.8.x  -> StrmGuard-$($version)-4.9.1.90.zip" -ForegroundColor DarkGray
Write-Host "  Emby 4.10.1/2/3.x     -> StrmGuard-$($version)-4.10.2.0.zip（用 4.9 包会在加载时报 OpenMediaSource 签名不匹配）" -ForegroundColor DarkGray
Write-Host ""
Write-Host "安装方式（dll 必须平铺在 plugins 根目录，Emby 不扫子目录）：" -ForegroundColor DarkGray
Write-Host "  Docker: 解压后把两个 dll 放到挂载的 .../config/plugins/ 目录（不要建 StrmGuard 子目录）再重启容器" -ForegroundColor DarkGray
Write-Host "  Windows: 放到 %AppData%\Emby-Server\programdata\plugins\ 后重启服务" -ForegroundColor DarkGray
