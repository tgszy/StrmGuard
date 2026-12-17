<#
.SYNOPSIS
    编译 StrmGuard 并产出可直接丢进 Emby plugins 目录的安装包（4.9 / 4.10 双包）。

.DESCRIPTION
    产物（每个目标一份，文件名带目标后缀，避免装错）：
      dist\StrmGuard-<版本>-emby49\StrmGuard.dll + System.Text.Encoding.CodePages.dll + README.md
      dist\StrmGuard-<版本>-emby49.zip
      dist\StrmGuard-<版本>-emby410\...
      dist\StrmGuard-<版本>-emby410.zip
    需要 .NET SDK 8.0 或更高（只用于编译，不进入产物）。

.PARAMETER Targets
    both（默认）| 49 | 410。both 会连续编译两次。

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
    [ValidateSet('both', '49', '410')]
    [string]$Targets = 'both',
    [string]$EmbySdkVersion = '',
    [string]$DeployTo = '',
    [ValidateSet('', '49', '410')]
    [string]$DeployFlavor = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'StrmGuard\StrmGuard.csproj'

if (-not (Test-Path -LiteralPath $proj)) {
    throw "找不到工程文件：$proj"
}

$version = (Select-Xml -LiteralPath $proj -XPath '//Version' | Select-Object -First 1).Node.InnerText
if (-not $version) { $version = '0.1.4' }

$flavors = @()
if ($Targets -eq 'both' -or $Targets -eq '49') {
    $flavors += [pscustomobject]@{ Name = 'emby49'; Sdk = '4.9.1.90'; Label = 'Emby 4.8 / 4.9 / 4.10（netstandard2.0，最保险）' }
}
if ($Targets -eq 'both' -or $Targets -eq '410') {
    $flavors += [pscustomobject]@{ Name = 'emby410'; Sdk = '4.10.0.24-beta2'; Label = 'Emby 4.10.1.0 / 4.10.2.0 / 4.10.3.0（新 OpenMediaSource 签名）' }
}

$payload = @('StrmGuard.dll', 'System.Text.Encoding.CodePages.dll')
$built = @()

foreach ($flavor in $flavors) {
    $sdk = if ($EmbySdkVersion -and $flavors.Count -eq 1) { $EmbySdkVersion } else { $flavor.Sdk }

    Write-Host ""
    Write-Host "==> [$($flavor.Name)] 编译 StrmGuard $version ($Configuration, SDK $sdk)" -ForegroundColor Cyan
    Write-Host "    $($flavor.Label)" -ForegroundColor DarkGray

    $buildArgs = @('build', $proj, '-c', $Configuration, '--nologo', '-v', 'm',
        "-p:EmbySdkVersion=$sdk", '--no-incremental')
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
        "target=$($flavor.Name)"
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

    $pick = $DeployFlavor
    if (-not $pick) {
        $pick = if ($built.Count -eq 1) { $built[0].Flavor } else { '410' }
        Write-Host "==> 未指定 -DeployFlavor，默认部署 $pick" -ForegroundColor Yellow
    }

    $target = $built | Where-Object { $_.Flavor -eq "emby$pick" } | Select-Object -First 1
    if (-not $target) { throw "本次没有构建 emby$pick，无法部署" }

    Get-ChildItem -LiteralPath $target.Dir -Filter *.dll | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $DeployTo -Force
        Write-Host "    已复制 $($_.Name) -> $DeployTo"
    }
    Write-Host "==> 部署完成，重启 Emby 生效" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "选包对照：" -ForegroundColor DarkGray
Write-Host "  Emby 4.8.x            -> emby49 包（调优里的连接数项会自动跳过）" -ForegroundColor DarkGray
Write-Host "  Emby 4.9.x            -> emby49 包" -ForegroundColor DarkGray
Write-Host "  Emby 4.10.1/2/3.x     -> emby410 包（老包会在加载时报 OpenMediaSource 签名不匹配）" -ForegroundColor DarkGray
Write-Host ""
Write-Host "安装方式（任选其一）：" -ForegroundColor DarkGray
Write-Host "  Docker: 解压后把 dll 放到挂载的 .../config/plugins/StrmGuard/ 再重启容器" -ForegroundColor DarkGray
Write-Host "  Windows: 把 dll 放到 %AppData%\Emby-Server\programdata\plugins\StrmGuard\ 后重启服务" -ForegroundColor DarkGray
