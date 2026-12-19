# STRM Guard

> 给 **Emby** 用的 `.strm` / 网盘库治理插件：把入库、探测、刮削、字幕、补图这些对外发请求的动作收进一道可控的闸门，
> 让网盘库不被风控、让几千条 strm 快速入库、让中文元数据真的刮得到。

版本 **0.1.35** ｜ 目标框架 `netstandard2.0` ｜ 一套源码三目标编译 ｜ 支持 Emby **4.9 / 4.10**

| 你的 Emby 版本 | 装哪个包 |
|---|---|
| 4.10.1.0 / 4.10.2.0 / 4.10.3.0 | `StrmGuard-0.1.35-4.10.2.0.zip` |
| 4.9.1.x | `StrmGuard-0.1.35-4.9.1.90.zip` |
| **4.9.0.x（含 4.9.0.38、xiaoya 改版）** | **`StrmGuard-0.1.35-4.9.0.38.zip`**（装 4.9.1.90 包会报 `Could not load MediaBrowser.Controller, Version=4.9.1.90`） |
| 4.8.x | `StrmGuard-0.1.35-4.9.1.90.zip`（能加载，服务端优化里的连接数项会自动跳过） |

三个包内容完全一致，区别只在编译时引用的 Emby 程序集版本。包名后缀就是它对应的服务端版本号。

---

## 一、这是什么

一个 Emby 服务端插件。它不生产资源，只负责把「已经堆在那里的一堆 strm」管好：

- **入库**：扫 strm 目录，把变化的文件精准上报给 Emby，而不是整库重扫；
- **探测**：对缺码流的条目做一次探测，结果落盘，之后不再碰网盘；
- **刮削**：文件名解析 → TMDB（中文优先）→ 豆瓣 / OMDb / Fanart 补充 → 写 NFO + 海报；
- **字幕**：OpenSubtitles 搜索下载，GBK 老字幕自动转 UTF-8；
- **护栏**：插件自己的对外请求统一走「按域名限速 + 并发上限 + 熔断 + 静默时段」（被它接管的 Emby 内置元数据获取器只共享代理出口，不计入域名限速，避免拖慢原生刮削）；
- **顺手**：媒体信息旁车、缺失海报补充、多版本合并、服务端参数体检、局域网出站代理。

配置全部在 Emby 后台的插件页里点点点，不用改 XML。

## 二、它解决什么问题

先说清一件事：**Emby 原生不会对 `.strm` 里的地址发探测请求**，所以「一扫描就触发网盘风控」通常不是 Emby 默认行为。
真实的风暴来自这四类动作，都在本插件的管辖范围里：

| 请求来源 | 默认的糟糕行为 | 本插件的处理 |
|---|---|---|
| 库扫描 | 全库 `Library Scan`，反复读目录与文件头 | 改成**增量上报**，只上报变化的文件 |
| 媒体信息探测 | 对 strm 目标做 probe，一集一次，每次都过网盘 | **一次性探测 + 结果落盘**，探过就不再探 |
| 元数据刮削 | 每个条目打一次 TMDB，图片再打好几次 | 独立限速通道 + 结果落盘，失败不重试风暴 |
| 字幕下载 | 逐个条目搜外挂字幕站 | 独立限速通道 + 只在缺字幕时请求 |

一句话定位：**做网盘前面那道闸门** —— 插件自己的所有外发请求收进一个可按域名限速、可熔断、可静默的通道里。

## 三、功能矩阵

