# STRM Guard — Emby Server 插件

> 一个面向 **.strm 资源 / 网盘风控 / 入库 / 刮削 / 字幕 / 多版本 / 局域网代理 / 服务端调优** 的 Emby 插件。
> 版本 0.1.30 ｜ 目标框架 netstandard2.0 ｜ 一套源码三目标编译
>
> | 你的 Emby 版本 | 装哪个包 | 说明 |
> |---|---|---|
> | 4.10.1.0 / 4.10.2.0 / 4.10.3.0 | `StrmGuard-0.1.30-emby410.zip` | 按 4.10 SDK 编译，`OpenMediaSource` 带 `consumerId` 参数 |
> | 4.9.1.x | `StrmGuard-0.1.30-emby49.zip` | 按 NuGet SDK 4.9.1.90 编译 |
> | **4.9.0.x（含 4.9.0.38、xiaoya 版）** | **`StrmGuard-0.1.30-emby490.zip`** | 用服务端自带 4.9.0.38 程序集编译；装 emby49 会报 `Could not load MediaBrowser.Controller, Version=4.9.1.90` |
> | 4.8.x | `StrmGuard-0.1.30-emby49.zip` | 能加载，但服务端体检里的连接数项会自动跳过 |
>
> 三包内容完全一致，区别只在引用的 Emby 程序集版本。**插件必须平铺在 `plugins/` 根目录，Emby 不扫子目录。**

---

## 更新记录

### 0.1.30

主题：**修掉「所有 POST 都读不到返回数据」这个总病根 + 代理按钮合一 + 媒体库按类型筛选 + 定版复核（13 项）。**

> 发布状态：**定版已覆盖发布（含下拉修复的二次追加）**。代码即 tag `v0.1.30` 指向的提交，Release 资产（三个 zip）均已按最新内容重打，
> 版本号仍是 0.1.30（同版本号内修复，靠脚本页改名绕缓存）。

- **总病根**：Emby 4.10 的 `ApiClient.ajax` 在某些情况下 resolve 的不是响应体，而是 jqXHR / Response（带 `status:200`，
  却没有业务字段）。于是所有 POST 都读不到数据：代理测试永远显示「不可用」、抓取器保存没反馈、应用到内置抓取器「没有返回信息」，
  全是这一个原因。现在改为自己 `fetch` + 显式 `res.text()` 再 `JSON.parse`，拿不到 token 时才退回 Emby 的 ajax
- **为什么改了没生效**：Emby 用插件版本号当 js 的 cache buster，版本号不变浏览器就一直吃旧缓存。
  这次起每批改动都升版本号（0.1.29 → 0.1.30），改完硬刷新一次必定拿到新脚本
- **代理「测试」改「应用」**：一次做完三件事 —— 写入地址 → 立刻接管内置抓取器 → 顺手请求一次 TMDB 验证并显示耗时。
  实测：`http://192.168.0.111:20171` → **可用，1759 ms（HTTP 401 = 链路可达）**；地址漏 `http://` 前端自动补全
- **媒体库当前状态**：类型显示成人话（`movies` → 电影、`tvshows` → 剧集）；新增「仅电影」「仅剧集」，
  按库类型一键收窄治理范围并立即保存（实测 4 个库点「仅电影」→ 勾选变成 3 个电影库，剧集库自动取消）
- **豆瓣官方插件保留**：实测官方 `Douban.dll` 没有接管库 provider（库选项里只有 `TheMovieDb`），与本插件不冲突

#### 0.1.30 二次追加（同版本号，2 项）

- **「媒体库范围」下拉点不开（真 bug）**：首页那个媒体库多选下拉的触发按钮 `#sgLibPickerBtn` 上，
  `data-ms-toggle` 只写了属性名、漏了 `="sgLibPicker"`。JS 取到空串后进 `togglePicker('')`，第一行
  `if (!id) return;` 直接返回，面板永远不展开 —— 点上去一点反应都没有。另外两个下拉（字幕下载语言、
  字幕优先级）属性值是完整的，所以能正常打开。补上值后实测：点开显示 7 个库、全选/清空、2/7 已选，
  勾选实时写回服务端
- **「治理范围（媒体库勾选）」改名「媒体库范围」**：h3 改成「媒体库范围」，字段标签改「媒体库范围（多选下拉）」，
  正文与脚本里其余 18 处「治理范围」术语一并统一（含「应用到媒体库范围内的库」两个按钮），逻辑不动

#### 0.1.30 定版审核（同版本号修复，13 项）

正式定版前把 15,000 行代码逐个功能过了一遍（97 个配置项 × C# 引用 × 前端控件全量核对、27 条路由与前端调用对齐、坏味道扫描），
修掉 8 项功能缺陷、5 项健壮性问题。版本号按约定仍是 `0.1.30`。

**P0：会直接让功能「看着有、实际不干活」的三处**

| 现象 | 根因 | 现在的行为 |
| --- | --- | --- |
| 媒体库里海报一个都没有、勾「无图」也补不上 | 剧集循环先判断「这剧刮过没」，`LastScrapeUtcTicks != 0` 直接跳过，范围判定在它之后 —— 上次失败/上次 TMDB 没图的剧**永不再试** | 顺序反过来：**先按「缺什么」判范围，再判要不要重试**；已刮过的走退避（新配置 `ScrapeSeriesRetryHours`，默认 6 小时，0 = 旧行为） |
| 单集剧照永远为 0 | 单集分支只写 `episodedetails`，根本没下载过 `still_path` | 下载 `SxxEyy-thumb.jpg` 落到 strm 同目录、写进 NFO 的 `<thumb>`、并用 `SaveImages` 登记到 Emby（不登记的话详情页还是空） |
| 只剩一个媒体库时取消不了勾选 | 前端 `commitScope()` 硬拦：「最后一个库不能取消」 | 允许取消到 0 个；0 个在服务端语义是「全部库」，所以恢复成全选并明确提示，不再「点了没反应」 |

**P1：缺口补齐**

- **TMDB 剧集组（Episode Group）**：新增 `GetEpisodeGroupsAsync` / `GetEpisodeGroupAsync` 与 4 个模型类。
  单集先按标准季集查，查不到或没简介且开了开关时，退回剧集组按**绝对集号**匹配（动漫分割季、长番连号必需）。
  配置：`EnableEpisodeGroup`（默认关）、`EpisodeGroupType`（默认 2 绝对顺序，7 种可选）、`EpisodeGroupId`（指定某部剧的组，可选）
- **缺失海报补充不再跳过剧集**：`StrmPosterTask` 以前 `if (item is Episode) continue`，Series 连列表都不取。
  现在按「ProviderIds → 状态记录 → tvshow.nfo」取 TMDB id，专补 `poster.jpg` + `fanart.jpg`（不搜索、不猜，搜索归刮削任务）
- **剧集刮削改并发**：原先串行 + 每条 `Task.Delay(60000/ScrapePerMinute)`，一部剧要「搜索 + 详情 + 两张图」四次往返，
  60 部能干十几分钟。现在复用电影那套 `SemaphoreSlim(并发) + RateGate`，并发上限收到 4（剧集比电影重）
- **名字解析补两种集号写法**：`[GM-Team][名侦探柯南][1200][1080P]` 取方括号里最大纯数字当集号；`某某剧 - 12` 取尾部短横线后数字。
  以前这两种全丢集号，动漫单集被当电影刮或落到 S01E01
- **年份不再误伤片名**：`YearToken` 会把 1920–2049 一律抹掉，于是《1917》《2012》《2046》片名被清空。
  现在抹完没剩内容时，把第一个年份 token 还给片名（`Year` 仍取最后一个）

**P2：健壮性与一致性**

- 代理「应用」重复点击显示「覆盖 0 个」：已 wrap 的实例现在也计入覆盖（`ProviderProxy.TryPatch` 返回 true）
- `HttpClientProxy.SendAsync` 转发调用方的 `CancellationToken`（以前自建 CTS，任务停了请求还在跑）
- `ScrapeSeriesPerRun < 1` 的兜底从 150 改回 60，与注释、默认值、页面推荐值一致
- 空 `catch` 21 处保留：都是探测/日志兜底，吞掉比抛出去更安全（已在代码注释标注）

**文案清理**

- 实验性功能页「多版本合并」说明里残留的外部项目名已删（正文改为直接讲「只合并同一媒体库里的同一部片 / 同一集」），
  另外 3 处同类措辞在 CSS / JS / C# 注释里一并清掉，页面与代码都只描述本插件自己的行为

**两个新增 UI（刮削源管理 → 剧集刮削）**：`刮过但仍缺的剧，隔多久重试（小时）`、`TMDB 剧集组识别`（开关 + 组类型下拉 + 组 ID）。
两处都写了「管的是什么 / 推荐值 / 影响面」。

**升级后请按一次 `Ctrl+F5`**：Emby 用插件版本号当 js 的 cache buster，本次定版**不升版本号**，
所以脚本页换了新名字（`strmguardpagejs2`，旧名字同时保留以免老缓存 404 白屏），页面 HTML 也可能被浏览器缓存 —— 硬刷新一次即可看到新控件。

### 0.1.29

主题：**刮削提速 6 倍、豆瓣身份池、代理测试说人话、抓取器能看到新装插件、语言全部改下拉。**

- **刮削提速（20 秒/条 → 3.3 秒/条）**：电影循环由串行改成并发，新增配置「同时跑几条（并发）」默认 4；
  新增 `Core/RateGate.cs` 滑动窗口限速器，配额只在真发请求时领取，不再每条固定 `Task.Delay` 干等。
  豆瓣配额改为请求前领取，并新增「豆瓣只在缺中文简介/缺海报时查」开关（默认开），TMDB 已有中文简介和海报就不去打扰豆瓣
- **豆瓣身份池（多 UA / 多 Cookie 轮询）**：新增 `Scrape/DoubanIdentity.cs`。
  豆瓣**没有公开 API、没有 API Key**（2019 年已关闭），做不出「多 key 扩配额」，能做的是换身份摊开风控：
  内置 3 个移动端 UA 轮询，填了 Cookie 就一行一个跟 UA 配对轮询，撞 403/429 自动换下一个身份重试一次，而不是整轮熔断。
  入口在「刮削源管理 → 豆瓣」的折叠项「访问身份池」，默认关闭
- **代理测试说人话**：`OutboundProxy.Normalize()` 会把 `192.168.0.111:20171` 这种漏写协议头的地址自动补成 `http://`；
  `socks5://` 会直接告知「只支持 HTTP 代理」；失败时返回具体原因而不是一句「不可用」
- **抓取器能看到新装的插件**：「抓取器顺序」不再只列库里已启用的名字，改成枚举这台 Emby 上**所有**元数据/图片抓取器
  （新装的 Douban 点「重新读取」就能看到）。勾上=启用并参与排序，取消勾选=从库里移除；已启用项带序号，未启用项灰虚线
