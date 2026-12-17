using MediaBrowser.Model.Plugins;

namespace StrmGuard
{
    /// <summary>
    /// 插件配置。字段全部为 public field，Emby 用 XML 序列化到
    /// &lt;programdata&gt;/configurations/StrmGuard.xml，也可以在配置页里改。
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public int ConfigVersion = 2;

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
        /// <summary>true = 只生成 CSV 报告，不改名（默认，安全）。</summary>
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