| 模块 | 开关（默认） | 做什么 | 产出 |
|---|---|---|---|
| 增量入库 | `EnableInventory`（开） | 比对 mtime/size，只把变化的文件上报给 Emby | 新条目自动入库，不触发全库扫描 |
| 失效检测 | `ValidateStrmTargets`（关） | 对 strm 目标发一次 `Range: bytes=0-1` 探活 | 状态记 `ok` / `dead` |
| 媒体信息探测 | `EnableProbe`（开） | 对缺码流的条目做一次 probe | 写回时长 / 编码 / 分辨率 |
| 媒体信息旁车 | `EnableMediaInfoCache`（关） | 码流写成 `同名-mediainfo.xml`，重建库时零请求回填 | 旁车 xml |
| TMDB 刮削 | `EnableScrape`（关） | 文件名解析 → TMDB（中文优先）→ NFO + 海报 | `<名>.nfo`、`poster.jpg`、`fanart.jpg` |
| 缺失海报补充 | `EnablePosterFill`（关） | 只给没封面的条目补图，写进 Emby 图像表 | `poster.jpg`、`fanart.jpg` |
| 多版本合并 | `EnableMultiVersion`（关） | 同片多版本按 Emby 硬规则改名合并，默认只空跑 | CSV 报告 / 客户端版本切换 |
| 字幕落地 | `EnableSubtitle`（关） | OpenSubtitles 搜索下载 + GBK→UTF-8 | `<名>.zh-cn.srt` 等 |
| 多源刮削 | `EnableDouban` / `EnableOmdb` / `EnableFanart`（关） | TMDB 打底，豆瓣补中文评分简介，OMDb 补 IMDb，Fanart 补 logo | NFO 多源 `<ratings>`、`clearlogo.png` |
| 服务端优化 | 走体检页 | 查连接数 / DB 缓存 / 库监视去抖，一键写安全值，可强制回收内存 | 体检报告 + Emby 配置调优 |
| 局域网出站代理 | `OutboundProxyEnabled`（关） | 只让刮削站域名借道，网盘直链照旧直连 | TMDB / 豆瓣 / 字幕站在墙内可用 |
| 媒体库范围 | `LibraryScopeIds`（空 = 全部） | 勾选库范围，所有任务只处理范围里的文件 | 一处勾选，全站生效 |
| 批量改库设置 | 页面按钮 | 多选库后一键开实时监控 / TMDb / 原生多版本合并 / 字幕语言 | 写回 Emby `LibraryOptions` |
| 网盘闸门 | 恒开 | 全局限速 + 并发 + 熔断，`/StrmGuard/Status` 可查 | 域名请求统计 |

**8 个计划任务注册后不带任何触发器，都是「手动触发」**。本插件不会在你装完之后自己跑起来占带宽。
要用定时，去 Emby 后台 → 计划任务 → 分类 `STRM Guard`，点目标任务右侧的 `+` 加一条自己的触发器
（例如「STRM 服务端优化与内存回收」每天 04:00）。自己加的触发器升级插件也不会被清掉。
在「立即执行」里点按钮同样是手动跑一次。

三个开关默认是关的，需要时自己打开：**有人在看时不干活**（`PauseOnPlayback`）、**每日维护任务**（`EnableMaintenance`）、
**媒体信息旁车**（`EnableMediaInfoCache`）。前两个只是行为保护，不需要额外成本；旁车会往媒体库目录里多写一批 xml。

插件的缓存与日志有上限：体检报告 / 多版本 CSV 默认留 30 天，`/config/data/StrmGuard` 总计超过 200 MB 就从最旧的报告往前删，
豆瓣缓存超过 20000 条按最久未访问淘汰，写盘残留的 `*.tmp` 超过 1 小时自动清。「服务端优化」页的「存储与缓存清理」
能看到当前占用，也能一键立即清理或按上限强制清理。`state.xml`（条目状态库）永不自动删除。

## 四、安装

产物是 **两个 dll + 一个版本指纹**，必须**平铺在 `plugins/` 根目录**，不能建子目录：

```
plugins/StrmGuard.dll                        ← 放这里
plugins/System.Text.Encoding.CodePages.dll   ← GBK 字幕转码用，缺了老中字会乱码
plugins/build-info.txt                       ← 记录自己是 4.9.0.38 / 4.9.1.90 / 4.10.2.0
```

> 放进 `plugins/StrmGuard/StrmGuard.dll` 时 Emby 会**静默忽略**：不加载、不报错、插件列表里什么都没有。
> 这是排查「装不上」的第一条。

### 4.1 Docker

```bash
pkg=StrmGuard-0.1.35-4.10.2.0        # 4.9.0.x 用 4.9.0.38，4.9.1/4.8 用 4.9.1.90
docker cp $pkg/StrmGuard.dll emby:/config/plugins/
docker cp $pkg/System.Text.Encoding.CodePages.dll emby:/config/plugins/
docker restart emby
docker logs --tail 80 emby | grep -i strmguard    # 应看到 Loading StrmGuard, Version=0.1.35.0
```

