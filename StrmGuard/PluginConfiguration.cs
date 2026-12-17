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
        public bool EnableMediaInfoCache { get; set; } = true; // 媒体信息旁车（导出/恢复，零请求）
        public bool EnableScrape { get; set; } = false;        // TMDB 中文刮削（写 NFO + 图片）
        public bool EnablePosterFill { get; set; } = false;    // 缺失海报补齐
        public bool EnableSubtitle { get; set; } = false;      // 自动下载中文字幕
        public bool EnableMultiVersion { get; set; } = false;  // 多版本合并（改名）
        public bool EnableMaintenance { get; set; } = true;    // 每日体检 + 内存回收
        public bool EnableSourceOverride { get; set; } = false;// 播放源接管（beta）

        // ───────────── 播放感知 ─────────────
        /// <summary>有人正在播放时，后台任务自动让路（不抢网盘带宽、不触发转码争抢）。</summary>
        public bool PauseOnPlayback { get; set; } = true;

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

        // ───────────── 媒体信息旁车（对标 MediaInfoKeeper）─────────────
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
        public int ScrapePerMinute { get; set; } = 20;

        /// <summary>每轮最多刮多少条。0/负数按 200 处理；首次全库回填可临时调大（如 800）。</summary>
        public int ScrapeMaxPerRun { get; set; } = 200;             // TMDB 限制约 50 req/s，这里保守

        /// <summary>本地已有 NFO 的条目直接跳过，不重复刮（换库/搬目录后也不会整库重刮）。</summary>
        public bool ScrapeSkipLocalNfo { get; set; } = true;

        // ───────────── 多源刮削（v0.3）─────────────
        /// <summary>豆瓣：补中文简介/评分（无官方 API，走站点公开端点，可能偶发失败）。</summary>
        public bool EnableDouban { get; set; } = false;
        /// <summary>是否再抓一次条目页拿评分/评价人数（多一次请求）。</summary>
        public bool DoubanFetchDetail { get; set; } = true;
        public int DoubanPerMinute { get; set; } = 6;              // 豆瓣对高频访问更敏感，比对 TMDB 更保守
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
        /// <summary>生效方式：whitelist=只走下面列出的域名（推荐）；all=除内网外全走。</summary>
        public string OutboundProxyMode { get; set; } = "whitelist";
        /// <summary>走代理的域名，逗号分隔，按后缀匹配。</summary>
        public string OutboundProxyHosts { get; set; } =
            "api.themoviedb.org,image.tmdb.org,api.opensubtitles.com,opensubtitles.com,www.omdbapi.com,webservice.fanart.tv,api.douban.com,movie.douban.com,douban.com";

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
        public string OpenSubtitlesApiKey { get; set; } = "";
        public string OpenSubtitlesUsername { get; set; } = "";
        public string OpenSubtitlesPassword { get; set; } = "";
        /// <summary>优先语言，逗号分隔，按顺序尝试。</summary>
        public string SubtitleLanguages { get; set; } = "zh-cn,zh-tw,en";
        public bool SubtitleSkipIfExists { get; set; } = true;
        public int SubtitlePerMinute { get; set; } = 10;
        public bool SubtitleConvertToUtf8 { get; set; } = true;    // GBK/GB18030 → UTF-8
    }
}