- **所有语言选择都改下拉，不许手输**：主语言、兜底语言改 `<select>`；字幕下载语言、字幕语言优先级改多选下拉（带全选/清空）
- **修「字幕下载语言点不开」**：按钮的 `data-ms-toggle` 是空值，点击后去操作了媒体库下拉，
  导致字幕语言面板永远不展开。现在补齐取值，并把展开逻辑泛化成「按钮 id → 面板 id」
- **OpenSubtitles 只保留 Api-Key**：新版 REST 的 `/login` 本身就要 Api-Key 头，没有 key 时用户名密码完全无用，界面已移除账号密码框

### 0.1.28

主题：**状态库写盘加固、剧集识别改按类型判断、缺集查询一次算完。**

- 状态库改 `MarkDirty` + 20 秒节流落盘 + 锁外序列化 + `File.Replace` 原子替换，避免半截 XML 把配置读废
- 剧集识别不再靠路径猜，改按 `BaseItem` 类型判断
- 「查看缺少的集」改成一次 `GetItemList` 按 `SeriesId` 分组算 min–max 空洞，不再逐集请求
- 拼音首字母排序开关进 `boolFields`，后端 `EnablePinyinSort` 早退；`save(silent)` 返回 promise，前端不再抢跑

### 0.1.27

主题：**把上一版搬过头的设置挪回来、缺集结果可按剧勾选、修掉「勾选取消不掉」。**

- **「批量设置」撤回成一块**：TMDb 元数据/图片、字幕下载语言、元数据语言从「刮削源管理」页搬回
  「媒体库设置 → 批量设置」，和实时监控、原生多版本、保存本地元数据并列，恢复成一个按钮
  `一键写入勾选库（只改选了值的项）`（`POST /StrmGuard/Libraries/Apply` 一次写六项）。
  刮削源管理页只留「源」相关的东西（配额、节奏、抓取器顺序、多源聚合、豆瓣、字幕源、补图）
- **修「表格里取消勾选取消不掉」**：治理范围同一份数据有两个视图（首页多选下拉 `.sg-lib`、媒体库表格 `.sg-lib2`）。
  之前在表格里取消，`commitScope()` 读两份视图的并集，下拉里那份还勾着 → 又被读回来，重渲染后勾选自己回来了。
  现在改动时先按 `data-id` 把另一份视图同步成同一状态再写模型
- **「最后一个库不能取消」仍是设计限制**（空范围 = 全部库，取消反而放大范围），提示文案已写明
- **查看缺少的集支持按剧勾选**：结果表新增「选」列、查询后默认全选，`POST /StrmGuard/MissingEpisodes/Fill`
  新增 `SeriesIds`，只重置勾选那几部剧的刮削标记，范围内其他剧完全不碰；一行没勾会拦下来提示
- **代理测试结果统一成一句话**：`可用，延迟 1560 ms（HTTP 401，经代理 http://…）` 绿色；
  `不可用，延迟 0 ms（直连，<原因>）` 红色。判断依据是后端 `available` 字段，不再出现「没有返回信息」

### 0.1.26

主题：**配置页信息架构重整，代理区文案收敛。**

- **代理区精简**：删掉整段「作用范围与神医助手一致」，标题回到「代理服务器」；白名单选项去掉「与神医助手一致」，
  只留「（推荐）」；删掉「应用到内置抓取器」按钮（抓取器接管现在由代理自己完成，保存即生效），
  改为一句话说明「Emby 内置 TheMovieDb / OpenSubtitles / OMDb 抓取器沿用同一套规则，保存配置时自动接管」
- **代理测试前端兜底**：拿不到 `message` 时依次回落到「HTTP 状态 + 耗时 + 是否经代理」→ 原始返回 → 「（空响应）」，
  不再吞成一句「没有返回信息」
- **新增「查看缺少的集」入口**（该版先放在实验性页，0.1.27 挪到媒体库设置页批量设置下方）：
  `GET /StrmGuard/MissingEpisodes` 按已入库季集号找断档，`POST /StrmGuard/MissingEpisodes/Fill` 重置这些剧的刮削标记
- 库级刮削设置（TMDb / 字幕语言 / 元数据语言）该版先搬到刮削源管理页，0.1.27 又搬回媒体库设置页

### 0.1.25

主题：**豆瓣真根因修掉（rexxar 端点）、拼音首字母排序、查看缺少的集。**

- **豆瓣排障的真根因**：`movie.douban.com/j/subject_suggest` 对未登录请求一律 `HTTP 200 + []`（带 `bid` cookie 也一样），
  于是每部片都被判成「豆瓣没有」→ 落 7 天占位 → 缓存永远命中不了。换成
  `https://m.douban.com/rexxar/api/v2/search/subjects?q=…&type=movie|tv`（不需要 Cookie）＋ 详情
  `…/rexxar/api/v2/movie|tv/{id}`。**坑点**：走 Emby 自带 `IHttpClient` 时 rexxar 稳定返回 `invalid_request_1284`
  （同 IP 用 curl/python 正常），所以 `DoubanClient` 改用原生 `HttpClient`（不走代理，25 s 超时）
- **豆瓣失败不再落占位**：区分「确实没有」与「请求失败/限流」，一轮内失败 3 次熔断；
  一轮汇总日志改成「命中 X / 占位跳过 Y / 明确无匹配 Z / 请求失败 W」；顺手清掉旧的 `0_*` 占位目录
- **新接口 `GET /StrmGuard/Douban/Test?Query=&Kind=`** ＋ 刮削源管理页「豆瓣自检」按钮：按片名走一遍搜索+详情，返回原始结果
- **拼音首字母排序**（实验性功能区，带开关 `EnablePinyinSort` / `PinyinSortOverwrite`）：`Core/PinyinSort.cs` 用 GB2312
  区位码反推首字母，`GET /StrmGuard/SortName` 预览 + `POST /StrmGuard/SortName/Apply` 写库。
  语义：Emby 建条目时 `SortName` 默认等于 `Name`，所以「等于原名」视为未定制可改，只有真手工改过才受 `Overwrite` 保护
- **查看缺少的集**：`GET /StrmGuard/MissingEpisodes` 按已入库季集号找 1…最大集号之间的空档（不联网、不猜 TMDB 总集数）
- **增量入库清失效状态**：一轮 inventory 清掉 7548 条已不存在的状态记录

### 0.1.24

主题：**代理作用范围默认白名单 + 豆瓣本地缓存。**

- **代理作用范围默认 `whitelist`**：只让白名单里的域名走代理，内置抓取器的接管仍由 `ProviderProxy` 完成
- **新增 `Core/DoubanCache.cs`**：豆瓣结果落本地缓存（默认 7 天），目录 `data/StrmGuard/douban/`，
  一次成功后同片不再请求豆瓣，直接读盘上的 `intro / rating / pic`

### 0.1.23

主题：**三个节奏旋钮讲清楚、严格「勾什么刮什么」、修电影管线误刮剧集。**

- **三个节奏旋钮各管一件事**（说明文案重写，页面上直接写「参考值」）：
  `ScrapePerMinute` 每分钟最多起几个条目（电影与剧集共用这一个闸门）、`ScrapeMaxPerRun` 一轮最多多少条电影、
  `ScrapeSeriesPerRun` 一轮最多多少部剧。三者互不替代
- **剧集刮削范围改成严格准入**（`无图 / 无缩略图 / 无简介 / 无中文简介 / 默认集标题` 多选，勾几项就是几项，之间是「或」）：
  一个都不勾 = 这一轮不刮剧集，任务日志会明写「本轮不刮剧集」
- **元数据刮削语言按勾选顺序排优先级**：第一个是主语言，缺项才落到第二、第三个；最终命中的语言记在条目状态里
- **修 0.1.20 带出来的串库问题**：电影管线误把剧集条目也刮了，清掉 373 个误写 nfo

### 0.1.22

主题：**只重试失败条目。**

- `POST /StrmGuard/Run` 支持 `{"Task":"failed"}`、`POST /StrmGuard/Reset {"What":"failed"}`：只把「上次失败」的记录重新排队，
  跳过本地已有 NFO 的，不再像「重置全部标记」那样整库 9000 多条重刮一遍
- 页面上对应「只重试失败条目」按钮 ＋「立即刮削一轮」，跑一轮的条数仍受「每轮最多刮多少条」限制

### 0.1.21

主题：**代理作用范围对齐神医助手（内置抓取器一起接管），条目识别加回退。**

- **`Proxy/ProviderProxy.cs`**：反射把 13 个内置抓取器（TheMovieDb / OpenSubtitles / OMDb / Fanart…）的 `HttpClient`
  换成走代理的实例，**Emby 原生刮削复活**——不用插件自己刮，也能在代理下拿到海报/简介（实测原生刮削为剧集 6225 拉到真海报）
- **`Scrape/TitleResolver.cs`**：条目名不可用时回退到父目录名，并把目录名里的 `tmdb-id`（`{tmdb-12345}`）当识别依据
- 代理入口仍然只做**出站**，播放链路不经过插件

### 0.1.20

主题：**剧集（Series）刮削。**

- `TmdbClient.GetTvAsync` + `NfoWriter.WriteSeriesNfo`：剧集写 `tvshow.nfo`（标题/简介/评分/海报/背景图），
  单部剧比一部电影重得多，所以另开 `ScrapeSeriesPerRun` 单独限流

### 0.1.19

主题：**API Key 账号池轮询（扩展配额）。**

- 四个源（TMDB / Fanart / OMDb / OpenSubtitles）各支持一串备用 Key，`Core/ApiKeyPool.cs` 轮询使用、失败自动跳到下一个
- 默认**不启用**：每个源下方有「是否启用账号池轮询」折叠开关，打开后才显示备用 Key 列表
- `POST /StrmGuard/KeyPool/Test` 逐个测 Key 可用性（不可用的单独标红，不影响主 Key）

### 0.1.18

主题：**页签细化到 6 个、首页按神医助手的观感重排、新增抓取器拖拽排序与「电影/电视剧 分开开关」的多版本合并。**

- **6 个页签**：`StrmGuard` / `媒体信息探测` / `刮削源管理` / `媒体库设置` / `服务端体检` / `实验性功能`
  - 原第二页「元数据刮削」拆成两页：**媒体信息探测**（网盘限速 / 熔断 / 静默时段 / 探测节奏 / mediainfo 旁车）
    ＋ **刮削源管理**（刮削速率 / TMDB / 豆瓣 / OMDb / Fanart / 字幕 / 补图 / 抓取器排序）
- **首页改名 `StrmGuard`**；版本信息块移到**本页末尾**；免责声明改成**默认折叠**（点标题才展开）并放在页面置顶
- **首页隐藏「STRM 根目录」**：路径靠容器映射，已经建好媒体库，字段留着只会误导。跳过目录名、每批数量、
  批次间隔、精准上报、播放感知与每日维护全部保留
