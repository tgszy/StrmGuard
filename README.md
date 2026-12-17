# STRM Guard — Emby Server 插件

> 面向 **.strm 资源 / 网盘风控 / 入库 / 刮削 / 字幕 / 多版本 / 服务端调优** 的 Emby 插件。
> 当前版本 **0.1.2** ｜ 目标框架 netstandard2.0 ｜ 对齐 Emby Server 4.9.x SDK（可加载于 4.8）

---

## 更新记录

### 0.1.2

本版只做一件事：**把"能落盘的东西全部落盘"，把"服务端本身"也纳入治理**。
参考了两个同行的做法——「神医助手 StrmAssistant」用 Harmony 在 IL 层改 MovieDb 拿多版本，
「MediaInfoKeeper」用同目录旁车文件存媒体信息；前者一升级 Emby 就可能"魔改失败"，
后者零请求但信息不完整。这里取中间路线：

- 新增 **媒体信息旁车**（对标 MediaInfoKeeper）：`<名>-mediainfo.json` 导出/恢复，恢复阶段**零网络请求**
- 新增 **多版本合并**：只认「同目录 + `<文件夹名> - <版本描述>.strm`」，默认 dry-run 只出 CSV 报告
- 新增 **缺失海报补齐**：只补没封面的电影，不覆盖已有图
- 新增 **服务端体检与内存回收**：连接数 / DB 缓存 / 统计上限 / 关机优化 / 扫描去抖，安全项可一键写入
- 新增 **播放感知**：有人在看片时后台任务自动让路
- 定时任务从 4 个增至 8 个，REST 从 4 条增至 7 条
- 全程**不用 Harmony、不 patch IL、不直改 system.xml**，只用官方 API

已知问题修复：NFO 的 XML 声明 `utf-16` 与内容编码不一致，导致部分播放器读 NFO 乱码（统一为 utf-8）。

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
| 媒体信息探测 | Emby 对 strm 目标做 probe，一集一次 | **一次性探测 + 旁车落盘**，探过就不再探 |
| 刮削 | 每个条目打一次 TMDB，图片再打几次 | 独立限速通道 + 结果落盘，失败不重试风暴 |
| 字幕 | 外挂字幕站搜索、下载 | 独立限速通道 + 只在缺字幕时请求 |
| 多版本 | 同一部片子出现 4 个重复条目 | 按硬规则改名合并，默认只出报告 |
| 内存 | 连接数 20 + 大缓存，进程吃满内存 | 体检给建议值，安全项一键写入 |

## 2. 功能矩阵

| 模块 | 开关字段 | 默认 | 作用 | 产出 |
|---|---|---|---|---|
| 增量入库 | `EnableInventory` | 开 | 扫 strm 目录，比对 mtime/size，只把变化的文件上报给 Emby | 新条目自动入库，不触发全库扫描 |
| 失效检测 | `ValidateStrmTargets` | 关 | 对 strm 目标发一个 `Range: bytes=0-1` 探活 | 状态记为 `ok` / `dead` |
| 媒体信息探测 | `EnableProbe` | 开 | 对缺码流的条目做**一次** probe（时长/编码/分辨率） | 写回码流信息，记 `LastProbe`，永不再探 |
| **媒体信息旁车** | `EnableMediaInfoCache` | 开 | 把已有码流导出成 `<名>-mediainfo.json`；条目丢码流时先读旁车恢复 | 旁车文件；恢复阶段**零网络请求** |
| **多版本合并** | `EnableMultiVersion` | 关 | 识别同目录多版本 strm，改名成 Emby 认的 `<文件夹名> - <版本>.strm` | CSV 报告 / 改名 + 旁车同步改名 |
| **缺失海报补齐** | `EnablePosterFill` | 关 | 只给没有封面的电影补 poster/fanart，不覆盖已有图 | `poster.jpg`、`fanart.jpg` + 图像表 |
| **服务端体检** | `EnableMaintenance` | 开 | 连接数/DB 缓存/统计/关机优化/扫描去抖 逐项对比建议值 | 体检报告；安全项可一键应用 |
| TMDB 刮削 | `EnableScrape` | 关 | 文件名解析 → TMDB（中文优先）→ 写 NFO + 海报/背景 | `<名>.nfo`、`poster.jpg`、`fanart.jpg` |
| 字幕落地 | `EnableSubtitle` | 关 | OpenSubtitles 搜索下载，GBK→UTF-8 | `<名>.zh-cn.srt` 等外挂字幕 |
| 播放源接管 | `EnableSourceOverride` | 关（beta） | 把 strm 目标直接当 HTTP 媒体源交给播放器 | 见 §8 风险说明 |
| 网盘闸门 | 恒开 | 开 | 所有外发请求统一走限速 + 并发 + 熔断 | `/StrmGuard/Status` 可查 |

