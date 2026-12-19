using MediaBrowser.Model.Plugins;

namespace StrmGuard
{
    /// <summary>
    /// 插件配置。**必须用属性（get/set），不能用 public 字段**：
    /// Emby 的 REST 层（/Plugins/{id}/Configuration）走 ServiceStack JSON，只认属性，
    /// 字段会被序列化成 {}，配置页读不到值、写回也落不了盘。
    /// XML 落盘（plugins/configurations/StrmGuard.xml）对属性和字段都支持，属性不影响老配置读取。
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public int ConfigVersion { get; set; } = 3;

        // ───────────── 媒体库范围（v0.4）─────────────
        /// <summary>
        /// 勾选的媒体库 ItemId，多个用英文分号分隔。**留空 = 全部库**（老行为）。
        /// 入库/探测/刮削/字幕/补图/多版本都只处理这些库内的文件。
        /// </summary>
        public string LibraryScopeIds { get; set; } = "";

        // ───────────── 总开关 ─────────────
        public bool EnableInventory { get; set; } = true;      // 增量入库 + 失效检测
        public bool EnableProbe { get; set; } = true;          // 媒体信息探测（时长/码流）
        public bool EnableMediaInfoCache { get; set; } = false; // 媒体信息旁车（默认关：会额外写一批 xml，按需开）
        public bool EnableScrape { get; set; } = false;        // TMDB 中文刮削（写 NFO + 图片）
        public bool EnablePosterFill { get; set; } = false;    // 缺失海报补齐
        public bool EnableSubtitle { get; set; } = false;      // 自动下载中文字幕
        public bool EnableMultiVersion { get; set; } = false;  // 多版本合并（改名）

    // ───────────── 实验性功能（0.1.25）─────────────
    /// <summary>
    /// 拼音首字母排序：把条目 SortName 改写成「A 阿凡达」，让中文库按拼音顺序排。
    /// 只在本插件主动执行（实验性功能页的按钮）时生效，不是定时任务。
    /// </summary>
    public bool EnablePinyinSort { get; set; } = false;

    /// <summary>
    /// 是否覆盖已有 SortName。默认 false = 只补空的，避免盖掉你手工调过的排序。
    /// </summary>
    public bool PinyinSortOverwrite { get; set; } = false;
        public bool EnableMaintenance { get; set; } = false;   // 每日体检 + 内存回收（默认关，按需开）

        /// <summary>
        /// 0.1.31：旧版本给 8 个任务都写了默认触发器，升级后一次性清空用的标记。
        /// 清完置 true 并落盘，以后不再动用户在 Emby 计划任务页自己配的触发器。
        /// </summary>
        public bool TaskTriggersPurgedV1 { get; set; } = false;

        // ───────────── 存储清理（0.1.31）─────────────
        /// <summary>是否自动清理插件自己产生的缓存与报告文件（插件启动、每日维护、手动点按钮时执行）。</summary>
        public bool StorageCleanupEnabled { get; set; } = true;
        /// <summary>体检报告 / 多版本报告 / 各类 *.txt、*.csv、*.log 保留天数。</summary>
        public int StorageReportKeepDays { get; set; } = 30;
        /// <summary>插件数据目录总占用上限（MB），超了从最旧的报告开始删。</summary>
        public int StorageMaxMb { get; set; } = 200;
        /// <summary>豆瓣缓存条目数上限，超了按最久未访问淘汰。</summary>
        public int DoubanMaxEntries { get; set; } = 20000;
        public bool EnableSourceOverride { get; set; } = false;// 播放源接管（beta）

        // ───────────── 播放感知 ─────────────
        /// <summary>有人正在播放时，后台任务自动让路（不抢网盘带宽、不触发转码争抢）。</summary>
        public bool PauseOnPlayback { get; set; } = false;      // 有人在看时不干活（默认关，按需开）