- **代理区块改成神医助手的「启用代理服务器」形态**：一个开关 + 地址框 + 测试 / 直连对照两个按钮，
  生效方式与域名白名单收进「高级」折叠里；文案明确写「与播放无关」
- **新增抓取器排序**：`GET /StrmGuard/Fetchers?Type=Movie|Series` 读样本库的抓取器，
  `POST /StrmGuard/Fetchers/Order` 写回（同时改 `MetadataFetchers` 与 `MetadataFetcherOrder`）；
  前端原生 HTML5 拖动排序，显示名做中文映射（TheMovieDb→TMDb、NfoMetadata→NFO 元数据…）
- **治理范围至少要保留一个库**：全部取消时前端直接拦住并回退（空范围的语义是「全部库」，不能当「什么都不管」）
- **媒体库状态表新增「可写」列**：`可写` / `只读` 徽标，一眼看出哪些库批量写入会被跳过
- **实验性功能页的「多版本合并」改成神医助手同款方案**：电影 / 电视剧两个下拉（不改 / 合并 / 不合并）
  ＋ 「应用到治理范围内的库」，调 `POST /StrmGuard/Libraries/MultiVersion`；
  任务模式（report / metadata / rename）、演练、旁车改名收进下面的「高级」段落
- **服务端体检页排版整理**：总览卡片 → 参数体检表 → 域名计数 → 立即执行四段，按钮不再和表格混排

- **新增接口**：`GET /StrmGuard/Fetchers`、`POST /StrmGuard/Fetchers/Order`、`POST /StrmGuard/Libraries/MultiVersion`
- **「一键写入库设置」和底部「保存插件配置」不是一回事**（两个都留着，改名区分）：
  前者 `POST /StrmGuard/Libraries/Apply` 把实时监控 / TMDb / 本地元数据 / 字幕语言**写进 Emby 的库配置**（立即生效）；
  后者 `updatePluginConfiguration` 只把**插件自己的设置**存进 `StrmGuard.xml`

### 0.1.17

主题：**配置页按功能重排成 5 个页签，补上「版本信息 / 检测更新」和「代理测试」，批量库设置与治理范围统一成一份数据。**

- **5 个页签**（原来 通用/风控探测/刮削字幕/媒体库/服务端 全部打乱重排）：
  `首页` / `元数据刮削` / `媒体库设置` / `服务端体检` / `实验性功能`
- **首页 StrmGuard**：版本信息（插件版本 / 仓库地址 / 最新版本 + 「检测更新」）、仿神医助手的免责声明、
  总开关、库路径与入库节奏、播放感知与每日维护、治理范围（多选下拉）、局域网 / 出站代理（带两个测试按钮）
- **元数据刮削**：按「网盘防封控 / 刮削源防封控」两段分开——网盘限速熔断静默、探测与旁车、
  刮削速率与每轮上限、豆瓣 / OMDb / Fanart 各自配额、TMDB 与图片、字幕、缺失补图
- **媒体库设置**：一张表列出所有库的当前状态（实时监控 / TMDb / 本地元数据 / 原生多版本 / 字幕语言），
  每行带勾选框；批量设置区改成下拉选择，字幕语言是**多选下拉勾选框**；「一键更新」后逐库回显结果
- **治理范围与批量设置彻底互通**：首页下拉和第三页勾选框读写同一份 `LibraryScopeIds`，
  任何一边改动都会自动 `POST /StrmGuard/Libraries/Scope`，不会再出现「范围勾了 A、批量写到了 B」
- **服务端体检**：只留体检表 + 域名请求计数（新增「经代理」列）+ 9 个立即执行按钮
- **实验性功能**：播放源接管（beta）、strm 目标可达性、全库扫描、删除消失条目、多版本合并与重命名
- **新接口 `GET /StrmGuard/Version`**：读自身程序集版本，再查 GitHub 最新 tag。
  `releases/latest` 对只打 tag 的仓库会 404，自动退回 `tags` 列表取第一个。
  **该请求只按「出站代理开关」走，不看域名白名单**——查一次更新不该逼用户去改白名单
- **新接口 `POST /StrmGuard/Proxy/Test`**：真实发一次 `api.themoviedb.org/3/configuration`，
  返回走没走代理、HTTP 状态、耗时；`ProxyUrl:"direct"` 是强制直连对照。
  实机对照结果：经 `http://192.168.0.111:20171` → 401 / 1855 ms（链路通），强制直连 → 15 s 超时（被墙）
- 页签 key 换成 `home/scrape/library/health/lab`；旧 `sessionStorage.sgTab`（general/gate/…）匹配不到时自动回首页，
  不会出现「一个面板都不显示」的白页

### 0.1.13

主题：**媒体信息探测改成自研 ffprobe 链路，探测结果真进库；修容器时区偏移。**

- **放弃 `RefreshMetadata(EnableRemoteContentProbe)`**：4.10 实测调用后日志写「探测完成」，
  但库里 `MediaStreams` 全空、`RunTimeTicks` 仍为 null。改成直接 fork `ffprobe -print_format json`
  读 strm 里的直链，再走 `IItemRepository.SaveMediaStreams` 写回（与「旁车恢复」同一条路径）
- ffprobe 参数收着来：`-analyzeduration 6000000 -probesize 6000000 -rw_timeout 15000000`，
  只读文件头，不把整个网盘文件拉下来；外层再套 `ProbeTimeoutSeconds`（默认 45 秒），超时直接 Kill
- **自带 `JsonLite`（200 行递归下降解析器）**：插件上下文里加载不到 Emby 自带的 Newtonsoft
  （`Could not load file or assembly 'Newtonsoft.Json, Version=13.0.0.0'`），打包 Newtonsoft 又会抢类型
- 候选筛选分三档：从没探测过 → 记录说 ok 但码流丢了（返修）→ 失败且已过退避期；
  旧版 `HasMediaStreams` 与调用处取反叠加、只挑「已有码流」条目的 bug 一并修掉
- 失败写盘退避：`Status=fail` + `LastProbeUtcTicks`，`ProbeRetryHours`（默认 24 小时）内不再撞同一个坏地址；
  连续失败熔断阈值 3 → 8，零星坏条目不再打断整轮
- 探测成功顺手写 `同名-mediainfo.xml` 旁车，整库重建后可以零请求回填
- 新增三个配置项（都在「风控探测」页，带说明与参考值）：`单个条目超时（秒）` 45、
  `失败重试间隔（小时）` 24、`ffprobe 路径`（留空自动在 `/bin`、`/usr/bin`、`PATH` 里找）
- 容器补 `-e TZ=Asia/Shanghai`：原来容器是 UTC，「静默时段 2:00–6:00」实际命中的是北京时间 10:00–14:00，
  所有定时任务被静默跳过；Emby 自己的 Daily 触发器同样偏 8 小时
- 实机验证：`待探测 5 个（库里共 3991 个 strm，缺码流 3988 个）` → 5 条全部 `探测完成`，
  客户端读到 `hevc 1920x1080 / aac 2ch / 23.7 分`，旁车同时落盘

### 0.1.12

主题：**探测改自研 ffprobe 的内部迭代版**（未单独发布，直接并入 0.1.13）。

### 0.1.11

主题：**修探测候选筛选写反。**

- `StrmLibraryHelper.HasMediaStreams(item, onlyMissing)` 在 `onlyMissing=true` 时返回 `Count>0`，
  调用处又写了 `if (!HasMediaStreams(...)) continue;` —— 两层取反叠加，只挑「已经有码流」的条目，
  缺码流的永远进不了队列。日志实证 `待探测 0 个（库里共 2854 个 strm）`，而库里 2499 条全无码流
- helper 改名 `NeedsProbe`（缺码流返回 true，读不出异常也返回 true），`StrmProbeTask` 调用同步改
- 本版仍是 `RefreshMetadata` 实现，实机验证发现"假成功"，0.1.13 才真正解决

### 0.1.10

主题：**修「配置全空」致命 bug —— `PluginConfiguration` 必须用属性，不能用字段。**

- `GET /Plugins/{id}/Configuration` 返回 `{}`（2 字节）。根因：配置类的开关全是 **public field**，
  Emby 的 REST 层走 ServiceStack JSON 只认属性 → 序列化成空对象；POST 也反序列化到属性 → 改不动，
  配置页保存等于白点
- 70 个字段全部转成 `public T X { get; set; } = 默认值;`（XmlSerializer 对属性同样支持，老 XML 兼容）
- 实机验证：GET 返回 1837 字节 / 70 字段；POST 204；回读 `LibraryScopeIds=3 / ProbeMaxPerRun=30`；
  `/config/plugins/configurations/StrmGuard.xml` 落盘成功
- 同期验证增量入库可用：`共 2824 个 strm，其中 2824 个新增/变更` → `已向 Emby 上报 2824 个文件变更`

### 0.1.9

主题：**媒体库范围改成「下拉勾选框」，和神医助手一致。**

- 「媒体库」页原来的**表格内逐行勾选**改成**一个多选下拉**：点按钮展开勾选列表，
  每项是「勾选框 + 库名 + 库类型（只读库会标 `· 只读`）」，展开区顶部有「全选 / 清空」和 `已选 x/y` 计数
- 下拉按钮上的摘要文案实时更新：`全部媒体库（未限制）` / `已选 3/12 个：电影、剧集、动漫 等`
- **语义不变**：一个都不勾 = 全部库（以后新增的库自动纳入）；全勾也按全部库处理，存的是空值
- 原表格保留为**只读信息表**（库名 / 类型 / 路径 / 实时监控 / TMDb / 原生多版本），
  已在治理范围内的库名后带一个绿点 `●`
- 「一键应用到勾选的库」取的是下拉里勾的库；一个都没勾时按全部**可写**库处理，只读库自动跳过
- 交互同样走 document 级事件委托（展开 / 全选 / 清空 / 勾选摘要），不依赖节点时序
- 本版无后端改动，`StrmGuard.dll` 逻辑与 0.1.8 一致，仅配置页前端变化

### 0.1.8

主题：**修好「点页签没反应」，并把配置页排版理顺。**

- **根因（0.1.7 及之前全中）**：Emby 的 `viewmanager.normalizeNewView()` 会把 `options.view` 换成
  `div[data-role="page"]` 这个节点**本身**，所以控制器拿到的 `view` 就是 `#StrmGuardPage` 自己。
  而代码里用 `view.querySelector('#StrmGuardPage')` 去找页面 —— DOM 的 `querySelector` 只查子节点，
  查不到自身，永远返回 `null`，`initPage()` 里 `if (!page) return;` 就静默退出了。
  表现就是：页面显示正常，但**页签、保存、立即执行全部没反应，配置也不回填**。