### 定时任务

| 任务 | Key | 默认间隔 |
|---|---|---|
| 增量入库 | `StrmGuardInventory` | 30 分钟 |
| 媒体信息探测 | `StrmGuardProbe` | 2 小时 |
| 媒体信息旁车 | `StrmGuardMediaInfo` | 6 小时 |
| TMDB 刮削 | `StrmGuardScrape` | 1 小时 |
| 缺失海报补齐 | `StrmGuardPoster` | 3 小时 |
| 字幕落地 | `StrmGuardSubtitle` | 2 小时 |
| 多版本合并 | `StrmGuardMultiVersion` | 12 小时（默认 dry-run） |
| 每日维护 | `StrmGuardMaintenance` | 每天 04:00 |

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
Copy-Item '.\dist\StrmGuard-0.1.2\*.dll' $dst -Force
Start-Service -Name EmbyServer
```

### 3.2 Docker

```bash
docker cp ./dist/StrmGuard-0.1.2/StrmGuard.dll emby:/config/plugins/
docker cp ./dist/StrmGuard-0.1.2/System.Text.Encoding.CodePages.dll emby:/config/plugins/
docker restart emby
docker logs --tail 80 emby | grep -i strmguard
```

### 3.3 验证

1. 插件 → 我的插件 里出现 **STRM Guard**
2. 计划任务里出现 `STRM Guard` 分类下的 8 个任务
3. 设置页能加载出分组表单，且「Emby 服务端体检」能读出表格

## 4. 配置要点

| 字段 | 默认 | 说明 |
|---|---|---|
| `StrmRoots` | 空 | strm 根目录，多个用 `;` 分隔；留空只处理库里已有条目 |
| `PerHostRequestsPerMinute` | 60 | 普通域名每分钟请求数 |
| `StrictHosts` / `StrictHostRequestsPerMinute` | 网盘域名列表 / 12 | 风控重点域名走更低频率 |
| `PerHostConcurrency` | 1 | 单域名并发，**保持 1** |
| `BreakerFailureThreshold` / `BreakerCooldownSeconds` | 3 / 300 | 连续失败即熔断，冷静期内不发请求 |
| `QuietHoursEnabled` + 起止小时 | 开 / 2→6 | 静默时段内定时任务直接跳过 |
| `PauseOnPlayback` | 开 | 有人正在播放时后台任务让路 |
| `ProbePerMinute` / `ProbeMaxPerRun` | 6 / 200 | 探测节奏与单轮上限 |
| `MediaInfoCachePerRun` / `MediaInfoRestoreBeforeProbe` | 300 / 开 | 旁车导入量，以及恢复优先于探测 |
| `MultiVersionDryRun` / `MultiVersionRenameCompanions` | 开 / 开 | 先看报告再改名；改名时同步改旁车文件名 |
| `PosterFillPerRun` | 100 | 单次补图上限 |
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
4. **静默时段** + **播放感知**：命中时任务直接跳过本轮

## 6. 媒体信息旁车（对标 MediaInfoKeeper）

**为什么需要**：Emby 对 `.strm` 不做 probe，条目入库后是没有码流信息的；一旦要 probe，
就得让网盘直链跑一遍完整头部读取——既慢又容易触发风控。

**做法**：两条路并行。

1. **导出**：条目已有码流信息（Emby 自己扫过、或本插件 probe 过）时，把 `MediaSources` 摘要写成旁边一个
   `<文件名>-mediainfo.json`，字段是 `duration / width / height / bitrate / codec / container / audio / video`
2. **恢复**：条目在库里没有码流、但旁边存在旁车文件时，**直接读文件回填**，不再发任何网络请求

```
电影/流浪地球2 (2023)/
├─ 流浪地球2 (2023) - 4K.strm
├─ 流浪地球2 (2023) - 4K-mediainfo.json   ← 旁车
└─ 流浪地球2 (2023) - 4K.nfo
```

恢复路径在 `StrmProbeTask` 里优先于探测执行，开关 `MediaInfoRestoreBeforeProbe`（默认开）。

## 7. 多版本合并（不做 IL 魔改）

「神医助手」的合并是改 MovieDb 的 IL，升级即失效。本插件的做法是**让文件名自己会说话**——
Emby 原生就认这种命名：

```
电影/16 Blocks (2006)/
├─ 16 Blocks (2006) - 1080p BluRay.strm
└─ 16 Blocks (2006) - 4K HDR.strm
```

硬规则（不满足就不合并，避免误伤）：

| 规则 | 说明 |
|---|---|
| **同目录** | 必须是同一个文件夹下的 strm，跨目录一律不合并 |
| **同文件夹名** | 文件名必须以 `<文件夹名> - ` 开头，`16 Blocks (2006) - 1080p.strm` ✅ / `16Blocks.2006.1080p.strm` ❌ |
| **带 tmdbid 的文件夹不动** | 文件夹名含 `[tmdbid=12345]` 时视为"用户已经手动指定"，直接跳过 |
| **上限 8 个版本** | 超过 8 个只报告不处理 |

执行方式：

- `MultiVersionDryRun=true`（默认）：只在 `<programdata>/data/strmguard/` 生成 `multiVersion-report.csv`，**一个字都不改**
- 关掉 dry-run 后才会真正改名，且 `MultiVersionRenameCompanions=true` 会把同名 `.nfo` / `.srt` / `.jpg` / `-mediainfo.json` 一起改

建议先跑两轮 dry-run，确认报告里没有误判再关。

## 8. 服务端体检与内存回收

`GET /StrmGuard/Server` 会逐项对比当前值与建议值。**关键认知：Emby 4.9 起库数据库是多连接池，
每条连接各自一份 SQLite cache，连接数 × 缓存 = 真实内存占用**，这是"内存被吃光"最常见的原因。

| 参数 | 建议 | 是否可自动应用 |
|---|---|---|
| `MaxLibraryDbConnections` | 4 核 → 4；8 核 → 5；更小 → 3 | ✅ |
| `DatabaseCacheSizeMB` | `min(library.db×1.5, 可用内存/6, 1024)`，多连接时封顶 512 | ✅ |
| `DatabaseAnalysisLimit` | 库 > 500MB 时设 0（关掉关机 ANALYZE） | ✅ |
| `OptimizeDatabaseOnShutdown` | 库 > 500MB 时关掉，避免关机超时 | ✅ |
| `LibraryMonitorDelaySeconds` | 30（strm 批量重建时合并扫描事件） | ✅ |
| `VacuumDatabaseOnStartup` | 一次性，Emby 跑完自动改回 false | ⚠️ 需显式传 `Vacuum=true` |
| `SimultaneousStreamLimit` | 按上行带宽算 | ❌（要你自己按带宽定） |

**绝不在运行时直改 system.xml**——Emby 关机时会把内存里的配置写回，你的改动会被覆盖。
插件走的是 `IServerConfigurationManager.Configuration` + `SaveConfiguration()`。

内存回收：`POST /StrmGuard/Maintenance` 做一次 `GC.Collect` + `LOH` 压缩，返回前后工作集。
注意这只是"清得掉的那部分"，真正的内存大头是 SQLite page cache 与转码缓冲，降连接数才是根。

## 9. HTTP 接口

都需要 Emby 的 `X-Emby-Token`（或 `?api_key=`）。

```bash
TOKEN=你的api_key
BASE=http://192.168.1.10:8096