部分改版镜像（如 xiaoya 4.9）的 programdata 不在 `/config`，`docker cp` 会报找不到路径，改用标准输入灌进去：

```bash
docker exec -i emby sh -c 'cat > /config/plugins/StrmGuard.dll' < $pkg/StrmGuard.dll
```

路径不确定时：`docker inspect emby --format '{{range .Mounts}}{{.Source}} -> {{.Destination}}{{"\n"}}{{end}}'`。

### 4.2 Windows（官方安装版）

```powershell
Stop-Service -Name EmbyServer -ErrorAction SilentlyContinue
$dst = Join-Path $env:APPDATA 'Emby-Server\programdata\plugins'
Copy-Item .\StrmGuard-0.1.35-4.10.2.0\*.dll $dst -Force
Start-Service -Name EmbyServer
```

### 4.3 群晖 / 威联通

插件目录通常是 `/var/packages/EmbyServer/target/var/plugins`（群晖）或
`/share/CACHEDEV1_DATA/.qpkg/EmbyServer/var/plugins`（威联通），放进去后在套件中心重启 Emby。

### 4.4 装好怎么验证

1. 后台 → 插件 → 我的插件，出现 **STRM Guard**；
2. 计划任务里出现 `STRM Guard` 分类下的 8 个任务；
3. 左侧边栏能进插件页，顶部 6 个页签都能切过去。

## 五、首次配置（10 分钟）

别一次全开，按顺序来。

**① 只开入库**

- `STRM 根目录` 填服务端能看到的真实路径（Docker 填容器内路径），多个用 `;` 分隔；
- 其余保持默认；
- 去计划任务手动跑一次「增量入库」，日志里应出现 `扫描到 N 个 strm，新增/变更 M 个`，**且不触发全库扫描**。

**② 把「库监视去抖」改到 30 秒**

服务端优化 → 参数体检 → 点「立即执行」。这一项决定 strm 上报后多久能被看到（4.10 默认 90 秒、4.9 常见 300 秒）。

**③ 开探测**

保持 `ProbePerMinute = 6`（约 10 秒一个），跑一次「媒体信息探测」。看「域名请求计数」增长是否平缓；
网盘开始 403/429 就把它降到 2~3。

**④ 开刮削（需要 TMDB Key）**

去 <https://www.themoviedb.org/settings/api> 申请免费的 **API Key (v3 auth)**，填进 `TMDB API Key`，语言保持 `zh-CN`。
推荐起步值：

| 字段 | 推荐 | 说明 |
|---|---|---|
| `ScrapePerMinute` | 15 | 每分钟发几个请求；首次回库可临时调大，回完记得调回 |
| `ScrapeConcurrency` | 4 | 同时跑几条，网盘库别超过 6 |
| `ScrapeMaxPerRun` | 200 | 单次电影上限 |
| `ScrapeSeriesPerRun` | 60 | 单次剧集上限（一部剧要写 tvshow.nfo + 2 张图） |
| `ScrapeLanguages` | `zh-CN,zh-TW,en-US` | 按顺序取第一个有简介的 |

**⑤ 字幕（可选）**

OpenSubtitles 现在**只支持 API Key**，在刮削源管理页填 `OpenSubtitles API Key` 即可。
字幕任务依赖刮削结果（要有 `TmdbId`），没刮到的不处理。

### 墙内拉不到 TMDB / 豆瓣时

在首页「代理服务器」填局域网 HTTP 代理（例如 `http://192.168.0.111:20171`，clash 的 mixed / http 端口），点「应用」：
写配置 → 接管 Emby 内置元数据获取器 → 顺手测一次链路。结果最多四行：可用与延迟、走代理还是直连、
不可用时的排查建议；「直连对照」是不经代理再试一次。分区标题下面单独一行显示已接管几个内置元数据获取器。
只支持 HTTP 代理，socks5 端口请改填它的 http 端口。

## 六、页面导览