- **修法**：新增 `pageEl()`，先判 `currentView.id === 'StrmGuardPage'`，再退化为子节点查询 / 整页最后一份；
  所有查询都走它
- **事件改成 document 级委托**（捕获阶段）：页签、`[data-save]`、`[data-run]`、`[data-reset]`
  不再逐个挂 `onclick`，节点后到、被重插、视图重建都不影响
- **补了重试**：控制器若比 DOM 先就绪，每 50ms 重试一次（最多 6 秒），不再"一次找不到就永远不初始化"
- **记住上次页签**：`sessionStorage.sgTab`，保存后刷新仍停在当前页
- **排版**：
  - 页签条改成胶囊段控（圆角底色 + 底部绿线），`position: sticky` 吸顶，窄屏可横滑不换行
  - 每个分区开头一句 `sg-lead` 说明（左边带绿竖线），取代过去一上来就是一堆开关
  - 宽屏（≥900px）同一分区字段自动两列，长文本框（STRM 根目录 / 域名 / API Key / 代理前缀）整行
  - 状态文案挪到工具条右侧，不再单独占一行
- **实测**：本地无头 Edge 按 Emby 的方式 `new controllerFactory(page)` 加载，点击 4 个页签面板正确切换
  （`gateDisplay=block / generalDisplay=none`）、`panelActive=1`、保存触发 1 次 `updatePluginConfiguration`、
  `data-run` 触发 `/StrmGuard/Run`、媒体库表格渲染出 1 行
### 0.1.7

主题：**配置页重做——按「神医助手」的样子做横向功能分区，每一项都带说明和参考值。**

- **横向 Tab 分页**：`通用 / 风控探测 / 刮削字幕 / 媒体库 / 服务端` 五页，切 Tab 不重新进页面、不重新拉配置；
  Tab 条可横向滑动，手机上不会挤成两行
- **分段结构**：每页按业务分成若干小节（总开关 / 库路径与入库 / 播放感知…），节标题用下边线分隔，
  和神医助手的 `通用 / 搜索 / 网络` 一致
- **每项都有说明 + 参考值**：开关下面跟一句「为什么开、开了会怎样」，数值型项写明参考值与边界，
  例如「115 实测超过 20 次/分容易连续 429，先 12」「批次间隔 800ms，太小等于没分批」
- **每个分区底部一颗整宽绿色「保存」**，和神医助手每页一颗保存一致；保存逻辑仍是同一套
  `getPluginConfiguration → updatePluginConfiguration → processPluginConfigurationUpdateResult`
- **表单观感**：输入框整宽圆角、聚焦描边走品牌绿 `#52b54b`，复选框用 `accent-color` 上绿勾；
  颜色全部用 `inherit` + 半透明边框，Emby 深色/浅色主题都不会出现"黑底黑字"
- **表格横向滚动**：媒体库范围、体检、域名统计三张表都包了 `overflow-x:auto`，手机上左右滑动看，不再把页面撑破
- 页面骨架仍是单片段（38 KB，`data-role="page"` ×1、`data-tab` ×5、`data-save` ×5），
  4.9.0.38 与 4.10.2.0 实机返回字节一致
### 0.1.6

主题：**后台入口修好——4.10 上点插件不再报错，4.9/4.10 都能从左侧「高级」分组直接进。**

- **修 `null is not an object (evaluating 'view.getAttribute')`**：4.10.2.0 上点插件图标必现的白屏报错。
  根因是 `configurationpage.html` 当时是一篇完整 HTML 文档（`<!DOCTYPE html><html><head>…<body>`），
  而 Emby 的前端是把插件页 HTML **原样注入**成一个片段，再由 `viewmanager.loadView()` →
  `normalizeNewView()` 用 `document.createElement('div').innerHTML = html` 后
  `querySelector('.view, div[data-role="page"]')` 取视图元素。取不到 → `view` 为 `null` →
  紧接着 `view.getAttribute('data-require')` 抛错，页面全白。
  现在 HTML 改成**纯页面片段**：以 `<div id="StrmGuardPage" data-role="page" …>` 开头，没有 doctype/html/head/body 外壳
- **侧边栏入口**：`PluginPageInfo` 增加 `EnableInMainMenu = true`、`DisplayName = "STRM Guard"`、
  `MenuSection = "advanced"`、`MenuIcon = "video_settings"`。依据是 4.10 的
  `modules/navdrawer/navdrawercontent.js`：它只收 `getConfigurationPages({EnableInMainMenu:true})` 的返回，
  并且 `pluginItem.MenuSection !== "advanced"` 的会被过滤掉（`"advanced"` 必须小写，写 `"Advanced"` 会掉到无分组桶，
  排在「元数据管理器」下面一格）
- **页面控制器单独注册**：HTML 里写的是 `data-controller="__plugin/strmguardpagejs"`，
  这是 `pluginmanager.getConfigurationResourceUrl("strmguardpagejs")` → `web/configurationpage?name=strmguardpagejs`。
  0.1.5 只注册了 HTML 页，`strmguardpagejs` 这个名字根本没登记，前端 `require()` 404，页面只剩一堆点不动的控件。
  现在 `GetPages()` 返回两条：`configurationpage`（`IsMainConfigPage=true`，控制器页必须排在后面，
  否则「插件」列表的 tile 会把 JS 当成配置页链接）+ `strmguardpagejs`
- **控制器不再依赖 `baseView` 模块 id**：`define(['baseView'], …)` 在 4.10 的 dashboard-ui 里并不存在这个模块名
  （真实路径是 `modules/viewmanager/baseview.js`）。现在写成 `define([], function(){ return function(view){ … } })`，
  由 `viewmanager` 的 `addMethodsToPluginControllerFactory()` 自动用 baseview 包一层——它判断的条件正是
  「原型上没有 `onResume`/`onPause`」，所以这样写反而拿到了完整生命周期
- **DOM 查询收敛到当前 view**：原来全部走 `document.getElementById`，退出再进会命中上一个视图的残留节点。
  现在统一走 `$id()/$$()`（内部 `currentView.querySelector`），重复进入不会重复绑定
- **状态库落盘位置修正**：`Plugin.DataFolderPath` 改到 `applicationPaths.DataPath/StrmGuard`。
  部分发行版的 `BasePlugin.DataFolderPath` 为空，插件会退回容器 `/tmp`，重启即丢（`state.xml`、多版本 CSV、体检记录都受影响）
- 实机验证：4.9.0.38 与 4.10.2.0 上 `GET /web/configurationpages?Name=configurationpage` 均返回
  `{"Name":"configurationpage","EnableInMainMenu":true,"MenuSection":"advanced","MenuIcon":"video_settings",…}`；
  `GET /web/configurationpage?name=configurationpage` 首字节已是 `<div`；`name=strmguardpagejs` 返回 `define([], …)`
- 升级提醒：**页面 HTML/JS 会被浏览器强缓存**，换包重启后请 `Ctrl+Shift+R`（手机浏览器清缓存或用隐身窗口）再看，
  否则可能仍然看到旧的报错

### 0.1.5

主题：**真机四版本实测，把"装不上 / 写了没生效 / 入了不显示"这三个坑堵死。**

实机环境：4.9.0.38（xiaoya 版，38 个库）+ 4.10.1.0 + 4.10.2.0 + 4.10.3.0，同机 Docker 部署，逐台装包、建库、跑 REST 验收。

- **新增 `emby490` 包**：插件引用的 Emby 程序集版本必须 **≤ 服务端版本**。NuGet 上没有 4.9.0.38 的 SDK 包，
  因此改用服务端自带的 4 个 dll（`MediaBrowser.Common/Controller/Model` + `Emby.Server.Implementations`，版本 4.9.0.38）编译。
  用 emby49 包装到 4.9.0.38 会直接 `LoaderException: Could not load ... 4.9.1.90`，插件根本不加载
- **安装说明纠正**：插件 dll **必须平铺在 `plugins/` 根目录**。放在 `plugins/StrmGuard/` 里 Emby 完全不加载，
  日志里连一行记录都没有（不是报错，是静默忽略），这是最难自查的一种失败
- **4.9.0.x 的多版本开关反向兼容**：4.9.0.38 的 `LibraryOptions` 里没有 `EnableMultiVersionByMetadata`，
  只有语义相反的 `DisableMultiVersionItems`。现在按"有 Enable 写 Enable，没有就写 `DisableMultiVersionItems=!value`"处理，
  并在返回里注明走了哪条路；实测 4.9.0.38 一键开多版本合并成功
- **"写了没生效"全部改成报错**：批量改库设置里，实时监控 / 本地元数据 / 多版本 / 元数据语言 / 字幕语言 / TMDb 抓取器
  任一项写不进去，都会进 `errors[]` 返回，不再静默跳过
- **库监视去抖纳入体检**：`LibraryMonitorDelaySeconds` 决定"上报文件变更 → Emby 真建条目"的延迟。
  实测 4.10 默认 90 秒、4.9 机上实际是 300 秒；改 30 秒后 strm 入库基本"同步完就能看到"。
  体检里超过 60 秒会给警告，一键应用写 30 秒（设 0 或 3~5 秒反而会让批量同步连触发几十次扫描）
- **SxxExx 命名提醒**：扫到 `SxxExx` 命名的 strm 时日志会提示"确认落在电视节目类型的库里"。
  实测把剧集 strm 放进**电影**库，Emby 会解析成一个叫 `Season 01` 的 Movie 条目，不会变成剧集
- 状态库落盘位置明确为 `plugins/StrmGuard/state.xml`（与装包目录同名，别整目录删）

### 0.1.4

主题：**处理范围可控，库设置可批量改，多版本不再只能靠改名。**

- **媒体库范围**（`LibraryScopeIds` + `GET /StrmGuard/Libraries` + `POST /StrmGuard/Libraries/Scope`）：
  列出本机所有媒体库，可多选、全选、清空，勾选后入库/探测/旁车/刮削/补图/字幕/多版本只处理这些库；留空 = 全部库
- **批量改媒体库设置**（`POST /StrmGuard/Libraries/Apply`）：多选库后一键开实时监控、一键开/移除 TMDb 抓取、
  一键开「按元数据合并多版本」、一键设字幕下载语言与元数据语言。写回走 Emby 自己的 `CollectionFolder.UpdateLibraryOptions`
- **多版本三模式**：`report`（默认，只出 CSV）/ `metadata`（用 Emby 原生 `EnableMultiVersionByMetadata` 按 tmdbid 归并，**不动文件名**）/
  `rename`（真改名，只建议用在手动整理过的静态库）
- **老版本兼容**：库相关的新 API 全部改反射调用，4.9.0.x 缺 `ItemId`、缺 `UpdateLibraryOptions` 时降级而不是整页报错
- REST 从 9 条增至 12 条；配置新增 `LibraryScopeIds` / `MultiVersionMode`，`ConfigVersion=3`

