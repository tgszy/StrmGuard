# STRM Guard — Emby Server 插件

> 面向 **.strm 资源 / 网盘风控 / 入库 / 刮削 / 字幕** 的 Emby 插件。
> 当前版本 **0.1.1** ｜ 目标框架 netstandard2.0 ｜ 对齐 Emby Server 4.9.x SDK（可加载于 4.8）

---

## 更新记录

### 0.1.1

首个版本。核心判断：**Emby 原生不会对 .strm 的目标做 probe，也不懂网盘风控**，
所以插件把自己定位成"网盘前面的闸门"——所有外发请求按域名限速、并发压到 1、失败即熔断，
能落盘的东西（媒体信息、NFO、字幕）一次做完就不再重复请求。

- 增量入库：扫 strm 目录、比对 mtime/size，只把变化的文件精准上报给 Emby，避免每次全库扫描
- 失效检测：对 strm 目标发一次 `Range: bytes=0-1` 探活，状态记 `ok` / `dead`
- 媒体信息探测：对缺码流的条目做**一次** probe，结果回写并记时间戳，永不再探
- 网盘闸门：单域名限速 + 并发 1 + 连续失败熔断 + 静默时段
- TMDB 中文刮削：文件名解析 → TMDB → 写 NFO + 海报/背景图
- 字幕落地：OpenSubtitles 搜索下载，GBK/GB18030 → UTF-8
- 播放源接管（beta，默认关）：把 strm 目标直接交给播放器，并关闭服务端探测
- 配置页内嵌 + 4 条 REST 接口，可脚本化触发

---

## 1. 它解决什么问题

| 请求来源 | 典型行为 | 本插件的处理 |
|---|---|---|
| 入库扫描 | 全库 `Library Scan`，反复读目录、读文件头 | 改为**增量上报**，只上报变化的文件 |
| 媒体信息探测 | Emby 对 strm 目标做 probe，一集一次 | **一次性探测 + 结果落盘**，探过就不再探 |
| 刮削 | 每个条目打一次 TMDB，图片再打几次 | 独立限速通道 + 结果落盘，失败不重试风暴 |
| 字幕 | 外挂字幕站搜索、下载 | 独立限速通道 + 只在缺字幕时请求 |

## 2. 功能矩阵

| 模块 | 开关字段 | 默认 | 作用 | 产出 |
|---|---|---|---|---|
| 增量入库 | `EnableInventory` | 开 | 扫 strm 目录，比对 mtime/size，只把变化的文件上报给 Emby | 新条目自动入库，不触发全库扫描 |
| 失效检测 | `ValidateStrmTargets` | 关 | 对 strm 目标发一个 `Range: bytes=0-1` 探活 | 状态记为 `ok` / `dead` |
| 媒体信息探测 | `EnableProbe` | 开 | 对缺码流的条目做**一次** probe（时长/编码/分辨率） | 写回码流信息，记 `LastProbe`，永不再探 |
| TMDB 刮削 | `EnableScrape` | 关 | 文件名解析 → TMDB（中文优先）→ 写 NFO + 海报/背景 | `<名>.nfo`、`poster.jpg`、`fanart.jpg` |
| 字幕落地 | `EnableSubtitle` | 关 | OpenSubtitles 搜索下载，GBK→UTF-8 | `<名>.zh-cn.srt` 等外挂字幕 |
| 播放源接管 | `EnableSourceOverride` | 关（beta） | 把 strm 目标直接当 HTTP 媒体源交给播放器 | 见 §7 风险说明 |
| 网盘闸门 | 恒开 | 开 | 所有外发请求统一走限速 + 并发 + 熔断 | `/StrmGuard/Status` 可查 |

### 定时任务

| 任务 | Key | 默认间隔 |
|---|---|---|
| 增量入库 | `StrmGuardInventory` | 30 分钟 |
| 媒体信息探测 | `StrmGuardProbe` | 2 小时 |
| TMDB 刮削 | `StrmGuardScrape` | 1 小时 |
| 字幕落地 | `StrmGuardSubtitle` | 2 小时 |

## 3. 安装

产物只有两个 dll，**不需要任何子目录**（配置页是内嵌资源）：

```
StrmGuard.dll
System.Text.Encoding.CodePages.dll   ← GBK/GB18030 字幕转码用，缺了中文老字幕会乱码
```

### 3.1 Windows

```powershell
Stop-Service -Name EmbyServer -ErrorAction SilentlyContinue
$dst = Join-Path $env:APPDATA 'Emby-Server\programdata\plugins'
Copy-Item '.\dist\StrmGuard-0.1.1\*.dll' $dst -Force
Start-Service -Name EmbyServer
```

### 3.2 Docker