        // ───────────── 库路径 ─────────────
        /// <summary>STRM 根目录，多个用英文分号 ; 分隔。留空则只处理 Emby 库里已有的 strm 条目。</summary>
        public string StrmRoots { get; set; } = "";
        /// <summary>扫描时跳过的目录名（逗号分隔，匹配末级文件夹名）。</summary>
        public string ExcludeFolders { get; set; } = "@eaDir,#recycle,.recycle,recycle,extras,featurettes";

        // ───────────── 入库行为 ─────────────
        public int InventoryBatchSize { get; set; } = 200;         // 每批上报多少个文件变更
        public int InventoryBatchDelayMs { get; set; } = 800;      // 批次间隔，给 Emby 的监视器留出喘息
        public bool ReportFileSystemChanged { get; set; } = true;  // 用精准上报代替全库扫描
        public bool QueueFullLibraryScan { get; set; } = false;    // 兜底：上报后额外排一次全库扫描
        public bool DeleteMissingItems { get; set; } = false;      // strm 文件消失时从库中删除条目
        public bool ValidateStrmTargets { get; set; } = false;     // 对 strm 指向的地址做一次可达性探测

        // ───────────── 网盘风控 ─────────────
        /// <summary>每个域名每分钟最多请求次数。</summary>
        public int PerHostRequestsPerMinute { get; set; } = 60;
        /// <summary>风控重点域名（逗号分隔），命中时用更低的频率。</summary>
        public string StrictHosts { get; set; } = "115.com,115cdn.com,aliyundrive.com,alipan.com,quark.cn,uc.cn,baidu.com";
        /// <summary>风控重点域名的每分钟请求次数。</summary>
        public int StrictHostRequestsPerMinute { get; set; } = 12;
        /// <summary>每个域名同时进行的请求数上限。</summary>
        public int PerHostConcurrency { get; set; } = 1;
        public int RequestTimeoutMs { get; set; } = 15000;
        /// <summary>连续失败多少次后熔断该域名。</summary>
        public int BreakerFailureThreshold { get; set; } = 3;
        /// <summary>熔断冷静期（秒）。</summary>
        public int BreakerCooldownSeconds { get; set; } = 300;
        /// <summary>静默时段：该时段内所有定时任务直接跳过（避开网盘夜间风控扫描与带宽高峰）。</summary>
        public bool QuietHoursEnabled { get; set; } = true;
        public int QuietHoursStartHour { get; set; } = 2;
        public int QuietHoursEndHour { get; set; } = 6;

        // ───────────── 媒体信息探测 ─────────────
        public int ProbePerMinute { get; set; } = 6;               // 探测节奏，越小越安全
        public bool ProbeOnlyMissingStreams { get; set; } = true;  // 只探测库里没有码流信息的条码
        public int ProbeMaxPerRun { get; set; } = 200;             // 单次任务最多处理多少个
        /// <summary>ffprobe 路径；留空自动找（容器内通常是 /bin/ffprobe）。</summary>
        public string ProbeToolPath { get; set; } = "";
        /// <summary>单个条目探测超时（秒），网盘慢就调大，别太小否则大批超时。</summary>
        public int ProbeTimeoutSeconds { get; set; } = 45;
        /// <summary>探测失败后的退避小时数；期间不再重复请求同一个坏地址。</summary>
        public int ProbeRetryHours { get; set; } = 24;

        // ───────────── 媒体信息旁车（码流信息落盘，重建库不用重探）─────────────
        /// <summary>每轮最多处理多少个条目。</summary>
        public int MediaInfoCachePerRun { get; set; } = 300;
        /// <summary>条目没码流但旁边有 mediainfo 旁车时，直接从旁车恢复（零网络请求）。</summary>
        public bool MediaInfoRestoreBeforeProbe { get; set; } = true;

        // ───────────── 多版本合并 ─────────────
        /// <summary>
        /// report  = 只出 CSV 报告（默认，绝对不改文件）
        /// metadata= 给库开「按元数据合并多版本」，靠 tmdbid 归并，**不动文件名**（推荐给小雅/同步型库）
        /// rename  = 按 Emby 命名规则重命名 strm（会破坏按哈希/路径同步的工具，慎用）
        /// </summary>
        public string MultiVersionMode { get; set; } = "report";
        /// <summary>旧字段，保留兼容：mode=rename 时才参考它。</summary>
        public bool MultiVersionDryRun { get; set; } = true;
        /// <summary>改名时一并改 nfo/字幕/图片/旁车文件名。</summary>
        public bool MultiVersionRenameCompanions { get; set; } = true;