> 为什么加 `metadata` 模式：小雅全家桶、OneStrm、CD2+Symedia 这类工具是按**路径 + 大小/哈希**判断同步状态的。
> 改名会被它当成"删了一个、多了一个"，直接从云端重拉一遍——库里出现重复条目、网盘多一次流量。
> 详见 `docs/v0.1.4-媒体库范围与批量设置.md`。

### 0.1.3

主题：**把 4.10 接上，把"局域网代理"和"多源刮削"补齐。**

- **4.10 双包编译**：4.10 唯一的破坏性 API 变更是 `OpenMediaSource` 多了一个 `consumerId` 参数
  （4.9 是 3 参、4.10 是 4 参），用条件编译 `EMBY410` 出两个包，一份源码两边都编得过
- **配置项改名兼容**：4.10 把 `MaxLibraryDbConnections` 改名 `MaxLibraryDatabaseConnections`，
  用反射兼容，4.8/4.9/4.10 同一份体检代码都能跑
- **局域网代理**（`Proxy/ProxyLink.cs`）：给播放器发带 HMAC 签名的内网地址，插件现场读 strm 拿最新直链再 302，
  直链过期不用重扫库；签名绑定"路径 + 过期时间 + 密钥"，只能代理库里真实存在的 strm
- **多源刮削**（`Scrape/`）：TMDB 打底 + 豆瓣补中文评分/简介 + OMDb 补 IMDb 评分/分级 + Fanart.tv 补 clearlogo/高清背景，
  统一由 `MetadataAggregator` 按字段优先级合并，每个源独立限速
- NFO 写入修 bug：`utf-16` 声明 vs utf-8 内容不一致，改用 `Utf8StringWriter` 统一
- 定时任务 8 个不变，REST 从 7 条增至 9 条

> **注意**：NuGet 上 4.10 只发布到 `4.10.0.24-beta2`，没有 4.10.1/2/3 的 SDK 包，
> 所以 `emby410` 包是按 `4.10.0.24-beta2` 编译的（详见 `docs/v0.1.4-局域网代理与多源刮削.md`）。

### 0.1.2

主题：**能落盘的全部落盘，服务端本身也纳入治理。**

- 媒体信息旁车（对标 MediaInfoKeeper）：`<名>-mediainfo.json` 导出/恢复，恢复阶段零网络请求
- 多版本合并：只认同目录 + `<文件夹名> - <版本描述>.strm`，默认 dry-run 只出 CSV；带 `[tmdbid=]` 的目录不动
- 缺失海报补齐：只给没封面的电影补图，不覆盖已有
- 服务端体检：连接数 / DB 缓存 / 统计上限 / 关机优化 / 扫描去抖逐项对比，安全项一键写入（走 `SaveConfiguration`，不直改 system.xml）
- 播放感知：有人在看片时后台任务让路
- 定时任务 4 → 8 个，REST 4 → 7 条

### 0.1.1

首个版本：增量入库、失效检测、一次性探测、网盘闸门（限速/并发 1/熔断/静默时段）、TMDB 刮削、字幕落地、播放源接管（beta，默认关）。

---

## 1. 它解决什么问题

先分清一件事：**Emby 原生不会对 `.strm` 里的地址发探测请求**（这是 StrmExtract 等插件的公开结论）。所以"一扫描就触发网盘风控"通常不是 Emby 默认行为导致的。

真实的请求风暴来自这四类动作，它们全都在本插件的管辖范围内：

| 请求来源 | 典型行为 | 本插件的处理 |
|---|---|---|
| 入库扫描 | 全库 `Library Scan`，反复读目录、读文件头 | 改为**增量上报**，只上报变化的文件 |
| 媒体信息探测 | Emby 对 strm 目标做 probe，一集一次 | **一次性探测 + 结果落盘**，探过就不再探 |
| 刮削 | 每个条目打一次 TMDB，图片再打几次 | 独立限速通道 + 结果落盘，失败不重试风暴 |
| 字幕 | 外挂字幕站搜索、下载 | 独立限速通道 + 只在缺字幕时请求 |

插件的核心定位就是一句话：**做网盘前面的那道闸门，把所有外发请求收进一个可按域名限速、可熔断、可静默的通道里。**

---

## 2. 功能矩阵

| 模块 | 开关字段 | 默认 | 作用 | 产出 |
|---|---|---|---|---|
| 增量入库 | `EnableInventory` | 开 | 扫 strm 目录，比对 mtime/size，只把变化的文件上报给 Emby | 新条目自动入库，不触发全库扫描 |
| 失效检测 | `ValidateStrmTargets` | 关 | 对 strm 目标发一个 `Range: bytes=0-1` 探活 | 状态记为 `ok` / `dead` |
| 媒体信息探测 | `EnableProbe` | 开 | 对缺码流的条目做**一次** probe（时长/编码/分辨率） | 写回码流信息，记 `LastProbe`，永不再探 |
| **媒体信息旁车** | `EnableMediaInfoCache` | 开 | 把码流写成 `同名-mediainfo.xml`，重建库时直接回填（**零网络请求**） | 旁车 xml，解决 strm 起播 10~30 秒、无播放记录 |
| TMDB 刮削 | `EnableScrape` | 关 | 文件名解析 → TMDB（中文优先）→ 写 NFO + 海报/背景 | `<名>.nfo`、`poster.jpg`、`fanart.jpg` |
| **缺失海报补充** | `EnablePosterFill` | 关 | 只给没封面的电影补 poster/fanart，写入 Emby 图像表 | `poster.jpg`、`fanart.jpg` |
| **多版本合并** | `EnableMultiVersion` + `MultiVersionMode` | 关 / `report` | 三种模式：只出报告、按元数据合并（不动文件名）、按硬规则改名 | CSV 报告 / 客户端多版本切换 |
| 字幕落地 | `EnableSubtitle` | 关 | OpenSubtitles 搜索下载，GBK→UTF-8 | `<名>.zh-cn.srt` 等外挂字幕 |
| 播放源接管 | `EnableSourceOverride` | 关（beta） | 把 strm 目标直接当 HTTP 媒体源交给播放器 | 见 §9 风险说明 |
| **服务端体检** | `EnableMaintenance` | 开 | 检查连接数/DB 缓存/内存，一键应用安全值，可强回收内存 | 体检报告 + Emby 配置调优 |
| **多源刮削聚合** | `EnableDouban` / `EnableOmdb` / `EnableFanart` | 关 | TMDB 打底，豆瓣补中文评分与简介，OMDb 补 IMDb 评分与分级，Fanart.tv 补 clearlogo | NFO 里多源 `<ratings>` + `clearlogo.png` |
| **局域网代理** | `EnableLanProxy` | 关 | 播放路径换成插件的签名地址，播放瞬间重读 strm 再 302 | 直链过期不用重扫库 |
| 网盘闸门 | 恒开 | 开 | 所有外发请求统一走限速 + 并发 + 熔断 | `/StrmGuard/Status` 可查 |
| **媒体库范围** | `LibraryScopeIds` | 空（= 全部库） | 勾选库范围，所有任务只处理范围内的文件 | 配置页可多选/全选/清空并应用 |
| **批量改库设置** | 走接口，不占开关 | — | 多选库后一键开实时监控 / TMDb / 原生多版本合并 / 字幕语言 | 写回 `LibraryOptions` |

八个定时任务的 Key 与周期（Emby 后台任务里能看到，分类名 `STRM Guard`）：

| 任务 | Key | 默认间隔 |
|---|---|---|
| 增量入库 | `StrmGuardInventory` | 30 分钟 |
| 媒体信息探测 | `StrmGuardProbe` | 2 小时 |
| **媒体信息旁车导出/回填** | `StrmGuardMediaInfo` | 6 小时 |
| TMDB 刮削 | `StrmGuardScrape` | 1 小时 |
| **缺失海报补充** | `StrmGuardPoster` | 3 小时 |
| 字幕落地 | `StrmGuardSubtitle` | 2 小时 |
| **多版本合并** | `StrmGuardMultiVersion` | 12 小时 |
| **每日维护（体检 + 内存回收）** | `StrmGuardMaintenance` | 每天 04:00 |

---

## 3. 安装

产物只有两个 dll + 一个版本指纹文件，**必须平铺在 `plugins/` 根目录，不要建子目录**（配置页是内嵌资源）：

```
plugins/StrmGuard.dll                  ← 直接放这里
plugins/System.Text.Encoding.CodePages.dll   ← GBK/GB18030 字幕转码用，缺了中文老字幕会乱码
plugins/build-info.txt                 ← 记录自己是 emby49 / emby490 / emby410、用的哪个 SDK、编译时间
```

> **实测**：放到 `plugins/StrmGuard/StrmGuard.dll` 时 Emby 完全不会加载，日志里没有报错也没有加载记录，
> 插件列表里什么都不显示。这属于"静默忽略"，排查时第一步就查这个。

**先确定装哪个包**：

| Emby 版本 | 包名 |
|---|---|
| 4.10.1.0 / 4.10.2.0 / 4.10.3.0 | `StrmGuard-0.1.5-emby410` |
| 4.9.1.x | `StrmGuard-0.1.5-emby49` |
| **4.9.0.x（4.9.0.38、xiaoya 改版等）** | **`StrmGuard-0.1.5-emby490`** |
| 4.8.x | `StrmGuard-0.1.5-emby49` |

判断方法：后台 → 右上角齿轮 → 关于，或直接看 `GET /System/Info` 的 `Version`。

### 3.0 插件的数据落在哪

| 内容 | 位置 | 说明 |
|---|---|---|
| 配置 | `plugins/configurations/<长串 id>` | Emby 自己管理的 XML，不要手改 |
| strm 状态库 | `plugins/StrmGuard/state.xml` | 入库比对用的 mtime/size/target 缓存，删了只会导致下一次全量重扫 |
| 旁车 mediainfo | 与 strm 同目录的 `<名>-mediainfo.xml` | 可选，关掉就不生成 |

`plugins/StrmGuard/` 只是**数据目录**，和"插件 dll 不能放子目录"不冲突——dll 在根，数据在同名子目录，这是 Emby 的约定。

### 3.1 Windows（Emby Server 官方安装版）

```powershell
# 1) 停服务
Stop-Service -Name EmbyServer -ErrorAction SilentlyContinue

# 2) 复制 dll 到插件目录（按自己的 Emby 版本选目录）
$dst  = Join-Path $env:APPDATA 'Emby-Server\programdata\plugins'
$pkg  = '.\dist\StrmGuard-0.1.5-emby410'    # 4.9.0.x 改 -emby490，4.9.1/4.8 改 -emby49
Copy-Item "$pkg\*.dll" $dst -Force

# 3) 起服务
Start-Service -Name EmbyServer
Get-ChildItem $dst -Filter 'StrmGuard*'    # 确认直接在 plugins 根，不在子目录里
```