配置页顶部是一排 6 个页签，点哪个显示哪个面板，切走再回来还停在上次那一页；
页签跟着页面一起滚（不吸顶）。改完点该面板底部居中的「保存插件配置 / 应用」按钮生效。

| 页签 | 管什么 |
|---|---|
| **StrmGuard** | 总开关、库路径与入库节奏、媒体库范围、播放感知与每日维护、代理服务器、版本信息 |
| **媒体信息探测** | 探测节奏、上限、失败重试、媒体信息旁车 |
| **刮削源管理** | 重试与立即执行、刮削节奏、剧集刮削、TMDb 与图片、元数据获取器顺序、多源聚合、缺失海报补充 |
| **媒体库设置** | 各库当前状态（可勾选）、批量写库配置、查看缺少的集 |
| **服务端优化** | 总览、参数体检（只读，带「生效方式」标签）、域名请求计数、立即执行 |
| **实验性功能** | 拼音首字母排序、多版本合并、播放源接管与目标地址探测（默认关） |

## 七、常见问题

**Q：装了插件，插件列表里没有。**
九成是把 dll 放进子目录了，必须在 `plugins/` 根目录。

**Q：strm 同步进来了，库里要等好几分钟才出现。**
这是 Emby 自己的 `LibraryMonitorDelaySeconds`，不是插件。去服务端优化点「立即执行」，会改成 30 秒。

**Q：刮了几百条就 429 / 403。**
先降 `ScrapePerMinute` 到 8~10、`ScrapeConcurrency` 到 2，再看「域名请求计数」里的熔断次数。
熔断期内插件会主动停手，等冷静期过去再继续。

**Q：中文片名搜不到。**
解析器对中文名会优先按中文搜；`ScrapeLanguages` 的顺序决定取哪一版简介。搜不到会记 `TMDB 未匹配`
并写入时间戳，不会每轮重复烧配额；要重试用「重置刮削标记」。

**Q：剧集只刮了剧，没刮分集。**
分集刮削依赖季集号解析（`S01E02`、`第1集`、`[01]` 都能认）。解析不出季集号的目录建议规范命名。

**Q：多版本合并会把文件改名吗？**
默认 `MultiVersionDryRun = 开`，只出 CSV 报告不改任何文件。确认报告没误判再关掉演练。

**Q：普通 Emby 账号能调 `/StrmGuard/*` 接口吗？**
不能。Emby 的 `[Authenticated]` 只判断「这个 token 属于某个有效用户」，不代表管理员；
插件从 0.1.35 起在每个接口内再加一道 `Policy.IsAdministrator` 校验，非管理员一律
`403`，并在 Emby 日志里记一条 `拒绝非管理员访问 <路径> - <原因>`。
用 `api_key` 调用按管理员放行（Emby 里 API Key 本身就是管理级凭据，能调所有 admin 接口）。
唯一例外是已停用的 `/StrmGuard/Proxy`，它固定回 `410`，给旧客户端留的提示。

## 八、数据在哪、怎么备份

| 内容 | 位置 |
|---|---|
| 插件配置 | `plugins/configurations/StrmGuard.xml`（Emby 自己管理，别手改） |
| strm 状态库 | `plugins/StrmGuard/state.xml`（mtime/size/刮削标记；删了只会导致下次全量重扫） |
| 旁车 mediainfo | 与 strm 同目录的 `<名>-mediainfo.xml` |
| 多版本报告 / 体检报告 | `plugins/StrmGuard/` 下的 `multiversion-*.csv`、`server-health-*.txt` |

要备份就备份 `state.xml` 与 `StrmGuard.xml`，加起来通常几百 KB。

## 九、版本与更新

- 完整版本历史：[更新记录](更新记录.md)
- 仓库：<https://github.com/tgszy/StrmGuard>
- 升级方式：停服务 → 覆盖 dll → 起服务。配置与状态库向前兼容，不需要清空。
- 页面上的「检测更新」只读 GitHub 的 tag 列表，不会自动下载或替换 dll。

---

> **免责**：自用插件，按「尽力而为」提供。改库配置、改文件名、删条目都带风险，
> 高风险开关默认关闭，执行前请先备份 `library.db` 与 `state.xml`。