        // ───────────── 缺失海报 ─────────────
        public int PosterFillPerRun { get; set; } = 100;

        // ───────────── 刮削 ─────────────
        public string TmdbApiKey { get; set; } = "";
        public string TmdbLanguage { get; set; } = "zh-CN";

        /// <summary>TMDB API 根（可指向自建反代，结尾 /3 会自动补齐）。</summary>
        public string TmdbApiBase { get; set; } = "https://api.themoviedb.org/3";

        /// <summary>TMDB 图片根（可指向自建镜像，结尾 /t/p 会自动补齐）。</summary>
        public string TmdbImageBase { get; set; } = "https://image.tmdb.org/t/p";
        public string TmdbFallbackLanguage { get; set; } = "en-US";
        public string PosterSize { get; set; } = "w500";
        public string BackdropSize { get; set; } = "w1280";
        public bool WriteNfo { get; set; } = true;
        public bool DownloadImages { get; set; } = true;
        public bool OverwriteExistingNfo { get; set; } = false;
        public bool OverwriteExistingPoster { get; set; } = false;
        /// <summary>
        /// 每分钟刮多少条（TMDB 请求 + 图片下载合并计）。
        /// 网盘库的瓶颈不在 TMDB 而在「图片要从网盘/CDN 拉下来」，所以推荐 10~15；
        /// 调到 30 以上只在 TMDB 直连很快、且目录是本地盘时才安全。
        /// </summary>
        public int ScrapePerMinute { get; set; } = 15;

        /// <summary>
        /// 同时跑几条刮削（0/负数按 1 = 旧行为）。
        /// 网盘库推荐 4：瓶颈是「每条两个字段的往返 + 两张图」，并发 4 能把 20 秒/条 压到 4~6 秒/条，
        /// 总量仍由 ScrapePerMinute 的滑动窗口压住，不会把 TMDB 打出 429。
        /// 本地盘可以给 6~8；如果网盘开始限速（日志出现 429 / 5xx 增多）就降到 2。
        /// </summary>
        public int ScrapeConcurrency { get; set; } = 4;

        /// <summary>
        /// 豆瓣只在「缺中文简介 / 缺海报」时才查。默认开 = 省配额；
        /// 关掉 = 每条都问豆瓣（想补齐豆瓣评分时用，慢一倍以上）。
        /// </summary>
        public bool DoubanOnlyWhenMissing { get; set; } = true;

        /// <summary>每轮最多刮多少条。0/负数按 200 处理；首次全库回填可临时调大（如 800）。</summary>
        public int ScrapeMaxPerRun { get; set; } = 200;             // TMDB 限制约 50 req/s，这里保守

        /// <summary>
        /// 每轮最多刮多少部「剧集」（Series，不是单集）。0/负数按 60 处理。
        /// 剧集这一步会同时写 tvshow.nfo + poster.jpg + fanart.jpg，是海报的主要来源。
        /// 网盘场景推荐 40~60：一部剧要下 2 张图（海报+背景），60 部就是 120 次图片下载。
        /// </summary>
        public int ScrapeSeriesPerRun { get; set; } = 60;

        /// <summary>
        /// 剧集刮削范围（多选，逗号分隔）：只有命中所选特征的剧集才会被重新刮。
        /// 空 = 沿用旧行为（只刮没有主图 poster 的剧集）。
        /// 可选值：noImage（无海报）/ noThumb（无缩略图）/ noOverview（无简介）/
        ///        noZhOverview（无中文简介）/ noArt（无艺术图，即缺 fanart 背景图）/ defaultEpisodeTitle（集标题还是默认的 S01E01 之类）。
        /// </summary>
        public string ScrapeSeriesScopes { get; set; } = "noImage,noZhOverview";

