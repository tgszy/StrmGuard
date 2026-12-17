# Emby 服务端调优清单：连接数 / 数据库缓存 / 内存

面向 **几万条 strm 的大库**。所有参数都在 `ServerConfiguration`（落盘为 `config/system.xml`），插件通过 `IServerConfigurationManager.Configuration` + `SaveConfiguration()` 修改。

> **不要直接 nano 编辑 `system.xml`**：Emby 运行期以内存配置为准，关机时会把它写回去，你的手改会被静默覆盖。要么用插件接口，要么停服务再改。

---

## 1. 先量体积，再调参数

调参前必须知道三个数：`library.db` 大小、`cache` 目录大小、进程工作集。

```bash
# Docker（容器名 emby，config 挂在 /opt/emby/config）
docker exec emby sh -c "ls -lh /config/data/library.db*; du -sh /config/cache"
docker stats --no-stream emby

# Windows
$pd = "$env:APPDATA\Emby-Server\programdata"
Get-ChildItem "$pd\data\library.db*" | Select-Object Name,@{n='MB';e={[math]::Round($_.Length/1MB,1)}}
'{0:N0} MB' -f ((Get-ChildItem "$pd\cache" -Recurse -File | Measure-Object Length -Sum).Sum/1MB)
Get-Process EmbyServer | Select-Object WorkingSet64,@{n='MB';e={[math]::Round($_.WorkingSet64/1MB)}}
```

插件里的等价入口：`GET /StrmGuard/Server`（返回 `libraryDbMb` / `cacheMb` / `workingSetMb` / `managedHeapMb` / `totalAvailableMb`）。

经验分档：

| library.db | 规模定位 | 关注点 |
|---|---|---|
| < 200 MB | 小库（< 5k 条目） | 默认值基本够，不用调 |
| 200 ~ 800 MB | 中库 | 缓存给到 512 左右，关掉自动 ANALYZE |
| > 800 MB | 大库 | 缓存 ≥ 1 GB 且**连接数保持 1~3**，关机优化关掉 |
| > 3 GB | 超大库 | 优先考虑拆库（电影/剧集/4K 分库），调参收益递减 |

---

## 2. 参数逐条（含公式与风险）

| 参数（system.xml 名） | Emby 默认 | 建议值 | 依据 / 风险 |
|---|---|---|---|
| `MaxLibraryDbConnections` | 5（4.9 起多连接池） | 4 核 → 3；8 核 → 4；16 核 → 5 | 每条连接各持一份 SQLite page cache，**内存随连接数成倍增长**。只解决"并发扫描时 SQLITE_BUSY"，不解决慢查询。改完必须重启 |
| `DatabaseCacheSizeMB` | 512 左右 | `min(library.db MB × 1.5, min(可用内存/6, 1024))`，且连接数 >1 时**压到 512** | 缓存越大，随机读越少；但多连接下总占用 = 单值 × 连接数 |
| `DatabaseAnalysisLimit` | 400 | 大库（db > 500 MB）设 **0** | 自动 ANALYZE 会在扫库后重写统计信息，几万条目时一次能跑十几分钟，期间库锁竞争明显 |
| `OptimizeDatabaseOnShutdown` | true | 大库设 **false** | 关机时做优化会让"重启"变成"等 10 分钟"，且掉电有风险 |
| `VacuumDatabaseOnStartup` | false | 需要瘦身时一次性设 **true** | Emby 启动时执行 VACUUM/ANALYZE/REINDEX，跑完自己改回 false；3 GB 库大约 5~15 分钟，期间别开客户端 |
| `SimultaneousStreamLimit` | 0（不限） | 2~4（按上行带宽定） | 防"一个人开 6 个 4K 把家宽打满"。strm 直连网盘时它限制的是 Emby 转码并发，直连播放不占 |
| `RemoteClientBitrateLimit` | 0 | 有外网观看时设 8~15 Mbps | 只有转码才生效 |
| `LibraryMonitorDelaySeconds` | 0~5 | **30** | 网盘挂载点会在短时间内喷大量 inotify 事件，延迟合并能显著减少重复扫描 |
| `ImageExtractionTimeoutMs` | 0（不限） | **3000** | 远端图片/截图取不到时别死等 |
| 静默 / 播放感知 | — | 本插件 `PauseOnPlayback` + 静默时段 | 有人在看时不跑 probe/刮削，避免抢带宽与锁 |

四条公式把它写死成可执行判断（`Tuning/ServerTuner.cs` 里就是这个逻辑）：

```
连接数  = cores >= 8 ? 5 : cores >= 4 ? 4 : 3
缓存上限 = min(RAM可用 / 6, 1024)                 // MB
缓存建议 = min(dbMB * 1.5, 缓存上限)
         if 连接数 > 1: 缓存建议 = clamp(缓存建议, 96, 512)
ANALYZE   = dbMB > 500 ? 0 : 400
关机优化  = dbMB > 500 ? false : true
```