### 3.2 Docker（linuxserver/emby 或官方镜像）

```bash
pkg=dist/StrmGuard-0.1.5-emby410          # 4.9.0.x 改 emby490，4.9.1/4.8 改 emby49
docker cp $pkg/StrmGuard.dll emby:/config/plugins/
docker cp $pkg/System.Text.Encoding.CodePages.dll emby:/config/plugins/
docker restart emby
docker logs --tail 80 emby | grep -i strmguard    # 应看到 Loading StrmGuard, Version=0.1.5.0
```

> 用 `docker compose` 的，等价做法是把两个 dll 放进宿主机映射到 `/config/plugins` 的目录，然后 `docker compose restart emby`。
>
> **`docker cp` 可能失效**：部分改版镜像（如 xiaoya 4.9）的 `programdata` 指向 `/volume_cfg/config` 这类非标准路径，
> `docker cp` 会报 `Could not find the file .../StrmGuard`。改用标准输入灌进去：
>
> ```bash
> docker exec -i emby sh -c 'cat > /volume_cfg/config/plugins/StrmGuard.dll' < dist/StrmGuard-0.1.5-emby490/StrmGuard.dll
> docker exec -i emby sh -c 'cat > /volume_cfg/config/plugins/System.Text.Encoding.CodePages.dll' < dist/StrmGuard-0.1.5-emby490/System.Text.Encoding.CodePages.dll
> ```
>
> 路径不确定时先 `docker inspect emby --format '{{range .Mounts}}{{.Source}} -> {{.Destination}}{{"\n"}}{{end}}'`，
> 再看 `docker exec emby sh -c 'ls /config /volume_cfg/config 2>/dev/null'` 哪个里面有 `plugins` 和 `library.db`。

### 3.3 群晖 / 威联通（套件版）

插件目录通常是 `/var/packages/EmbyServer/target/var/plugins`（群晖）或 `/share/CACHEDEV1_DATA/.qpkg/EmbyServer/var/plugins`（威联通）。把两个 dll 丢进去，套件中心重启 Emby。

### 3.4 验证安装成功

1. 打开 Emby 后台 → **插件 → 我的插件**，出现 **STRM Guard**（描述为中文）。
2. **计划任务** 里出现 `STRM Guard` 分类下的 8 个任务，状态为"空闲"。
3. 打开插件设置页，能加载出分组表单（总开关 / 库路径 / 风控 / 探测 / 刮削 / 多源刮削 / 局域网代理 / 字幕 / 旁车 / 多版本 / 补图 / 维护 / 体检 / 运行状态）。

三条都满足才算装好；任意一条不满足，先看 §11 故障排查。

---

## 4. 第一次配置（5 分钟）

按顺序做，别一次全开。

**第 1 步：只开入库**

- `STRM 根目录`：填 strm 文件的实际落盘路径，**填容器内/服务端能看到的路径**。多个用英文分号分隔。
  例：`/mnt/cloud/strm;/mnt/cloud/strm2`（Docker）或 `D:\strm`（Windows）
- 其他开关先保持默认（探测开、刮削关、字幕关）。
- 点保存 → 到计划任务里手动跑一次 `StrmGuardInventory`。

日志里应看到 `扫描到 N 个 strm，新增/变更 M 个`，Emby 媒体库随之出现条目，**且不触发全库扫描**。

**第 2 步：开探测**

保持 `ProbePerMinute = 6`（即每 10 秒一个），跑一次 `StrmGuardProbe`。观察 `/StrmGuard/Status` 里 `hosts` 表的请求数增长是否平缓。如果网盘开始返回 403/429，把 `ProbePerMinute` 降到 2~3。

**第 3 步：开刮削（要先有 TMDB Key）**

申请地址：<https://www.themoviedb.org/settings/api>（免费，选 Developer，拿 **API Key (v3 auth)**）。填进 `TMDB API Key`，`TMDB 语言` 保持 `zh-CN`，保存后再跑 `StrmGuardScrape`。

**第 4 步：开字幕（可选）**

OpenSubtitles 需要账号（`用户名` + `密码`）+ API Key。填完跑 `StrmGuardSubtitle`。注意字幕任务**依赖刮削结果**（需要 `TmdbId`），没刮到的不处理。

---

## 5. 配置项逐条说明

配置落盘位置：`<programdata>/plugins/configurations/StrmGuard.xml`（Docker 下即 `/config/plugins/configurations/StrmGuard.xml`）。

### 5.1 总开关

| 字段 | 默认 | 说明 |
|---|---|---|
| `EnableInventory` | 开 | 增量入库 + 失效检测 |
| `EnableProbe` | 开 | 媒体信息探测 |
| `EnableScrape` | 关 | TMDB 刮削（要 Key） |
| `EnableSubtitle` | 关 | 字幕下载（要账号） |
| `EnableSourceOverride` | 关 | 播放源接管，beta，见 §9 |

### 5.2 库路径

| 字段 | 默认 | 说明 |
|---|---|---|
| `StrmRoots` | 空 | strm 根目录，`;` 分隔；留空则只处理 Emby 库里已存在的 strm 条目 |
| `ExcludeFolders` | `@eaDir,#recycle,...` | 扫描跳过的末级目录名，逗号分隔 |

### 5.3 入库行为

| 字段 | 默认 | 说明 |
|---|---|---|
| `InventoryBatchSize` | 200 | 每批上报多少个变更 |
| `InventoryBatchDelayMs` | 800 | 批间隔（毫秒），给 Emby 的库监视器留缓冲；机械盘/网盘挂载建议 1500 |
| `ReportFileSystemChanged` | 开 | 用精准上报代替全库扫描（**核心**） |
| `QueueFullLibraryScan` | 关 | 上报后额外排一次全库扫描，兜底但违背初衷，一般别开 |
| `DeleteMissingItems` | 关 | strm 文件消失时从库中删除条目（只删库记录，不删文件） |
| `ValidateStrmTargets` | 关 | 对目标地址探活；开了会额外产生请求，建议低峰期手动跑 |

**入库"多久能看到"由 Emby 自己的 `LibraryMonitorDelaySeconds` 决定**，不是插件的字段：

| 你的值 | 实际观感 | 说明 |
|---|---|---|
| 300 秒（4.9 常见，xiaoya 版实测如此） | 同步完 5 分钟才出现在库 | 太慢，一条一条补剧会以为插件没干活 |
| 90 秒（4.10 默认） | 一分半 | 能忍，但批量同步后仍要等 |
| **30 秒（推荐）** | 基本同步完就能看到 | 体检里的"库监视去抖"项，一键应用即可 |
| 0 / 3~5 秒 | 反而更慢 | 批量同步时每秒触发扫描，库 DB 被锁，扫描互相排队 |

改法：`POST /StrmGuard/Server/Apply`（只改安全项，含这一项），或后台插件页 → 服务端体检 → 一键应用。

### 5.4 网盘风控（重点，见 §6）

| 字段 | 默认 | 说明 |
|---|---|---|
| `PerHostRequestsPerMinute` | 60 | 单域名每分钟请求上限 |
| `StrictHosts` | `115.com,115cdn.com,aliyundrive.com,alipan.com,quark.cn,uc.cn,baidu.com` | 风控重点域名，逗号分隔 |
| `StrictHostRequestsPerMinute` | 12 | 命中重点域名时改用此限额 |
| `PerHostConcurrency` | 1 | 单域名并发上限，**别调高** |
| `RequestTimeoutMs` | 15000 | 单请求超时 |
| `BreakerFailureThreshold` | 3 | 连续失败几次触发熔断 |
| `BreakerCooldownSeconds` | 300 | 熔断冷静期 |
| `QuietHoursEnabled` | 开 | 静默时段开关 |
| `QuietHoursStartHour` / `EndHour` | 2 / 6 | 静默时段（支持跨零点，如 23 → 7） |

### 5.5 探测

| 字段 | 默认 | 说明 |
|---|---|---|
| `ProbePerMinute` | 6 | 探测节奏，越小越安全 |
| `ProbeOnlyMissingStreams` | 开 | 只探缺码流的条目 |
| `ProbeMaxPerRun` | 200 | 单次任务上限，避免一次跑穿 |

### 5.6 刮削

| 字段 | 默认 | 说明 |
|---|---|---|
| `TmdbApiKey` | 空 | TMDB v3 API Key |
| `TmdbLanguage` | `zh-CN` | 主语言 |
| `TmdbFallbackLanguage` | `en-US` | 主语言无结果时的回退（当前实现用于二次搜索） |
| `PosterSize` / `BackdropSize` | `w500` / `w1280` | 图片尺寸，4K 库可改 `w780` / `w1920` |
| `WriteNfo` | 开 | 写 NFO 元数据 |
| `DownloadImages` | 开 | 下载海报/背景 |
| `OverwriteExistingNfo` | 关 | 覆盖已有 NFO |
| `OverwriteExistingPoster` | 关 | 覆盖已有海报 |
| `ScrapePerMinute` | 20 | 刮削节奏 |

### 5.7 字幕

| 字段 | 默认 | 说明 |
|---|---|---|
| `OpenSubtitlesApiKey` | 空 | OpenSubtitles API Key |
| `OpenSubtitlesUsername` / `Password` | 空 | 账号（下载配额用） |
| `SubtitleLanguages` | `zh-cn,zh-tw,en` | 按顺序尝试 |
| `SubtitleSkipIfExists` | 开 | 已有外挂字幕就跳过 |
| `SubtitlePerMinute` | 10 | 字幕请求节奏 |
| `SubtitleConvertToUtf8` | 开 | GBK/GB18030 → UTF-8（老中字必备） |

### 5.8 媒体信息旁车（0.1.2）

| 字段 | 默认 | 说明 |
|---|---|---|
| `EnableMediaInfoCache` | 开 | 把已探测的码流写成 `同名-mediainfo.xml`；有码流无旁车时导出，有旁车无码流时回填 |
| `MediaInfoRestoreBeforeProbe` | 开 | **回填优先于探测**：先读旁车写回 Emby（0 请求），读不到才去远端 probe |
| `MediaInfoCachePerRun` | 300 | 单次任务处理上限 |

旁车内容：`Target` / `Container` / `Size` / `RunTimeTicks` / `Summary` + 每条码流的类型、编码、分辨率、位深、声道、码率、语言、是否外挂等约 30 个字段。

### 5.9 多版本合并（0.1.2）

| 字段 | 默认 | 说明 |
|---|---|---|
| `EnableMultiVersion` | 关 | 同目录同片 ≥2 个 strm 时按 Emby 硬规则重命名 |
| `MultiVersionDryRun` | **开** | 只写 `multiversion-yyyyMMdd-HHmmss.csv` 不改名，**先演练再关** |
| `MultiVersionRenameCompanions` | 开 | 同步改名 `.nfo` / `.srt` / `.jpg` / `-mediainfo.xml` |