        /// <summary>
        /// 元数据刮削语言，逗号分隔，**顺序即优先级**（勾选顺序）。
        /// 搜索用第一个；详情按顺序问，取第一个有简介（overview 非空）的结果。
        /// 默认 zh-CN → zh-TW → en-US。
        /// </summary>
        public string ScrapeLanguages { get; set; } = "zh-CN,zh-TW,en-US";

        /// <summary>本地已有 NFO 的条目直接跳过，不重复刮（换库/搬目录后也不会整库重刮）。</summary>
        public bool ScrapeSkipLocalNfo { get; set; } = true;

        /// <summary>
        /// 剧集重刮退避（小时）。范围里勾了「无海报」但它上次刮过又确实没图时，
        /// 隔这么久再试一次，避免每轮都去撞同一个不存在的图；0 = 不重试。
        /// </summary>
        public int ScrapeSeriesRetryHours { get; set; } = 6;

        /// <summary>
        /// TMDB 剧集组（episode group）识别。开启后，按「标准季集」查不到的单集会退回剧集组，
        /// 按组内绝对集号匹配 —— 动漫分割季、跨季连续编号（第 13 集其实是 S02E01）靠这个才对得上。
        /// </summary>
        public bool EnableEpisodeGroup { get; set; } = false;

        /// <summary>
        /// 剧集组类型：1=首播顺序 2=绝对顺序（默认，动漫最常用）3=DVD 4=数字 5=故事线 6=制作 7=电视。
        /// 找不到该类型时自动退到该剧的第一个剧集组。
        /// </summary>
        public int EpisodeGroupType { get; set; } = 2;

        /// <summary>指定剧集组 id（留空 = 按 <see cref="EpisodeGroupType"/> 自动挑）。</summary>
        public string EpisodeGroupId { get; set; } = "";

        // ───────────── 多源刮削（v0.3）─────────────
        /// <summary>豆瓣：补中文简介/评分（无官方 API，走站点公开端点，可能偶发失败）。</summary>
        public bool EnableDouban { get; set; } = false;
        /// <summary>是否再抓一次条目页拿评分/评价人数（多一次请求）。</summary>
        public bool DoubanFetchDetail { get; set; } = true;
        public int DoubanPerMinute { get; set; } = 6;              // 豆瓣对高频访问更敏感，比对 TMDB 更保守

        /// <summary>
        /// 豆瓣「身份池」轮询开关（默认关）。豆瓣没有 API Key，能扩配额的等效做法是多身份轮询：
        /// 内置 3 个移动 UA；填了 Cookie 就按 Cookie 分组轮流用，撞 403 自动换下一个身份重试一次。
        /// </summary>
        public bool DoubanIdentityPoolEnabled { get; set; } = false;

        /// <summary>豆瓣 Cookie，一行一组（如 bid=xxx; dbcl2=yyy）；一行也可以只写 UA。不需要登录就留空。</summary>
        public string DoubanCookies { get; set; } = "";
        /// <summary>OMDb：补 IMDb 评分/分级/时长。</summary>
        public bool EnableOmdb { get; set; } = false;
        public string OmdbApiKey { get; set; } = "";
        /// <summary>Fanart.tv：补透明 logo 与高清背景。</summary>
        public bool EnableFanart { get; set; } = false;
        public string FanartApiKey { get; set; } = "";
        /// <summary>有 Fanart.tv 背景时优先用它（社区上传的背景通常比 TMDB 更适合做背景墙）。</summary>
        public bool PreferFanartBackdrop { get; set; } = false;
        /// <summary>下载 clearlogo.png（Emby 详情页左侧透明标题图）。</summary>
        public bool WriteClearlogo { get; set; } = true;