---

## 3. 一键应用（插件接口）

```bash
TOKEN=你的api_key; BASE=http://192.168.1.10:8096

# 1) 看体检结果（当前值 / 建议值 / 是否可自动应用 / 理由）
curl -s "$BASE/StrmGuard/Server?api_key=$TOKEN" | jq '.items[] | {label,current,recommended,safeToApply}'

# 2) 应用安全项（只改不会中断播放的参数）
curl -s -X POST "$BASE/StrmGuard/Server/Apply?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Vacuum":false}'

# 3) 大库瘦身：安排「下次启动整理数据库」，然后自己挑个时间重启 Emby
curl -s -X POST "$BASE/StrmGuard/Server/Apply?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Vacuum":true}'
```

配置页也有对应按钮：**读取体检结果 / 应用安全项 / 安排下次启动整理数据库 / 立即回收内存**。

自动应用范围（`SafeToApply`）：`MaxLibraryDbConnections`、`DatabaseCacheSizeMB`、`DatabaseAnalysisLimit`、`OptimizeDatabaseOnShutdown`、`SimultaneousStreamLimit`、`LibraryMonitorDelaySeconds`、`ImageExtractionTimeoutMs`。
`VacuumDatabaseOnStartup` **不自动开**——它会让下一次启动变慢，必须由人显式决定。

---

## 4. 内存：谁在吃，怎么回收

Emby 常驻内存的大头：SQLite page cache（受 `DatabaseCacheSizeMB × 连接数` 控制）→ .NET 托管堆（扫描/刮削会产生大量短命对象）→ 图像/转码缓冲。

三条实操：

1. **别用"定时重启"掩盖内存泄漏**。先把 `DatabaseCacheSizeMB` 与连接数配对算清楚（见 §2 公式），多数"越跑越胖"是缓存配置与连接数相乘的结果。
2. **扫库/刮削后做一次完整 GC**：`POST /StrmGuard/Maintenance`（或配置页「立即回收内存」），走 `GC.Collect(2, Forced, blocking)` + `WaitForPendingFinalizers`，返回回收前后工作集。日常由 `StrmGuardMaintenance` 每天 04:00 自动做一次并留报告。
3. **把大任务挪到低峰**：`StrmGuardProbe` 默认 2 小时一轮、`StrmGuardMediaInfo` 6 小时，配合静默时段（默认 02:00–06:00）与播放感知，能把"扫库时卡顿"压到几乎不可感知。

> 说明：强制 GC 只能回收托管堆，**不会归还 SQLite 的 page cache**。缓存类内存要降下来只能调 `DatabaseCacheSizeMB` 并重启。

---

## 5. 推荐落地顺序

| 步 | 动作 | 验证 |
|---|---|---|
| 1 | 量 `library.db` / `cache` / 工作集，记下来做基线 | `GET /StrmGuard/Server` |
| 2 | `LibraryMonitorDelaySeconds = 30`、`ImageExtractionTimeoutMs = 3000` | 网盘目录批量变更时，日志里重复扫描次数下降 |
| 3 | 连接数按核数降到 3~5；缓存按公式设 | 重启后 `docker stats` 看内存曲线，扫描时无 `SQLITE_BUSY` |
| 4 | 大库关 `OptimizeDatabaseOnShutdown`、`DatabaseAnalysisLimit = 0` | 关机/重启时间回到正常 |
| 5 | 挑夜里做一次 `Vacuum=true` + 重启 | `library.db` 体积下降（大库常见 10%~30%） |
| 6 | 观察一周，再决定是否加 `SimultaneousStreamLimit` | 外网播放是否被限速影响 |

回滚方式：所有项都可以再调回原值 + `SaveConfiguration()`（插件会即时保存），或者停服务后整份 `system.xml` 覆盖回来。**不要只改文件不重启**。

---

## 6. 常见误配

| 现象 | 常见原因 | 处置 |
|---|---|---|
| 扫库后内存暴涨不回落 | `DatabaseCacheSizeMB` 大 + `MaxLibraryDbConnections` 也大 | 缓存 ≤ 512 或连接数回到 1~2 |
| 重启要等十几分钟 | `OptimizeDatabaseOnShutdown = true` 且库 > 1 GB | 关掉；瘦身改用 `VacuumDatabaseOnStartup` 单次执行 |
| 扫描时客户端转圈 | `DatabaseAnalysisLimit` 非 0，扫完就 ANALYZE | 设 0 |
| 网盘挂载点抖动导致反复扫库 | `LibraryMonitorDelaySeconds` 太小 | 30 秒 |
| 播放中突然卡一下 | 后台 probe/刮削在抢带宽 | 开 `PauseOnPlayback` + 静默时段 |