命名规则（不满足就不合并，这是 Emby 的硬性要求）：

```
<文件夹名> - <版本标签>.strm        例：流浪地球2 - 2160p REMUX.strm
```

版本标签自动从文件名抽：分辨率（2160p/1080p/720p，`4k/uhd` 归一为 2160p）→ 片源（REMUX/BluRay/WEB-DL/HDTV…）→ 剪辑版（导演剪辑/加长/未删减/IMAX/extended…）；抽不到就按体积排序给 `版本1/版本2`。三种情况会跳过或告警：文件夹名带 `[tmdbid=xxx]`（Emby 已知不合并）、版本数 >8（Emby 上限）、目标文件名已存在。

### 5.10 缺失海报补充（0.1.2）

| 字段 | 默认 | 说明 |
|---|---|---|
| `EnablePosterFill` | 关 | 只处理**没有 Primary 图**的非剧集条目，不覆盖已有图 |
| `PosterFillPerRun` | 100 | 单次任务上限 |

图片落到媒体目录（`poster.jpg` + `<名>-poster.jpg`、`fanart.jpg` + `<名>-fanart.jpg`），并通过 `IItemRepository.SaveImages` 写入 Emby 图像表，**不用重启、不用重扫**。

### 5.11 播放感知与每日维护（0.1.2）

| 字段 | 默认 | 说明 |
|---|---|---|
| `PauseOnPlayback` | 开 | 任意会话 `NowPlayingItem != null` 时，所有 strm 任务自动让路 |
| `EnableMaintenance` | 开 | 每天 04:00 出体检报告（`server-health-yyyyMMdd.txt`）并做一次完整 GC |

### 5.12 多源刮削（0.1.4）

| 字段 | 默认 | 说明 |
|---|---|---|
| `EnableDouban` | 关 | 调 `movie.douban.com/j/subject_suggest` 搜条目，可选抓详情页取评分/简介；评分写进 NFO，中文简介兜底 |
| `DoubanFetchDetail` | 开 | 关掉只用搜索接口（省一半请求，但没有评分和简介） |
| `DoubanPerMinute` | 6 | 豆瓣比 TMDB 敏感得多，命中后强制间隔 `60000/n` 毫秒；撞 403 会走熔断，不会继续硬打 |
| `EnableOmdb` | 关 | 补 IMDb 评分、票数、分级（`mpaa`）、上映日 |
| `OmdbApiKey` | 空 | 免费 key 每天 1000 次，一个电影条目只消耗 1 次 |
| `EnableFanart` | 关 | 补 `clearlogo`（透明片名 logo）与高清背景图 |
| `FanartApiKey` | 空 | 在 fanart.tv 个人页申请 |
| `PreferFanartBackdrop` | 关 | 勾上则背景优先取 Fanart（一般分辨率更高），否则 TMDB 优先 |
| `WriteClearlogo` | 开 | 落 `clearlogo.png` + `<名>-clearlogo.png` |

聚合规则是**「TMDB 骨架 + 其它源只补不改」**，字段优先级写死在 `MetadataAggregator`：标题/简介/演职员/时长取 TMDB，`mpaa` 与 IMDb 评分取 OMDb，中文评分与中文简介兜底取豆瓣，logo 只有 Fanart.tv 有。主评分顺序 **豆瓣 > IMDb > TMDB**，其余来源一起写进 NFO 的 `<ratings>` 块（Emby/Kodi 都认）。

### 5.13 局域网代理 → 已改为「启用代理服务器」（0.1.4 起为播放代理，0.1.17 起只做**出站**代理）

| 字段 | 默认 | 说明 |
|---|---|---|
| `OutboundProxyEnabled` | 关 | 「启用代理服务器」总开关，只作用于插件自己访问 TMDB / OpenSubtitles / OMDb / Fanart / 豆瓣 / GitHub |
| `OutboundProxyUrl` | 空 | 例如 `http://192.168.0.111:20171`；**测试按钮用输入框里的值，不保存也能先测** |
| `OutboundProxyMode` | `whitelist` | `whitelist` 只代理 `OutboundProxyHosts` 里的域名；`all` 除内网外全走代理 |
| `OutboundProxyHosts` | 见默认 | 逗号分隔、按后缀匹配（`douban.com` 覆盖 `movie.douban.com`） |

内网地址（`192.168.` / `10.` / `172.16-31` / `127.` / `localhost`）**永远直连**。
`GET /StrmGuard/Proxy` 已停用（401 或空响应），**播放链路完全不经过插件** —— 播放地址永远是 strm 里的原始直链。

> 0.1.4–0.1.16 的「播放代理 / 302 重签」链路（`EnableLanProxy`、`ProxyBaseUrl`、`ProxySecret`、`ProxyLinkTtlMinutes`、`ProxyUseRedirect`）已移除：
> 它会让播放流量绕一道插件、和「只给刮削走代理」的诉求相反。

---

### 5.14 媒体库范围（0.1.4）

配置页「媒体库范围」会把本机所有库列出来（库名 / 类型 / 路径 / 当前实时监控 / TMDb / 原生多版本）。
勾选的库 ID 存进 `LibraryScopeIds`（分号分隔），**留空 = 全部库**。

- 生效范围：入库、探测、旁车、刮削、补图、字幕、多版本
- 全选 + 保存 = 清空范围（等价「全部库」，以后新建的库也自动纳入）
- 改完不用重启，点「应用范围」立刻生效；建议随后跑一次「立即增量入库」

接口：`GET /StrmGuard/Libraries`、`POST /StrmGuard/Libraries/Scope`。

> 范围过滤是**路径前缀匹配**。如果两个库互相嵌套（`/media` 和 `/media/movie`），勾子库也会带动父库下的文件。

### 5.15 批量改媒体库设置（0.1.4）

勾选库之后，用三态下拉（不改 / 开 / 关）决定要动哪几项，点「一键应用」：

| 项 | 写入字段 | 建议 |
|---|---|---|
| 实时监控 | `EnableRealtimeMonitor` | strm 由小雅/CD2 实时生成 → 开；生成频率极高 → 关，只靠增量入库 |
| TMDb 元数据/图片 | `TypeOptions[Movie/Series]` 的 `MetadataFetchers` / `ImageFetchers` | 用插件刮削 → 选「移除」；交给 Emby → 「抓（放首位）」 |
| 原生按元数据合并多版本 | `EnableMultiVersionByMetadata` | **同步型库必开**：同 tmdbid 合成一个条目，文件名不动 |
| 保存本地元数据 | `SaveLocalMetadata` | 目录只读或插件已写 NFO → 关 |
| 字幕下载语言 | `SubtitleDownloadLanguages` | `chi,eng`（`zh-cn` 会自动归一成 `chi`） |
| 元数据语言 | `PreferredMetadataLanguage` | `zh-CN` |

写回走 `CollectionFolder.UpdateLibraryOptions(LibraryOptions)`，不直接改 `options.xml`；
改了实时监控会顺手排一次增量入库。接口：`POST /StrmGuard/Libraries/Apply`。
## 6. 网盘闸门怎么工作

所有外发请求（探活、探测、刮削、字幕）都必须经过 `CloudDriveGovernor`，它有三道保险 + 一个熔断器：

1. **单域名最小间隔**：`60000 / 该域名每分钟限额` 毫秒。排在队列里的请求按这个节奏放行。
2. **单域名并发上限**：默认 1，从根上杜绝"并发 8 个请求打同一个盘"。
3. **熔断器**：收到 `403 / 429 / 503` 或任意 5xx 记一次失败；连续 `BreakerFailureThreshold` 次失败 → 该域名进入冷静期 `BreakerCooldownSeconds`，冷静期内所有发往该域名的请求直接抛 `RiskControlException`，**不发出去**。
4. **静默时段**：命中时段的定时任务直接跳过本轮（日志记 `静默时段，跳过`），配合网盘夜间风控扫描错峰。

各网盘的保守建议值（`docs/运维与调参.md` 有完整推导）：

| 网盘 | `StrictHostRequestsPerMinute` | `PerHostConcurrency` | 备注 |
|---|---|---|---|
| 115 | 8~12 | 1 | 校验最严，别贪 |
| 夸克 / UC | 12 | 1 | 短时突发容易被限 |
| 阿里云盘 | 20 | 1 | 直链有效期短，探活频率别高 |
| 百度 | 6 | 1 | 限速 + 风控双严 |

---

## 7. HTTP 接口（便于脚本化/自检）

都需要 Emby 的 `X-Emby-Token`（或 `?api_key=`）。

```bash
TOKEN=你的api_key
BASE=http://192.168.1.10:8096

# 总览：开关、静默状态、计数、各域名闸门快照、任务进度
curl -s "$BASE/StrmGuard/Status?api_key=$TOKEN" | jq .

# 条目列表（Status 可选 ok|dead|unknown，Limit 默认 100）
curl -s "$BASE/StrmGuard/Items?Status=dead&Limit=20&api_key=$TOKEN" | jq .

# 立即执行某个任务
curl -s -X POST "$BASE/StrmGuard/Run?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Task":"inventory"}'

# 重置：breakers | scrape | probe | subtitle | all
curl -s -X POST "$BASE/StrmGuard/Reset?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"What":"breakers"}'

# 0.1.2 服务端体检：连接数 / DB 缓存 / 内存 / 建议值
curl -s "$BASE/StrmGuard/Server?api_key=$TOKEN" | jq .

# 应用「安全项」建议值（不改会中断播放的参数）；Vacuum=true 顺带安排下次启动整理数据库
curl -s -X POST "$BASE/StrmGuard/Server/Apply?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Vacuum":false}'

# 立即回收一次内存（返回 before/after/freed MB）
curl -s -X POST "$BASE/StrmGuard/Maintenance?api_key=$TOKEN"

# 0.1.4 列出所有媒体库 + 当前关键设置
curl -s "$BASE/StrmGuard/Libraries?api_key=$TOKEN" | jq '.libraries[] | {name,realtime,tmdb,multiVersionByMetadata}'

# 0.1.4 保存媒体库范围（传空字符串 = 全部库）
curl -s -X POST "$BASE/StrmGuard/Libraries/Scope?api_key=$TOKEN" \
     -H 'Content-Type: application/json' -d '{"Ids":"12;13"}'

# 0.1.4 批量改库设置（只改传了的项；没传的保持原样）
curl -s -X POST "$BASE/StrmGuard/Libraries/Apply?api_key=$TOKEN" \
     -H 'Content-Type: application/json' \
     -d '{"Ids":"12;13","RealtimeMonitor":true,"MultiVersionByMetadata":true,"SubtitleLanguages":"chi,eng"}'

# 0.1.4 为某个 strm 生成局域网代理地址（有效期 ProxyLinkTtlMinutes）
curl -s -X POST "$BASE/StrmGuard/Proxy/Link?api_key=$TOKEN" \
     -H 'Content-Type: application/json' \
     -d '{"Path":"D:\\strm\\电影\\2012 (2009)\\2012 (2009).strm"}' | jq -r .url
```