curl -s "$BASE/StrmGuard/Status?api_key=$TOKEN" | jq .
curl -s "$BASE/StrmGuard/Items?Status=dead&Limit=20&api_key=$TOKEN" | jq .
curl -s "$BASE/StrmGuard/Server?api_key=$TOKEN" | jq '.items[] | {key,current,recommended}'
curl -s -X POST "$BASE/StrmGuard/Server/Apply?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Vacuum":true}'
curl -s -X POST "$BASE/StrmGuard/Maintenance?api_key=$TOKEN"
curl -s -X POST "$BASE/StrmGuard/Run?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Task":"multiversion"}'
curl -s -X POST "$BASE/StrmGuard/Reset?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"What":"breakers"}'
```

`/StrmGuard/Run` 的 `Task`：`inventory` / `probe` / `mediainfo` / `scrape` / `poster` / `subtitle` / `multiversion` / `maintenance`。

## 10. 已知限制与风险

本版**没有在真实 Emby 上跑过端到端验证**。已验证的是：编译零错误零警告、程序集结构静态核对、纯逻辑冒烟测试（56 项，含多版本规划、旁车序列化、体检建议值、文件名解析、字幕编码）。

1. **播放源接管是 beta，默认关**，开启后可能与 Emby 内置源重复（播放器出现两个源）
2. **限速是进程内限速**，多实例指向同一网盘不会互相协调
3. **TMDB / OpenSubtitles 需要能出网**，国内直连 TMDB 大概率超时，需给 Emby 配代理
4. **多版本合并默认不改名**，误判成本高，务必先看 CSV
5. **旁车只对电影条目完全生效**，剧集（Season/Episode）建议保持"探测一次"策略
6. **不用 Harmony / IL 魔改**，只用官方 API，升级 Emby 不会整插件炸掉

## 11. 从源码构建

```powershell
.\build.ps1                                     # 编译 + 打 dist\StrmGuard-0.1.2.zip
.\build.ps1 -DeployTo 'D:\emby\programdata\plugins'
```

```
StrmGuard/
├─ Plugin.cs                 插件入口（IHasWebPages + 内嵌配置页）
├─ PluginConfiguration.cs    配置模型
├─ Core/
│  ├─ CloudDriveGovernor.cs  限速 / 并发 / 熔断
│  ├─ StrmFile.cs            strm 解析
│  ├─ StrmStateStore.cs      状态库（JSON）
│  ├─ StrmGuardRuntime.cs    运行时 + 该不该跑（静默/播放感知）
│  ├─ StrmLibraryHelper.cs   库查询助手
│  └─ MediaInfoCache.cs      媒体信息旁车 导出/恢复
├─ MultiVersion/
│  └─ MultiVersionPlanner.cs 多版本识别与改名计划
├─ Tuning/
│  └─ ServerTuner.cs         服务端体检 / 安全项应用 / 内存回收
├─ Tasks/                    8 个定时任务
├─ Scrape/                   NameParser / TmdbClient / NfoWriter / ArtworkDownloader
├─ Subtitles/                OpenSubtitlesClient / SubtitleText
├─ Providers/                StrmMediaSourceProvider（beta）
├─ Api/                      StrmGuardService（7 条 REST 路由）
└─ Configuration/            configurationpage.html（内嵌）
```
