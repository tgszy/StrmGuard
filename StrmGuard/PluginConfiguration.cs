using MediaBrowser.Model.Plugins;

namespace StrmGuard
{
    /// <summary>
    /// 插件配置。字段全部为 public field，Emby 用 XML 序列化到
    /// &lt;programdata&gt;/configurations/StrmGuard.xml，也可以在配置页里改。
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public int ConfigVersion = 3;

        // ───────────── 媒体库范围（v0.4）─────────────
        /// <summary>
        /// 勾选的媒体库 ItemId，多个用英文分号分隔。**留空 = 全部库**（老行为）。
        /// 入库/探测/刮削/字幕/补图/多版本都只处理这些库内的文件。
        /// </summary>
        public string LibraryScopeIds = "";

        // ───────────── 总开关 ─────────────
        public bool EnableInventory = true;      // 增量入库 + 失效检测
        public bool EnableProbe = true;          // 媒体信息探测（时长/码流）
        public bool EnableMediaInfoCache = true; // 媒体信息旁车（导出/恢复，零请求）
        public bool EnableScrape = false;        // TMDB 中文刮削（写 NFO + 图片）
        public bool EnablePosterFill = false;    // 缺失海报补齐
        public bool EnableSubtitle = false;      // 自动下载中文字幕
        public bool EnableMultiVersion = false;  // 多版本合并（改名）
        public bool EnableMaintenance = true;    // 每日体检 + 内存回收
        public bool EnableSourceOverride = false;// 播放源接管（beta）

        // ───────────── 播放感知 ─────────────
        /// <summary>有人正在播放时，后台任务自动让路（不抢网盘带宽、不触发转码争抢）。</summary>
        public bool PauseOnPlayback = true;

        // ───────────── 库路径 ─────────────
        /// <summary>STRM 根目录，多个用英文分号 ; 分隔。留空则只处理 Emby 库里已有的 strm 条目。</summary>
        public string StrmRoots = "";
        /// <summary>扫描时跳过的目录名（逗号分隔，匹配末级文件夹名）。</summary>
        public string ExcludeFolders = "@eaDir,#recycle,.recycle,recycle,extras,featurettes";

        // ───────────── 入库行为 ─────────────
        public int InventoryBatchSize = 200;         // 每批上报多少个文件变更
        public int InventoryBatchDelayMs = 800;      // 批次间隔，给 Emby 的监视器留出喘息
        public bool ReportFileSystemChanged = true;  // 用精准上报代替全库扫描
        public bool QueueFullLibraryScan = false;    // 兜底：上报后额外排一次全库扫描
        public bool DeleteMissingItems = false;      // strm 文件消失时从库中删除条目
        public bool ValidateStrmTargets = false;     // 对 strm 指向的地址做一次可达性探测

        // ───────────── 网盘风控 ─────────────
        /// <summary>每个域名每分钟最多请求次数。</summary>
        public int PerHostRequestsPerMinute = 60;
        /// <summary>风控重点域名（逗号分隔），命中时用更低的频率。</summary>
        public string StrictHosts = "115.com,115cdn.com,aliyundrive.com,alipan.com,quark.cn,uc.cn,baidu.com";
        /// <summary>风控重点域名的每分钟请求次数。</summary>
        public int StrictHostRequestsPerMinute = 12;
        /// <summary>每个域名同时进行的请求数上限。</summary>
        public int PerHostConcurrency = 1;
        public int RequestTimeoutMs = 15000;
        /// <summary>连续失败多少次后熔断该域名。</summary>
        public int BreakerFailureThreshold = 3;
        /// <summary>熔断冷静期（秒）。</summary>
        public int BreakerCooldownSeconds = 300;
        /// <summary>静默时段：该时段内所有定时任务直接跳过（避开网盘夜间风控扫描与带宽高峰）。</summary>
        public bool QuietHoursEnabled = true;
        public int QuietHoursStartHour = 2;
        public int QuietHoursEndHour = 6;

        // ───────────── 媒体信息探测 ─────────────
        public int ProbePerMinute = 6;               // 探测节奏，越小越安全
        public bool ProbeOnlyMissingStreams = true;  // 只探测库里没有码流信息的条码
        public int ProbeMaxPerRun = 200;             // 单次任务最多处理多少个