        // ───────────── 出站代理（0.1.14 起：只给插件访问外网用，不参与播放）─────────────
        /// <summary>
        /// 开关：插件自己去访问 TMDB / OpenSubtitles / OMDb / Fanart / 豆瓣 时是否借出站代理。
        /// **与播放无关** —— 播放地址永远是 strm 里的原始直链，插件不改写、不代理。
        /// </summary>
        public bool OutboundProxyEnabled { get; set; } = false;
        /// <summary>代理地址，例如 http://192.168.0.111:20171（clash/v2ray 的 mixed 端口用 http:// 前缀即可）。</summary>
        public string OutboundProxyUrl { get; set; } = "";
        /// <summary>
        /// 生效方式：whitelist=只有 <see cref="OutboundProxyHosts"/> 里的域名走代理（默认，推荐）；
        /// all=全局，除内网/环回外的所有出站请求都走代理。
        /// 0.1.24 起默认改成白名单：只让「刮削站」借道，网盘直连、图床直连，比全局更快也更稳。
        /// </summary>
        public string OutboundProxyMode { get; set; } = "whitelist";
        /// <summary>走代理的域名，逗号分隔，按后缀匹配（填 tmdb.org 会覆盖 api.themoviedb.org / image.tmdb.org）。</summary>
        public string OutboundProxyHosts { get; set; } =
            "themoviedb.org,tmdb.org,image.tmdb.org,api.tmdb.org,opensubtitles.com,api.opensubtitles.com,omdbapi.com,www.omdbapi.com,fanart.tv,webservice.fanart.tv,assets.fanart.tv,douban.com,movie.douban.com,api.douban.com";

        // ───────────── API Key 账号池轮询（0.1.19）─────────────
        // 语义：主 key 放各自的 XxxApiKey 字段；这里只存「备用 key」和开关。
        // 未启用时行为与旧版完全一致；启用后按「主 key → 备用1 → 备用2 …」轮流，配额叠加。
        // 401（key 失效）冷却 6 小时；403 冷却 30 分钟；429（超额）冷却 2 分钟，自动换下一把。
        /// <summary>TMDB 账号池：开启后轮询 TmdbApiKey + TmdbApiKeys。</summary>
        public bool TmdbKeyPoolEnabled { get; set; } = false;
        /// <summary>TMDB 备用 key，一行一个（也吃逗号/分号）。主 key 仍填 TmdbApiKey。</summary>
        public string TmdbApiKeys { get; set; } = "";

        /// <summary>OpenSubtitles 账号池：配额按 key 计，轮询能成倍放大每日下载数。</summary>
        public bool OpenSubtitlesKeyPoolEnabled { get; set; } = false;
        public string OpenSubtitlesApiKeys { get; set; } = "";

        /// <summary>Fanart.tv 账号池。</summary>
        public bool FanartKeyPoolEnabled { get; set; } = false;
        public string FanartApiKeys { get; set; } = "";

        /// <summary>OMDb 账号池（免费 key 每天 1000 次，多把就多份）。</summary>
        public bool OmdbKeyPoolEnabled { get; set; } = false;
        public string OmdbApiKeys { get; set; } = "";

        // ───────────── 旧「局域网播放代理」字段（已停用，仅保留 XML 兼容）─────────────
        /// <summary>已停用：插件不再接管播放地址。字段保留只为老配置文件能正常反序列化。</summary>
        public bool EnableLanProxy { get; set; } = false;
        /// <summary>代理地址前缀，例如 http://192.168.1.10:8096 。留空则用 Emby 自己的 ServerConfiguration 里的地址。</summary>
        public string ProxyBaseUrl { get; set; } = "";
        /// <summary>签名密钥（32 字节 hex）。留空时插件首次使用自动生成并保存，不要手改成短串。</summary>
        public string ProxySecret { get; set; } = "";
        /// <summary>代理链接有效期（分钟）。默认 12 小时。</summary>
        public int ProxyLinkTtlMinutes { get; set; } = 720;
        /// <summary>代理命中时用 302 跳转（推荐）：客户端直连网盘，Emby 不搬流量。</summary>
        public bool ProxyUseRedirect { get; set; } = true;