```bash
docker cp ./dist/StrmGuard-0.1.1/StrmGuard.dll emby:/config/plugins/
docker cp ./dist/StrmGuard-0.1.1/System.Text.Encoding.CodePages.dll emby:/config/plugins/
docker restart emby
docker logs --tail 80 emby | grep -i strmguard
```

### 3.3 验证

1. 插件 → 我的插件 里出现 **STRM Guard**
2. 计划任务里出现 `STRM Guard` 分类下的 4 个任务
3. 设置页能加载出分组表单

## 4. 配置要点

| 字段 | 默认 | 说明 |
|---|---|---|
| `StrmRoots` | 空 | strm 根目录，多个用 `;` 分隔；留空只处理库里已有条目 |
| `PerHostRequestsPerMinute` | 60 | 普通域名每分钟请求数 |
| `StrictHosts` / `StrictHostRequestsPerMinute` | 网盘域名列表 / 12 | 风控重点域名走更低频率 |
| `PerHostConcurrency` | 1 | 单域名并发，**保持 1** |
| `BreakerFailureThreshold` / `BreakerCooldownSeconds` | 3 / 300 | 连续失败即熔断，冷静期内不发请求 |
| `QuietHoursEnabled` + 起止小时 | 开 / 2→6 | 静默时段内定时任务直接跳过 |
| `ProbePerMinute` / `ProbeMaxPerRun` | 6 / 200 | 探测节奏与单轮上限 |
| `ScrapePerMinute` | 20 | 刮削节奏 |
| `SubtitlePerMinute` / `SubtitleConvertToUtf8` | 10 / 开 | 字幕节奏与转码 |

各网盘保守建议值（详见 `docs/运维与调参.md`）：

| 网盘 | `StrictHostRequestsPerMinute` | `PerHostConcurrency` |
|---|---|---|
| 115 | 8~12 | 1 |
| 夸克 / UC | 12 | 1 |
| 阿里云盘 | 20 | 1 |
| 百度 | 6 | 1 |

## 5. 网盘闸门怎么工作

所有外发请求都必须经过 `CloudDriveGovernor`：

1. **单域名最小间隔**：`60000 / 该域名每分钟限额` 毫秒
2. **单域名并发上限**：默认 1
3. **熔断器**：`403 / 429 / 503` 或 5xx 记一次失败；连续 N 次 → 冷静期内所有请求直接抛 `RiskControlException`，**不发出去**
4. **静默时段**：命中时段的定时任务直接跳过本轮

## 6. HTTP 接口

都需要 Emby 的 `X-Emby-Token`（或 `?api_key=`）。

```bash
TOKEN=你的api_key
BASE=http://192.168.1.10:8096

curl -s "$BASE/StrmGuard/Status?api_key=$TOKEN" | jq .
curl -s "$BASE/StrmGuard/Items?Status=dead&Limit=20&api_key=$TOKEN" | jq .
curl -s -X POST "$BASE/StrmGuard/Run?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Task":"inventory"}'
curl -s -X POST "$BASE/StrmGuard/Reset?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"What":"breakers"}'
```

`/StrmGuard/Run` 的 `Task`：`inventory` / `probe` / `scrape` / `subtitle`。

## 7. 已知限制与风险

本版**没有在真实 Emby 上跑过端到端验证**。已验证的是：编译零错误零警告、程序集结构静态核对、纯逻辑冒烟测试（文件名解析、字幕编码、strm 解析、静默时段）。

1. **播放源接管是 beta，默认关**，开启后可能与 Emby 内置源重复（播放器出现两个源）
2. **限速是进程内限速**，多实例指向同一网盘不会互相协调
3. **TMDB / OpenSubtitles 需要能出网**，国内直连 TMDB 大概率超时，需给 Emby 配代理
4. **不用 Harmony / IL 魔改**，只用官方 API，升级 Emby 不会整插件炸掉

## 8. 从源码构建

```powershell
.\build.ps1                                     # 编译 + 打 dist\StrmGuard-0.1.1.zip
.\build.ps1 -DeployTo 'D:\emby\programdata\plugins'
```

```
StrmGuard/
├─ Plugin.cs                 插件入口（IHasWebPages + 内嵌配置页）
├─ PluginConfiguration.cs    配置模型
├─ Core/                     闸门、strm 解析、状态库、运行时、库助手
├─ Tasks/                    4 个定时任务
├─ Scrape/                   NameParser / TmdbClient / NfoWriter / ArtworkDownloader
├─ Subtitles/                OpenSubtitlesClient / SubtitleText
├─ Providers/                StrmMediaSourceProvider（beta）
├─ Api/                      StrmGuardService（4 条 REST 路由）
└─ Configuration/            configurationpage.html（内嵌）
```