        // ───────────── 媒体信息旁车（对标 MediaInfoKeeper）─────────────
        /// <summary>每轮最多处理多少个条目。</summary>
        public int MediaInfoCachePerRun = 300;
        /// <summary>条目没码流但旁边有 mediainfo 旁车时，直接从旁车恢复（零网络请求）。</summary>
        public bool MediaInfoRestoreBeforeProbe = true;

        // ───────────── 多版本合并 ─────────────
        /// <summary>
        /// report  = 只出 CSV 报告（默认，绝对不改文件）
        /// metadata= 给库开「按元数据合并多版本」，靠 tmdbid 归并，**不动文件名**（推荐给小雅/同步型库）
        /// rename  = 按 Emby 命名规则重命名 strm（会破坏按哈希/路径同步的工具，慎用）
        /// </summary>
        public string MultiVersionMode = "report";
        /// <summary>旧字段，保留兼容：mode=rename 时才参考它。</summary>
        public bool MultiVersionDryRun = true;
        /// <summary>改名时一并改 nfo/字幕/图片/旁车文件名。</summary>
        public bool MultiVersionRenameCompanions = true;

        // ───────────── 缺失海报 ─────────────
        public int PosterFillPerRun = 100;

        // ───────────── 刮削 ─────────────
        public string TmdbApiKey = "";
        public string TmdbLanguage = "zh-CN";
        public string TmdbFallbackLanguage = "en-US";
        public string PosterSize = "w500";
        public string BackdropSize = "w1280";
        public bool WriteNfo = true;
        public bool DownloadImages = true;
        public bool OverwriteExistingNfo = false;
        public bool OverwriteExistingPoster = false;
        public int ScrapePerMinute = 20;             // TMDB 限制约 50 req/s，这里保守

        // ───────────── 多源刮削（v0.3）─────────────
        /// <summary>豆瓣：补中文简介/评分（无官方 API，走站点公开端点，可能偶发失败）。</summary>
        public bool EnableDouban = false;
        /// <summary>是否再抓一次条目页拿评分/评价人数（多一次请求）。</summary>
        public bool DoubanFetchDetail = true;
        public int DoubanPerMinute = 6;              // 豆瓣对高频访问更敏感，比对 TMDB 更保守
        /// <summary>OMDb：补 IMDb 评分/分级/时长。</summary>
        public bool EnableOmdb = false;
        public string OmdbApiKey = "";
        /// <summary>Fanart.tv：补透明 logo 与高清背景。</summary>
        public bool EnableFanart = false;
        public string FanartApiKey = "";
        /// <summary>有 Fanart.tv 背景时优先用它（社区上传的背景通常比 TMDB 更适合做背景墙）。</summary>
        public bool PreferFanartBackdrop = false;
        /// <summary>下载 clearlogo.png（Emby 详情页左侧透明标题图）。</summary>
        public bool WriteClearlogo = true;

        // ───────────── 局域网代理（v0.3）─────────────
        /// <summary>
        /// 开启后插件提供带签名的代理地址：客户端只看到 Emby 地址，插件每次播放重新读 strm 拿最新直链。
        /// 只对库里真实存在的 strm 路径发链接，不能代理任意 URL。
        /// </summary>
        public bool EnableLanProxy = false;
        /// <summary>代理地址前缀，例如 http://192.168.1.10:8096 。留空则用 Emby 自己的 ServerConfiguration 里的地址。</summary>
        public string ProxyBaseUrl = "";
        /// <summary>签名密钥（32 字节 hex）。留空时插件首次使用自动生成并保存，不要手改成短串。</summary>
        public string ProxySecret = "";
        /// <summary>代理链接有效期（分钟）。默认 12 小时。</summary>
        public int ProxyLinkTtlMinutes = 720;
        /// <summary>代理命中时用 302 跳转（推荐）：客户端直连网盘，Emby 不搬流量。</summary>
        public bool ProxyUseRedirect = true;

        // ───────────── 字幕 ─────────────
        public string OpenSubtitlesApiKey = "";
        public string OpenSubtitlesUsername = "";
        public string OpenSubtitlesPassword = "";
        /// <summary>优先语言，逗号分隔，按顺序尝试。</summary>
        public string SubtitleLanguages = "zh-cn,zh-tw,en";
        public bool SubtitleSkipIfExists = true;
        public int SubtitlePerMinute = 10;
        public bool SubtitleConvertToUtf8 = true;    // GBK/GB18030 → UTF-8
    }
}