        // ───────────── 字幕 ─────────────
        /// <summary>OpenSubtitles 只支持 Api-Key（官方匿名限额即可用），不再提供账号密码登录。</summary>
        public string OpenSubtitlesApiKey { get; set; } = "";
        /// <summary>优先语言，逗号分隔，按顺序尝试。</summary>
        public string SubtitleLanguages { get; set; } = "zh-cn,zh-tw,en";
        public bool SubtitleSkipIfExists { get; set; } = true;
        public int SubtitlePerMinute { get; set; } = 10;
        public bool SubtitleConvertToUtf8 { get; set; } = true;    // GBK/GB18030 → UTF-8

        /// <summary>
        /// 落盘前统一夹一遍数值。页面输入框能填 0、负数、范围外的值，接口也能直接 POST 任意 JSON，
        /// 坏值一旦流进调度层就会变成「并发 0 = 永不执行」「间隔 -1 = 死循环」。
        /// 这里只做边界收敛，不改业务判定。
        /// </summary>
        public void Sanitize()
        {
            StorageReportKeepDays = Clamp(StorageReportKeepDays, 1, 3650);
            StorageMaxMb = Clamp(StorageMaxMb, 10, 10240);
            DoubanMaxEntries = Clamp(DoubanMaxEntries, 100, 500000);
            InventoryBatchSize = Clamp(InventoryBatchSize, 10, 5000);
            InventoryBatchDelayMs = Clamp(InventoryBatchDelayMs, 0, 60000);
            PerHostRequestsPerMinute = Clamp(PerHostRequestsPerMinute, 1, 600);
            StrictHostRequestsPerMinute = Clamp(StrictHostRequestsPerMinute, 1, 120);
            PerHostConcurrency = Clamp(PerHostConcurrency, 1, 8);
            RequestTimeoutMs = Clamp(RequestTimeoutMs, 1000, 300000);
            BreakerFailureThreshold = Clamp(BreakerFailureThreshold, 1, 100);
            BreakerCooldownSeconds = Clamp(BreakerCooldownSeconds, 10, 86400);
            QuietHoursStartHour = Clamp(QuietHoursStartHour, 0, 23);
            QuietHoursEndHour = Clamp(QuietHoursEndHour, 0, 23);
            ProbePerMinute = Clamp(ProbePerMinute, 1, 120);
            ProbeMaxPerRun = Clamp(ProbeMaxPerRun, 1, 20000);
            ProbeTimeoutSeconds = Clamp(ProbeTimeoutSeconds, 5, 600);
            ProbeRetryHours = Clamp(ProbeRetryHours, 0, 720);
            MediaInfoCachePerRun = Clamp(MediaInfoCachePerRun, 1, 20000);
            PosterFillPerRun = Clamp(PosterFillPerRun, 1, 20000);
            ScrapePerMinute = Clamp(ScrapePerMinute, 1, 600);
            ScrapeConcurrency = Clamp(ScrapeConcurrency, 1, 8);
            ScrapeMaxPerRun = Clamp(ScrapeMaxPerRun, 1, 20000);
            ScrapeSeriesPerRun = Clamp(ScrapeSeriesPerRun, 0, 5000);
            ScrapeSeriesRetryHours = Clamp(ScrapeSeriesRetryHours, 0, 720);
            DoubanPerMinute = Clamp(DoubanPerMinute, 1, 120);
            ProxyLinkTtlMinutes = Clamp(ProxyLinkTtlMinutes, 1, 1440);
            SubtitlePerMinute = Clamp(SubtitlePerMinute, 1, 120);

            if (string.IsNullOrWhiteSpace(ScrapeLanguages))
            {
                ScrapeLanguages = "zh-CN,zh-TW,en-US";
            }

            if (string.IsNullOrWhiteSpace(SubtitleLanguages))
            {
                SubtitleLanguages = "zh-cn,zh-tw,en";
            }

            if (string.IsNullOrWhiteSpace(TmdbLanguage))
            {
                TmdbLanguage = "zh-CN";
            }

            if (ConfigVersion < 1)
            {
                ConfigVersion = 1;
            }
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }
    }
}