**代理入口已停用（0.1.17 起）**：`/StrmGuard/Proxy` 只回 401 / 空响应，播放链路完全不经过插件。
播放代理的年代留下的 `p/e/k` 签名参数仍会被忽略，请直接从库里删掉相关播放源。

`/StrmGuard/Run` 的 `Task` 取值（0.1.4 全量）：
`inventory` / `probe` / `mediainfo` / `scrape` / `poster` / `subtitle` / `multiversion` / `maintenance`。

### 7.1 0.1.18 新增的三个接口

```bash
# 读某一类型（Movie / Series，也吃 movies / tvshows）的抓取器顺序；样本库取治理范围内第一个配了抓取器的库
curl -s -H "X-Emby-Token: $TOKEN" "$BASE/StrmGuard/Fetchers?Type=Movie"
# → {"ok":true,"type":"Movie","sampleLibrary":"STRM测试","fetchers":["TheMovieDb",...],"order":[..]}

# 写回顺序（分号或逗号分隔）；同时改 MetadataFetchers 与 MetadataFetcherOrder，只作用于范围内同类库
curl -s -X POST -H "X-Emby-Token: $TOKEN" -H "Content-Type: application/json" \
  -d '{"Type":"Movie","Order":"TheMovieDb;NfoMetadata;Omdb"}' "$BASE/StrmGuard/Fetchers/Order"

# 电影 / 电视剧 分开开关「同库内按元数据合并多版本」；null（不传）= 不改
curl -s -X POST -H "X-Emby-Token: $TOKEN" -H "Content-Type: application/json" \
  -d '{"Movies":true,"Tv":false}' "$BASE/StrmGuard/Libraries/MultiVersion"
# → {"ok":true,"changed":["STRM测试：按元数据合并多版本=开"],"targets":["STRM测试"],"message":"已写入 1 处"}
```

如果这组路由在你的 Emby 版本上没注册（少见，见 §9），用 Emby 原生接口触发同一个任务：

```bash
# 1) 拿到任务 Id（按 Key 过滤）
curl -s "$BASE/ScheduledTasks?api_key=$TOKEN" | jq -r '.[] | select(.Key|test("StrmGuard")) | "\(.Key)\t\(.Id)"'
# 2) 触发
curl -s -X POST "$BASE/ScheduledTasks/Running/<Id>?api_key=$TOKEN"
```

---

## 8. 文件落地规则

刮削/字幕都不动原 strm，只在**同目录**新增文件：

| 产出 | 命名 | 说明 |
|---|---|---|
| 元数据 | `<片名>.nfo` | 电影写 `movie` 根，剧集写 `episodedetails` |
| 兼容 NFO | `movie.nfo` | 目录式资料库的兜底命名 |
| 海报 | `poster.jpg`、`<片名>-poster.jpg` | `OverwriteExistingPoster` 控制是否覆盖 |
| 背景 | `fanart.jpg`、`<片名>-fanart.jpg` | 同上 |
| 字幕 | `<片名>.zh-cn.srt` + `<片名>.srt` | 按 `SubtitleLanguages` 顺序取第一个命中的语言 |
| 媒体信息旁车 | `<片名>-mediainfo.xml` | 0.1.2：码流持久化，重建库时零请求回填 |
| 多版本改名 | `<目录名> - <标签>.strm` | 0.1.2：只改名不移动，旁车随之改名 |
| 演练报告 | `multiversion-yyyyMMdd-HHmmss.csv` | 写在插件数据目录，UTF-8 BOM，可直接 Excel 打开 |
| 体检报告 | `server-health-yyyyMMdd.txt` | 写在插件数据目录 |

状态库写在插件数据目录，文件名 `state.xml`（记录每个 strm 的 mtime、目标、探活结果、已探测/已刮削/已下字幕时间戳、TMDB Id、最后错误）。**它是幂等的基础**：删掉它等于让所有条目重新过一遍，别随手删。

---

## 9. 已知限制与风险（务必读）

这一版**没有在真实 Emby 上跑过端到端验证**（本机未安装 Emby Server，也没有 Docker/WSL）。已经做的是：两套 SDK 各编译一遍零错误零警告 → 用 MetadataLoadContext 核对程序集引用版本与 `OpenMediaSource` 签名 → 纯逻辑冒烟测试 120 项全绿（文件名解析、字幕编码、strm 解析、静默时段、代理签名、多源聚合、NFO 结构）。真机自测清单见 `docs/运维与调参.md`。

具体风险点，逐条列清：

1. **代理网关（302）这一版做了，但没有真机验证过请求上下文注入**。实现路径是「请求 DTO 实现 `IRequiresRequest` 拿到 `IRequest` → 写 `IResponse.Redirect`」，`IReturnVoid` / `IResponse.StatusCode` / `IResponse.Redirect` 都已在 4.10 SDK 的程序集里核对存在，但 Emby 服务框架是否一定注入 `IRequest` 只能在真机看。**验证办法**：打开 `ProxyUseRedirect` 即可先用 `curl -s` 看返回是不是直链文本，能返回就说明链路通了。
2. **播放源接管仍是 beta，默认关**。开启后插件返回一个 `MediaSourceInfo`（`SupportsProbing = false`），`Id` 用的是条目 Id，**可能与 Emby 内置源重复**，表现为播放器里出现两个源。建议先在单个库试。
3. **服务注入未真机验证**。任务与服务走构造函数注入（`ILibraryManager` / `ILibraryMonitor` / `IProviderManager` / `ITaskManager` 等），与开源插件 StrmExtract 的形态一致，但你那个 Emby 版本若解析失败，日志里会是 `Unable to load ...` 之类，此时按 §7 的备用触发方式排查。
4. **限速是进程内限速**。多个 Emby 实例指向同一个网盘，闸门不会互相协调。
5. **TMDB / 豆瓣 / OMDb / Fanart / OpenSubtitles 都需要能出网**。国内网络直连 TMDB 与豆瓣大概率超时或被风控，需要给 Emby 容器配代理（`HTTP_PROXY`/`HTTPS_PROXY` 环境变量或系统代理）；豆瓣还需要浏览器 UA（插件已内置）。
6. **豆瓣抓取依赖站点 HTML/JSON 结构**，改版即失效；`EnableDouban` 默认关，建议小批量试跑再开。命中 403 会走熔断而不是硬打。
7. **0.1.2 的旁车回填 / 补图 / 多版本合并同样未做真机验证**。其中风险最高的是「多版本合并」——它会**改文件名**，所以 `MultiVersionDryRun` 默认为 **开**，请先跑一轮看 `multiversion-*.csv` 再关。
8. **服务端调优只改「不会立刻中断播放」的参数**。`MaxLibraryDbConnections`（4.10 叫 `MaxLibraryDatabaseConnections`）改动需要重启 Emby 才生效；`DatabaseCacheSizeMB` 是每条连接各占一份 SQLite cache，连接数调大时缓存会成倍吃内存，插件在连接数 >1 时会自动把建议值压到 512MB。
9. **不用 Harmony / IL 魔改**。神医助手那类「独占媒体信息提取」是通过 patch MovieDb 插件实现的，本插件只用官方 API（`IItemRepository.SaveMediaStreams` / `SaveImages` / `IServerConfigurationManager`），代价是能力上限低一点，好处是升级 Emby 不会整插件炸掉。
10. **4.10.1.0 / 4.10.2.0 / 4.10.3.0 没有对应的 NuGet SDK 包**。NuGet 上 4.10 只发布到 `4.10.0.24-beta2`，所以 emby410 包是按它编译的。补丁版本不删公开 API 是 .NET 生态的通行做法，但这是假设而非验证；万一哪天加载报 `MissingMethodException`，把 `build.ps1 -Targets 410 -EmbySdkVersion <更新的版本号>` 重编即可，源码不用改。

---

## 10. 从源码重新构建

```powershell
# 需要 .NET SDK 8.0+（只用于编译，不进产物）
cd C:\Users\Administrator\Doubao\chats\2026-12-17\new-chat
.\build.ps1                                            # 双包：emby49 + emby410
.\build.ps1 -Targets 410                               # 只出 4.10 包
.\build.ps1 -DeployTo 'D:\emby\programdata\plugins' -DeployFlavor 410   # 编译并部署

# 升 Emby 补丁版本：只改一个参数，源码不用动
.\build.ps1 -Targets 410 -EmbySdkVersion 4.10.0.31-beta
```

工程结构：

```
StrmGuard/
├─ Plugin.cs                 插件入口（IHasWebPages + 内嵌配置页）
├─ PluginConfiguration.cs    配置模型（public field，Emby XML 序列化，ConfigVersion=2）
├─ Core/
│  ├─ CloudDriveGovernor.cs  网盘闸门：限速 / 并发 / 熔断
│  ├─ MediaInfoCache.cs      0.1.2 媒体信息旁车（xml 读写 + 摘要）
│  ├─ StrmFile.cs            strm 解析、目录枚举
│  ├─ StrmStateStore.cs      状态库（XML，原子写）
│  ├─ StrmGuardRuntime.cs    运行时单例 + 静默时段 / 播放感知判定
│  └─ StrmLibraryHelper.cs   库查询助手（取 strm 条目、码流判断）
├─ MultiVersion/
│  └─ MultiVersionPlanner.cs 0.1.2 多版本分组 / 标签抽取 / 安全改名
├─ Tuning/
│  ├─ ServerTuner.cs         0.1.2 服务端体检 / 安全项应用 / GC
│  └─ ServerConfigCompat.cs  0.1.4 4.9/4.10 配置项改名兼容（反射）
├─ Tasks/                    8 个定时任务
├─ Scrape/                   NameParser / TmdbClient / DoubanClient / OmdbClient /
│                            FanartClient / MetadataAggregator / NfoWriter / ArtworkDownloader
├─ Proxy/                    0.1.4 ProxyLink（HMAC 签名 URL）
├─ Subtitles/                OpenSubtitlesClient / SubtitleText
├─ Providers/                StrmMediaSourceProvider（beta，0.1.4 起支持代理地址）
├─ Api/                      StrmGuardService（9 条 REST 路由）
└─ Configuration/            configurationpage.html（内嵌）
```

更细的实现说明看 `docs/架构与实现.md`，机制对照看 `docs/v0.1.2-机制对照.md`，
4.10 兼容 / 局域网代理 / 多源刮削看 `docs/v0.1.4-局域网代理与多源刮削.md`，
连接数与内存调优看 `docs/Emby-服务端调优清单.md`，调参与排障看 `docs/运维与调参.md`。
