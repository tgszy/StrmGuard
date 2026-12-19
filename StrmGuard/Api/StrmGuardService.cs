using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Proxy;
using StrmGuard.Tuning;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace StrmGuard.Api
{
    [Route("/StrmGuard/Status", "GET", Summary = "STRM Guard 运行状态")]
    public class GetStrmGuardStatus : IReturn<object>
    {
    }

    [Route("/StrmGuard/Diagnostics", "GET", Summary = "一键导出诊断信息（脱敏）")]
    public class GetStrmGuardDiagnostics : IReturn<object>
    {
    }

    [Route("/StrmGuard/Items", "GET", Summary = "STRM Guard 条目列表")]
    public class GetStrmGuardItems : IReturn<object>
    {
        public string Status { get; set; }
        public int Limit { get; set; }
    }

    [Route("/StrmGuard/Run", "POST", Summary = "立即执行某个 STRM Guard 任务")]
    public class RunStrmGuardTask : IReturn<object>
    {
        public string Task { get; set; }
    }

    [Route("/StrmGuard/Reset", "POST", Summary = "重置标记/熔断器")]
    public class ResetStrmGuardState : IReturn<object>
    {
        /// <summary>breakers | scrape | failed | probe | subtitle | keypool | all</summary>
        public string What { get; set; }
    }

    [Route("/StrmGuard/Counters/Reset", "POST", Summary = "清空域名请求计数（发起/经代理/失败/熔断）")]
    public class ResetStrmGuardCounters : IReturn<object>
    {
    }

    [Route("/StrmGuard/Branding", "GET", Summary = "读取 Emby 自定义 CSS 与本插件的抽屉隐藏项")]
    public class GetStrmGuardBranding : IReturn<object>
    {
    }

    [Route("/StrmGuard/Branding", "POST", Summary = "把抽屉隐藏项写进 Emby 自定义 CSS")]
    public class SetStrmGuardBranding : IReturn<object>
    {
        /// <summary>要隐藏的抽屉项显示名（.navMenuOption 内部 title）。传空数组＝清空本插件的隐藏规则。</summary>
        public List<string> Hidden { get; set; }
    }

    [Route("/StrmGuard/Storage", "GET", Summary = "插件数据目录占用（缓存/报告/状态库）")]
    public class GetStrmGuardStorage : IReturn<object>
    {
    }

    [Route("/StrmGuard/Storage/Clean", "POST", Summary = "立刻清理插件数据目录（过期缓存/超期报告/临时文件）")]
    public class CleanStrmGuardStorage : IReturn<object>
    {
        /// <summary>true = 连同未过期的缓存一起按上限淘汰（默认 false，只删过期的）。</summary>
        public bool? Aggressive { get; set; }
    }

    [Route("/StrmGuard/Server", "GET", Summary = "Emby 服务端体检（连接数/缓存/内存）")]
    public class GetStrmGuardServer : IReturn<object>
    {
    }

    [Route("/StrmGuard/Server/Apply", "POST", Summary = "应用安全项建议值")]
    public class ApplyStrmGuardServer : IReturn<object>
    {
        /// <summary>true 时同时把 VacuumDatabaseOnStartup 置为 true（下次重启整理数据库）。</summary>
        public bool Vacuum { get; set; }
    }

    [Route("/StrmGuard/Maintenance", "POST", Summary = "立即做一次内存回收")]
    public class RunStrmGuardMaintenance : IReturn<object>
    {
    }

    [Route("/StrmGuard/Proxy", "GET", Summary = "局域网代理：校验签名后 302 到 strm 里的最新直链")]
    public class ProxyPlayRequest : IReturnVoid, IRequiresRequest
    {
        /// <summary>由 Emby 的服务框架注入，用来直接写 302 / 403。</summary>
        public IRequest Request { get; set; }

        /// <summary>base64url 编码的 strm 绝对路径。</summary>
        public string p { get; set; }

        /// <summary>过期时间（UTC ticks）。</summary>
        public string e { get; set; }

        /// <summary>HMAC 签名。</summary>
        public string k { get; set; }
    }

    [Route("/StrmGuard/Proxy/Link", "POST", Summary = "为指定 strm 生成局域网代理地址")]
    public class CreateStrmGuardProxyLink : IReturn<object>, IRequiresRequest
    {
        public IRequest Request { get; set; }

        public string Path { get; set; }
    }

    [Route("/StrmGuard/OpenSub/Test", "POST", Summary = "测试 OpenSubtitles Api-Key 是否可用（走当前出站代理）")]
    public class TestStrmGuardOpenSub : IReturn<object>
    {
        /// <summary>可选：不为空则测这一把 key，否则测已保存的。</summary>
        public string ApiKey { get; set; }

        /// <summary>可选：为 true 时顺便用已保存的账号密码换一次 token。</summary>
        public bool TestLogin { get; set; }
    }

    [Route("/StrmGuard/Libraries", "GET", Summary = "列出所有媒体库及其当前关键设置")]
    public class GetStrmGuardLibraries : IReturn<object>
    {
    }

    [Route("/StrmGuard/Libraries/Scope", "POST", Summary = "保存「媒体库范围」")]
    public class SetStrmGuardLibraryScope : IReturn<object>
    {
        /// <summary>分号分隔的库 ItemId；空字符串 = 全部库。</summary>
        public string Ids { get; set; }
    }

    [Route("/StrmGuard/Libraries/Apply", "POST", Summary = "批量修改媒体库设置（实时监控/字幕语言/TMDB/原生多版本合并）")]
    public class ApplyStrmGuardLibraryOptions : IReturn<object>
    {
        /// <summary>【已停用】0.1.14 起批量设置只作用于已保存的范围，这个字段传什么都不生效。</summary>
        public string Ids { get; set; }

        public bool? RealtimeMonitor { get; set; }
        public bool? EnableTmdb { get; set; }
        public bool? MultiVersionByMetadata { get; set; }
        public bool? SaveLocalMetadata { get; set; }
        /// <summary>字幕下载语言，逗号分隔；支持 zh-cn / chi / eng 这类写法，内部归一成三字母码。</summary>
        public string SubtitleLanguages { get; set; }
        public string PreferredMetadataLanguage { get; set; }
    }

    [Route("/StrmGuard/Version", "GET", Summary = "插件版本与 GitHub 最新 Release 检查")]
    public class GetStrmGuardVersion : IReturn<object>
    {
        /// <summary>为 true 时不去请求 GitHub，只返回本地版本与仓库地址。</summary>
        public bool Local { get; set; }
    }

    [Route("/StrmGuard/Proxy/Test", "POST", Summary = "测试出站代理链路（默认打 TMDB 配置接口）")]
    public class TestStrmGuardProxy : IReturn<object>
    {
        /// <summary>可选：要探测的地址，留空用 https://api.themoviedb.org/3/configuration。</summary>
        public string Url { get; set; }

        /// <summary>可选：临时指定代理地址；留空用已保存的。传 "direct" 表示强制直连。</summary>
        public string ProxyUrl { get; set; }
    }

    [Route("/StrmGuard/Proxy/Providers", "GET", Summary = "查看代理作用范围：已覆盖多少个 Emby 内置元数据获取器")]
    public class GetStrmGuardProviderProxy : IReturn<object>
    {
    }

    [Route("/StrmGuard/Proxy/Providers/Apply", "POST", Summary = "把代理作用范围应用到 Emby 内置元数据获取器（TMDB / OpenSubtitles / OMDb 等）")]
    public class ApplyStrmGuardProviderProxy : IReturn<object>
    {
    }

    [Route("/StrmGuard/Fetchers", "GET", Summary = "读取某一类型（Movie/Series）的元数据获取器顺序")]
    public class GetStrmGuardFetchers : IReturn<object>
    {
        /// <summary>Movie 或 Series（也接受 movies / tvshows 这类 collectionType 写法）。</summary>
        public string Type { get; set; }
    }

    [Route("/StrmGuard/Fetchers/Order", "POST", Summary = "把元数据获取器顺序写到范围内所有同类库")]
    public class SetStrmGuardFetcherOrder : IReturn<object>
    {
        public string Type { get; set; }

        /// <summary>分号分隔的元数据获取器 id，按想要的先后顺序排列。</summary>
        public string Order { get; set; }
    }

    [Route("/StrmGuard/Libraries/MultiVersion", "POST", Summary = "按类型（电影/电视剧）开关「同库内按元数据合并多版本」")]
    public class ApplyStrmGuardMultiVersion : IReturn<object>
    {
        /// <summary>电影库（collectionType=movies）；null = 不改。</summary>
        public bool? Movies { get; set; }

        /// <summary>剧集库（collectionType=tvshows）；null = 不改。</summary>
        public bool? Tv { get; set; }
    }

    [Route("/StrmGuard/SortName", "GET", Summary = "拼音首字母排序：预览将要写入的 SortName（不写库）")]
    public class PreviewStrmGuardSortName : IReturn<object>
    {
    }

    [Route("/StrmGuard/SortName/Apply", "POST", Summary = "拼音首字母排序：把 SortName 写成「A 阿凡达」")]
    public class ApplyStrmGuardSortName : IReturn<object>
    {
    }

    [Route("/StrmGuard/MissingEpisodes", "GET", Summary = "查看缺少的集：按已入库季集号找断档")]
    public class GetStrmGuardMissingEpisodes : IReturn<object>
    {
        /// <summary>参与查询的媒体库 id，逗号分隔；留空 = 用首页治理范围。</summary>
        public string LibraryIds { get; set; }
    }

    [Route("/StrmGuard/MissingEpisodes/Fill", "POST", Summary = "补充元数据：重置缺集剧的刮削状态，并立刻跑一次增量入库")]
    public class FillStrmGuardMissingEpisodes : IReturn<object>
    {
        /// <summary>参与处理的媒体库 id，逗号分隔；留空 = 用首页治理范围。</summary>
        public string LibraryIds { get; set; }

        /// <summary>只补这些剧（Emby 条目 id，逗号分隔）。留空 = 范围内所有缺集剧。</summary>
        public string SeriesIds { get; set; }
    }

    [Route("/StrmGuard/Douban/Test", "GET", Summary = "豆瓣排障：按片名走一遍搜索+详情，返回原始结果与失败原因")]
    public class TestStrmGuardDouban : IReturn<object>
    {
        /// <summary>要查的片名（建议填你库里刮不到中文简介的那部）。</summary>
        public string Query { get; set; }

        /// <summary>movie（默认）或 tv。</summary>
        public string Kind { get; set; }
    }

    [Route("/StrmGuard/KeyPool", "GET", Summary = "查看 API Key 账号池状态（每把 key 的用法/冷却）")]
    public class GetStrmGuardKeyPool : IReturn<object>
    {
    }

    [Route("/StrmGuard/KeyPool/Test", "POST", Summary = "逐把测试某个源的 API Key 是否可用（结果写回冷却状态）")]
    public class TestStrmGuardKeyPool : IReturn<object>
    {
        /// <summary>tmdb / opensubtitles / fanart / omdb。</summary>
        public string Source { get; set; }

        /// <summary>可选：用页面上没保存的主 key 来测。</summary>
        public string Primary { get; set; }

        /// <summary>可选：用页面上没保存的备用 key 串（一行一个）。</summary>
        public string Extras { get; set; }

        /// <summary>可选：按「账号池已启用」来测，会连备用 key 一起测。</summary>
        public bool Enabled { get; set; }
    }

    /// <summary>
    /// 给配置页和 curl 用的轻量接口。所有路由都在 /StrmGuard 下。
    /// 注意：Emby 的 [Authenticated] 只代表「已登录」，任何普通 Emby 账号都能过，
    /// 所以每个 action 开头都走 DenyNonAdmin()，按 Policy.IsAdministrator 拦成 403；
    /// 已停用的播放代理路由（ProxyPlayRequest，只返回 410）豁免。
    /// </summary>
    [Authenticated]
    public class StrmGuardService : IService, IRequiresRequest
    {
        /// <summary>当前请求；由 Emby 的服务框架注入，用于管理员校验。</summary>
        public IRequest Request { get; set; }

        private readonly ILogger _logger;
        private readonly ITaskManager _taskManager;
        private readonly IServerConfigurationManager _configManager;
        private readonly IApplicationPaths _appPaths;
        private readonly ILibraryManager _libraryManager;
        private readonly IHttpClient _httpClient;
        private readonly IApplicationHost _appHost;
        private readonly IProviderManager _providerManager;
        private readonly MediaBrowser.Model.Serialization.IJsonSerializer _jsonSerializer;

        public StrmGuardService(
            ILogger logger,
            ITaskManager taskManager,
            IServerConfigurationManager configManager,
            IApplicationPaths appPaths,
            ILibraryManager libraryManager,
            IHttpClient httpClient,
            IApplicationHost appHost,
            IProviderManager providerManager,
            MediaBrowser.Model.Serialization.IJsonSerializer jsonSerializer,
            MediaBrowser.Controller.Library.IUserManager userManager,
            MediaBrowser.Controller.Security.IAuthenticationRepository authRepository)
        {
            _logger = logger;
            _taskManager = taskManager;
            _configManager = configManager;
            _appPaths = appPaths;
            _libraryManager = libraryManager;
            _httpClient = httpClient;
            _appHost = appHost;
            _providerManager = providerManager;
            _jsonSerializer = jsonSerializer;

            // 管理员校验用：先探一次容器导出（只写日志），再用注入的实例绑定
            AdminGuard.ProbeExports(appHost);
            AdminGuard.Bind(userManager, authRepository);
            AdminGuard.Bind(appHost);

            // 0.1.31：插件构造函数注入不到 ITaskManager，这里交给 Plugin，
            // 用途只剩「升级后一次性清掉旧版本写进去的默认触发器」，之后不再主动添加任何触发器。
            Plugin.TaskManager = taskManager;
            Plugin.Log = _logger;
            try
            {
                var plugin = Plugin.Instance;
                if (plugin != null)
                {
                    plugin.PurgeLegacyTaskTriggers();
                }
            }
            catch (Exception)
            {
            }

            // 启动 60 秒后再做一次存储家政：避开启动高峰（Emby 这时在建库、扫插件），
            // 而且此时各任务的触发器状态已经稳定。失败只写日志，不影响启动。
            try
            {
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                        StrmGuard.Core.StorageJanitor.CleanIfEnabled(
                            Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder,
                            Plugin.Settings,
                            _logger);
                    }
                    catch (Exception)
                    {
                    }
                });
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 管理员闸门：返回 true 表示已经写了 403，调用方直接 return null。
        /// 只读接口也走这里——诊断信息里有路径、域名、Key 前缀，不该给普通账号看。
        /// </summary>
        private bool DenyNonAdmin(object request)
        {
            // 已停用的播放代理只回 410，不需要管理员，否则旧客户端会看到 403 以为是权限问题
            if (request is ProxyPlayRequest)
            {
                return false;
            }

            var reason = AdminGuard.Check(Request);
            if (reason == null)
            {
                return false;
            }

            try
            {
                var res = Request == null ? null : Request.Response;
                if (res != null)
                {
                    res.StatusCode = 403;
                    res.ContentType = "application/json; charset=utf-8";
                }
            }
            catch (Exception)
            {
            }

            try
            {
                if (Plugin.Log != null)
                {
                    Plugin.Log.Warn("STRM Guard: 拒绝非管理员访问 " +
                                    (Request == null ? "?" : Request.PathInfo) + " - " + reason);
                }
            }
            catch (Exception)
            {
            }

            return true;
        }

        /// <summary>
        /// 一键导出诊断：版本、配置摘要（Key 只留前 4 位）、状态库分布、闸门计数、各任务上次结果。
        /// 全程只读，不改任何配置，可以放心整段复制出去排查。
        /// </summary>
        public object Get(GetStrmGuardDiagnostics request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            var report = new Dictionary<string, object>();

            report["生成时间"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            report["插件版本"] = Plugin.Instance == null ? "" : Plugin.Instance.Version.ToString();
            try
            {
                report["Emby 版本"] = _appHost == null ? "" : _appHost.ApplicationVersion.ToString();
            }
            catch (Exception)
            {
                report["Emby 版本"] = "";
            }

            report["运行时"] = Environment.OSVersion + " / .NET " + Environment.Version;
            report["数据目录"] = runtime.DataFolder;

            var scopeCount = (cfg.LibraryScopeIds ?? string.Empty)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Length;

            report["配置摘要"] = new Dictionary<string, object>
            {
                { "StrmRoots", cfg.StrmRoots },
                { "ExcludeFolders", cfg.ExcludeFolders },
                { "媒体库范围数量（0 = 全部）", scopeCount },
                { "增量入库", cfg.EnableInventory },
                { "媒体信息探测", cfg.EnableProbe },
                { "TMDB 刮削", cfg.EnableScrape },
                { "字幕落地", cfg.EnableSubtitle },
                { "缺失海报补齐", cfg.EnablePosterFill },
                { "多版本合并", cfg.EnableMultiVersion },
                { "多源：豆瓣/OMDb/Fanart", (cfg.EnableDouban ? "豆" : "-") + (cfg.EnableOmdb ? "O" : "-") + (cfg.EnableFanart ? "F" : "-") },
                { "有人在看时让路", cfg.PauseOnPlayback },
                { "每日维护", cfg.EnableMaintenance },
                { "存储清理", cfg.StorageCleanupEnabled ? ("保留 " + cfg.StorageReportKeepDays + " 天 / 上限 " + cfg.StorageMaxMb + " MB") : "关" },
                { "域名限速（次/分）", cfg.PerHostRequestsPerMinute },
                { "域名并发", cfg.PerHostConcurrency },
                { "刮削限速（次/分）", cfg.ScrapePerMinute },
                { "刮削并发", cfg.ScrapeConcurrency },
                { "出站代理", cfg.OutboundProxyEnabled ? (cfg.OutboundProxyUrl ?? string.Empty) : "关" },
                { "TMDB Key", MaskSecret(cfg.TmdbApiKey) },
                { "TMDB Key 池", MaskSecret(cfg.TmdbApiKeys) },
                { "OpenSubtitles Key", MaskSecret(cfg.OpenSubtitlesApiKey) },
                { "OMDb Key", MaskSecret(cfg.OmdbApiKey) },
                { "Fanart Key", MaskSecret(cfg.FanartApiKey) },
                { "豆瓣 Cookie", string.IsNullOrWhiteSpace(cfg.DoubanCookies) ? "（空）" : "已填写" }
            };

            List<StrmRecord> records;
            try
            {
                records = runtime.State.GetAll() ?? new List<StrmRecord>();
            }
            catch (Exception)
            {
                records = new List<StrmRecord>();
            }

            var byStatus = new Dictionary<string, int>();
            foreach (var record in records)
            {
                var key = string.IsNullOrWhiteSpace(record.Status) ? "unknown" : record.Status;
                int seen;
                byStatus.TryGetValue(key, out seen);
                byStatus[key] = seen + 1;
            }

            report["状态库"] = new Dictionary<string, object>
            {
                { "记录数", records.Count },
                { "按状态分布", byStatus }
            };

            try
            {
                var statePath = Path.Combine(runtime.DataFolder ?? string.Empty, "state.xml");
                report["状态库文件"] = File.Exists(statePath)
                    ? statePath + "（" + (new FileInfo(statePath).Length / 1024) + " KB）"
                    : statePath + "（尚未落盘）";
            }
            catch (Exception)
            {
            }

            var errors = new List<Dictionary<string, object>>();
            foreach (var record in records.Where(r => !string.IsNullOrWhiteSpace(r.LastError)).Take(15))
            {
                errors.Add(new Dictionary<string, object>
                {
                    { "Path", record.Path },
                    { "LastError", record.LastError }
                });
            }

            report["最近错误"] = errors;

            try
            {
                report["闸门（按域名）"] = runtime.Governor.Snapshot();
            }
            catch (Exception ex)
            {
                report["闸门（按域名）"] = "读取失败：" + ex.Message;
            }

            try
            {
                var tasks = new List<Dictionary<string, object>>();
                if (_taskManager != null)
                {
                    foreach (var worker in _taskManager.ScheduledTasks)
                    {
                        if (worker == null || worker.ScheduledTask == null)
                        {
                            continue;
                        }

                        var task = worker.ScheduledTask;
                        if (!string.Equals(task.Category, "STRM Guard", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var item = new Dictionary<string, object>();
                        item["Key"] = task.Key;
                        item["Name"] = task.Name;

                        try
                        {
                            var last = worker.LastExecutionResult;
                            item["上次状态"] = last == null ? "未运行" : last.Status.ToString();
                            item["上次开始"] = last == null || last.StartTimeUtc == DateTime.MinValue
                                ? ""
                                : last.StartTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                            item["上次结束"] = last == null || last.EndTimeUtc == DateTime.MinValue
                                ? ""
                                : last.EndTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                        }
                        catch (Exception)
                        {
                        }

                        tasks.Add(item);
                    }
                }

                report["任务"] = tasks;
            }
            catch (Exception ex)
            {
                report["任务"] = "读取失败：" + ex.Message;
            }

            return report;
        }

        /// <summary>Key 只留前 4 位，避免诊断信息传出去把额度送人。</summary>
        private static string MaskSecret(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "（空）";
            }

            var trimmed = value.Trim();
            if (trimmed.Length <= 4)
            {
                return "****";
            }

            return trimmed.Substring(0, 4) + "****（长度 " + trimmed.Length + "）";
        }

        public object Get(GetStrmGuardStatus request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var records = runtime.State.GetAll();

            return new
            {
                plugin = new
                {
                    version = Plugin.Instance == null ? "" : Plugin.Instance.Version.ToString(),
                    id = Plugin.Instance == null ? "" : Plugin.Instance.Id.ToString()
                },
                switches = new
                {
                    inventory = cfg.EnableInventory,
                    probe = cfg.EnableProbe,
                    mediaInfoCache = cfg.EnableMediaInfoCache,
                    scrape = cfg.EnableScrape,
                    posterFill = cfg.EnablePosterFill,
                    subtitle = cfg.EnableSubtitle,
                    multiVersion = cfg.EnableMultiVersion,
                    maintenance = cfg.EnableMaintenance,
                    sourceOverride = cfg.EnableSourceOverride,
                    pauseOnPlayback = cfg.PauseOnPlayback
                },
                quietHours = new
                {
                    enabled = cfg.QuietHoursEnabled,
                    start = cfg.QuietHoursStartHour,
                    end = cfg.QuietHoursEndHour,
                    active = GuardRules.InQuietHours(cfg, DateTime.Now)
                },
                totals = new
                {
                    records = records.Count,
                    ok = records.Count(r => string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase)),
                    dead = records.Count(r => string.Equals(r.Status, "dead", StringComparison.OrdinalIgnoreCase)),
                    probed = records.Count(r => r.LastProbeUtcTicks > 0),
                    scraped = records.Count(r => r.LastScrapeUtcTicks > 0),
                    subtitled = records.Count(r => r.LastSubtitleUtcTicks > 0)
                },
                hosts = runtime.Governor.Snapshot(),
                counters = new
                {
                    startUtc = runtime.Governor.StatsStartedUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                    startLocal = runtime.Governor.StatsStartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    nowLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    // 官方镜像默认是 UTC 时区，界面上的「本地时间」会和用户墙上时钟差几小时，
                    // 不带偏移量就会被当成 bug 报回来，所以把服务器真实偏移一起给出去。
                    tzOffset = (DateTimeOffset.Now.Offset < TimeSpan.Zero ? "-" : "+")
                        + DateTimeOffset.Now.Offset.Duration().ToString(@"hh\:mm"),
                    hours = Math.Round((DateTime.UtcNow - runtime.Governor.StatsStartedUtc).TotalHours, 1)
                },
                outboundProxy = new
                {
                    enabled = cfg.OutboundProxyEnabled,
                    url = cfg.OutboundProxyUrl,
                    mode = cfg.OutboundProxyMode,
                    hosts = cfg.OutboundProxyHosts,
                    configured = Proxy.OutboundProxy.Configured,
                    patchedProviders = ProviderProxy.PatchedCount,
                    patchMessage = ProviderProxy.LastMessage
                },
                tasks = _taskManager.ScheduledTasks
                    .Where(t => string.Equals(t.Category, "STRM Guard", StringComparison.OrdinalIgnoreCase))
                    .Select(t => new
                    {
                        name = t.Name,
                        key = t.ScheduledTask == null ? t.Name : t.ScheduledTask.Key,
                        state = t.State.ToString(),
                        progress = t.CurrentProgress
                    })
                    .ToList()
            };
        }

        public object Get(GetStrmGuardItems request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var limit = request == null || request.Limit <= 0 ? 200 : Math.Min(request.Limit, 2000);
            var status = request == null ? null : request.Status;

            var records = runtime.State.GetAll();
            if (!string.IsNullOrWhiteSpace(status))
            {
                records = records
                    .Where(r => string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var payload = records
                .OrderByDescending(r => r.LastScanUtcTicks)
                .Take(limit)
                .Select(r => new
                {
                    path = r.Path,
                    target = r.Target,
                    status = r.Status,
                    size = r.Length,
                    scannedAt = GuardRules.ToLocalTime(r.LastScanUtcTicks),
                    probedAt = GuardRules.ToLocalTime(r.LastProbeUtcTicks),
                    scrapedAt = GuardRules.ToLocalTime(r.LastScrapeUtcTicks),
                    subtitledAt = GuardRules.ToLocalTime(r.LastSubtitleUtcTicks),
                    tmdbId = r.TmdbId,
                    error = r.LastError
                })
                .ToList();

            return new { total = records.Count, returned = payload.Count, items = payload };
        }

        public object Post(RunStrmGuardTask request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var key = request == null ? null : request.Task;
            if (string.IsNullOrWhiteSpace(key))
            {
                return new { ok = false, message = "缺少 task 参数（inventory/probe/scrape/subtitle）" };
            }

            switch (key.Trim().ToLowerInvariant())
            {
                case "inventory":
                    _taskManager.QueueScheduledTask<Tasks.StrmInventoryTask>();
                    return new { ok = true, started = "inventory" };
                case "probe":
                    _taskManager.QueueScheduledTask<Tasks.StrmProbeTask>();
                    return new { ok = true, started = "probe" };
                case "scrape":
                    _taskManager.QueueScheduledTask<Tasks.StrmScrapeTask>();
                    return new { ok = true, started = "scrape" };
                case "subtitle":
                    _taskManager.QueueScheduledTask<Tasks.StrmSubtitleTask>();
                    return new { ok = true, started = "subtitle" };
                case "mediainfo":
                    _taskManager.QueueScheduledTask<Tasks.StrmMediaInfoTask>();
                    return new { ok = true, started = "mediainfo" };
                case "poster":
                    _taskManager.QueueScheduledTask<Tasks.StrmPosterTask>();
                    return new { ok = true, started = "poster" };
                case "multiversion":
                    _taskManager.QueueScheduledTask<Tasks.StrmMultiVersionTask>();
                    return new { ok = true, started = "multiversion" };
                case "maintenance":
                    _taskManager.QueueScheduledTask<Tasks.StrmMaintenanceTask>();
                    return new { ok = true, started = "maintenance" };
                default:
                    return new { ok = false, message = "未知任务：" + key + "（inventory/probe/mediainfo/scrape/poster/subtitle/multiversion/maintenance）" };
            }
        }

        public object Get(GetStrmGuardServer request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var tuner = new ServerTuner(_configManager, _appPaths);
            var health = tuner.Inspect();

            return new
            {
                cpu = health.CpuCount,
                memory = new
                {
                    totalAvailableMb = health.TotalAvailableMb,
                    workingSetMb = health.WorkingSetMb,
                    managedHeapMb = health.ManagedHeapMb
                },
                storage = new
                {
                    libraryDbMb = health.LibraryDbBytes / 1024 / 1024,
                    cacheMb = health.CacheBytes / 1024 / 1024
                },
                items = health.Items.Select(i => new
                {
                    key = i.Key,
                    label = i.Label,
                    current = i.Current,
                    recommended = i.Recommended,
                    reason = i.Reason,
                    safeToApply = i.SafeToApply,
                    applyMode = i.ApplyMode
                }).ToList(),
                warnings = health.Warnings
            };
        }

        public object Post(ApplyStrmGuardServer request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var tuner = new ServerTuner(_configManager, _appPaths);
            var health = tuner.Inspect();
            var applied = tuner.ApplySafe(health);

            if (request != null && request.Vacuum)
            {
                tuner.ScheduleVacuumOnNextStart();
                applied.Add("VacuumDatabaseOnStartup=true（下次重启 Emby 时执行）");
            }

            _logger.Info("STRM Guard: 应用服务端建议 {0} 项", applied.Count);
            return new
            {
                ok = true,
                applied,
                message = applied.Count == 0 ? "当前配置已是最优，无需改动" : "已写入 Emby 配置并保存"
            };
        }

        public object Post(RunStrmGuardMaintenance request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var tuner = new ServerTuner(_configManager, _appPaths);
            var result = tuner.CollectGarbage();

            return new
            {
                ok = true,
                beforeMb = result[0],
                afterMb = result[1],
                freedMb = result[0] - result[1]
            };
        }

        /// <summary>
        /// 【已停用】原局域网播放代理入口。
        /// 0.1.14 起插件不再接管播放链路：播放地址始终是 strm 里的原始直链，
        /// 局域网代理只用于插件自己去刮削/取字幕的出站请求（见 OutboundProxy）。
        /// 这里保留路由只为让旧客户端拿到明确的 410，而不是 404 让人以为插件坏了。
        /// </summary>
        public object Get(ProxyPlayRequest request)
        {
            if (DenyNonAdmin(request)) { return null; }

            _logger.Warn("STRM Guard: 收到已停用的播放代理请求，返回 410（播放代理 0.1.14 起不再提供）");
            var response = request == null || request.Request == null ? null : request.Request.Response;
            if (response != null)
            {
                response.StatusCode = 410;
                response.ContentType = "text/plain; charset=utf-8";
            }

            return null;
        }

        private object Forbid(ProxyPlayRequest request, string reason)
        {
            _logger.Warn("STRM Guard: 代理请求被拒绝（{0}）", reason);
            var response = request.Request == null ? null : request.Request.Response;
            if (response != null)
            {
                response.StatusCode = 403;
                response.ContentType = "text/plain; charset=utf-8";
            }

            return null;
        }

        public object Post(CreateStrmGuardProxyLink request)
        {
            if (DenyNonAdmin(request)) { return null; }

            return new
            {
                ok = false,
                url = "",
                message = "播放代理已停用（0.1.14）。插件不再改写播放地址；局域网代理现在只用于刮削/字幕的出站请求，在「服务端 → 出站代理」里配置。"
            };
        }


        /// <summary>从请求地址推 base：http://host:port/StrmGuard/Proxy/Link → http://host:port</summary>
        private static string GuessBaseUrl(string absoluteUri)
        {
            try
            {
                var uri = new Uri(absoluteUri);
                return uri.Scheme + "://" + uri.Authority;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ─────────────── 媒体库范围 / 批量媒体库设置 ───────────────

        public object Get(GetStrmGuardLibraries request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var libraries = LibraryOptionsService.List(_libraryManager, cfg);

            return new
            {
                ok = true,
                scopeMode = LibraryScope.ParseIds(cfg).Length == 0 ? "all" : "selected",
                scope = LibraryScope.ParseIds(cfg),
                libraries
            };
        }

        /// <summary>
        /// 版本信息 + GitHub 最新 Release。只要开了出站代理就强制经代理（不看域名白名单），
        /// 免得为了查一次更新去改白名单；代理关着就直连，失败也只提示、不影响页面。
        /// </summary>
        public async Task<object> Get(GetStrmGuardVersion request)
        {
            if (DenyNonAdmin(request)) { return null; }

            const string repo = "https://github.com/tgszy/StrmGuard";
            const string latestApi = "https://api.github.com/repos/tgszy/StrmGuard/releases/latest";

            var asm = typeof(StrmGuardService).Assembly;
            var current = asm.GetName().Version == null ? "0.0.0.0" : asm.GetName().Version.ToString();

            string latest = null;
            var hasUpdate = false;
            var reachable = false;
            var proxied = false;
            string message;

            if (request != null && request.Local)
            {
                return new { ok = true, version = current, repo, latest, hasUpdate, checkedAt = "" };
            }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var options = new HttpRequestOptions
            {
                Url = latestApi,
                TimeoutMs = 15000,
                UserAgent = "STRM Guard v" + current,
                AcceptHeader = "application/vnd.github+json",
                EnableHttpCompression = true
            };
            options.RequestHeaders["Accept"] = "application/vnd.github+json";

            var status = 0;
            string body = null;
            string error = null;

            // 版本检查一律按「出站代理开关」走：不参与白名单判断。
            // 理由：白名单是给刮削源用的，用户没必要为了查一次更新去改名单。
            var versionCfg = Plugin.Settings;
            var forceProxy = versionCfg != null && versionCfg.OutboundProxyEnabled &&
                             !string.IsNullOrWhiteSpace(versionCfg.OutboundProxyUrl);

            try
            {
                var response = forceProxy
                    ? await OutboundProxy.SendAsync(options, "GET", CancellationToken.None).ConfigureAwait(false)
                    : await runtime.Governor.SendAsync(_httpClient, options, "GET", CancellationToken.None).ConfigureAwait(false);

                using (response)
                {
                    if (response != null)
                    {
                        status = (int)response.StatusCode;
                        if (response.Content != null)
                        {
                            using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                            {
                                body = await reader.ReadToEndAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            proxied = forceProxy;

            if (error == null && status == 200 && !string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    var root = JsonLite.Parse(body);
                    var tag = JsonLite.GetString(root, "tag_name");
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        latest = tag.Trim().TrimStart('v', 'V');
                        reachable = true;
                        hasUpdate = CompareVersion(latest, current) > 0;
                    }
                }
                catch
                {
                    // 解析失败就当作没查到，不弹错误
                }
            }

            // 仓库只打了 tag、没发 Release 时 /releases/latest 会 404，退回 tags 列表取第一个
            if (!reachable && error == null && (status == 404 || status == 403))
            {
                var tagsOptions = new HttpRequestOptions
                {
                    Url = "https://api.github.com/repos/tgszy/StrmGuard/tags?per_page=5",
                    TimeoutMs = 15000,
                    UserAgent = "STRM Guard v" + current,
                    AcceptHeader = "application/vnd.github+json",
                    EnableHttpCompression = true
                };
                tagsOptions.RequestHeaders["Accept"] = "application/vnd.github+json";

                try
                {
                    var tagsResponse = forceProxy
                        ? await OutboundProxy.SendAsync(tagsOptions, "GET", CancellationToken.None).ConfigureAwait(false)
                        : await runtime.Governor.SendAsync(_httpClient, tagsOptions, "GET", CancellationToken.None).ConfigureAwait(false);

                    using (tagsResponse)
                    {
                        if (tagsResponse != null)
                        {
                            status = (int)tagsResponse.StatusCode;
                            if (tagsResponse.Content != null)
                            {
                                using (var reader = new StreamReader(tagsResponse.Content, Encoding.UTF8))
                                {
                                    var tagsBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                                    var list = JsonLite.AsArray(JsonLite.Parse(tagsBody));
                                    if (list != null && list.Count > 0)
                                    {
                                        var tag = JsonLite.GetString(list[0], "name");
                                        if (!string.IsNullOrWhiteSpace(tag))
                                        {
                                            latest = tag.Trim().TrimStart('v', 'V');
                                            reachable = true;
                                            hasUpdate = CompareVersion(latest, current) > 0;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }

            if (reachable)
            {
                message = hasUpdate
                    ? "有新版本 " + latest + "（当前 " + current + "）"
                    : "已是最新版本（当前 " + current + "）";
            }
            else if (error != null)
            {
                message = "查不到最新版本：" + error + "｜确认「出站代理」地址与开关（版本检查只走代理，不看域名白名单）";
            }
            else
            {
                message = "查不到最新版本：GitHub 返回 HTTP " + status + "｜确认「出站代理」地址与开关（版本检查只走代理，不看域名白名单）";
            }

            _logger.Info("STRM Guard: 版本检查 当前 {0} 最新 {1}（{2}）", current, latest ?? "-", message);

            return new
            {
                ok = reachable,
                version = current,
                repo,
                latest,
                hasUpdate,
                proxied,
                status,
                message,
                checkedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
        }

        private static int CompareVersion(string a, string b)
        {
            var pa = (a ?? "").Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            var pb = (b ?? "").Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);

            for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                var x = i < pa.Length && int.TryParse(pa[i], out var xi) ? xi : 0;
                var y = i < pb.Length && int.TryParse(pb[i], out var yi) ? yi : 0;
                if (x != y)
                {
                    return x > y ? 1 : -1;
                }
            }

            return 0;
        }

        /// <summary>
        /// 测出站代理：按当前（或传入的）代理地址请求一次目标站。
        /// 返回「经代理 / 直连」「HTTP 状态」「耗时」——HTTP 4xx 也算链路通，只有连接失败才是不可用。
        /// </summary>
        /// <summary>代理作用范围：仅查看（不触发补丁）。</summary>
        public object Get(GetStrmGuardProviderProxy request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            return new
            {
                server = new
                {
                    enabled = cfg.OutboundProxyEnabled,
                    url = cfg.OutboundProxyUrl,
                    mode = string.IsNullOrWhiteSpace(cfg.OutboundProxyMode) ? "all" : cfg.OutboundProxyMode,
                    hosts = cfg.OutboundProxyHosts
                },
                patch = ProviderProxy.Snapshot(),
                scope = "Emby 服务器进程内所有对公网的 HTTP(S) 出站请求（插件刮削/字幕/补图 + 内置 TMDB 等元数据获取器），内网与环回永远直连；与播放链路无关"
            };
        }

        /// <summary>把代理作用范围应用到内置元数据获取器（给元数据获取器实例套一层代理装饰器）。</summary>
        public object Post(ApplyStrmGuardProviderProxy request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            ProviderProxy.Apply(_appHost, _providerManager, _logger, "manual");

            return new
            {
                ok = ProviderProxy.PatchedCount > 0,
                patch = ProviderProxy.Snapshot()
            };
        }

        public async Task<object> Post(TestStrmGuardProxy request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var url = request == null ? "" : (request.Url ?? "").Trim();
            var forced = request == null ? "" : (request.ProxyUrl ?? "").Trim();

            if (url.Length == 0)
            {
                url = "https://api.themoviedb.org/3/configuration";
            }

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }

            var rawProxy = string.IsNullOrWhiteSpace(forced) ? (cfg.OutboundProxyUrl ?? "").Trim() : forced;
            var direct = string.Equals(rawProxy, "direct", StringComparison.OrdinalIgnoreCase);

            // 0.1.29：先规范化。用户手填「192.168.0.111:20171」少了 http:// 时，
            // 老版本 new Uri() 会抛 "Invalid URI: The URI scheme is not valid."，
            // 界面显示「不可用」，看着像代理坏了，其实只是少了个前缀。
            var proxyError = "";
            var proxyUrl = "";
            if (!direct)
            {
                proxyUrl = OutboundProxy.Normalize(rawProxy, out proxyError);
            }

            if (!direct && proxyUrl == null)
            {
                return new
                {
                    ok = false,
                    available = false,
                    url,
                    proxyUrl = rawProxy,
                    proxied = false,
                    status = 0,
                    elapsedMs = 0,
                    message = "不可用：" + proxyError
                };
            }

            if (!direct && string.IsNullOrWhiteSpace(proxyUrl))
            {
                return new
                {
                    ok = false,
                    available = false,
                    url,
                    proxyUrl = "",
                    proxied = false,
                    status = 0,
                    elapsedMs = 0,
                    message = "不可用：还没填代理地址（形如 http://192.168.0.111:20171）"
                };
            }

            // 这里的语义是「就测这个代理」，所以不走白名单判断：
            // 指定的地址能通才说明代理本身没问题；白名单配错属于另一码事（首页说明里写了）。
            var proxied = !direct;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var status = 0;
            string error = null;

            try
            {
                var client = OutboundProxy.GetClient(direct ? "" : proxyUrl);
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", "STRM Guard Proxy Test");
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");

                    using (var timeoutCts = new CancellationTokenSource(15000))
                    using (var response = await client.SendAsync(req, timeoutCts.Token).ConfigureAwait(false))
                    {
                        if (response != null)
                        {
                            status = (int)response.StatusCode;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            watch.Stop();
            var elapsed = watch.ElapsedMilliseconds;

            var via = direct ? "强制直连" : "经代理 " + proxyUrl;

            string message;
            var ok = false;

            if (error != null)
            {
                message = "不可用：" + via + "，连接失败 - " + error;
            }
            else if (status == 0)
            {
                message = "不可用：" + via + "，没有拿到 HTTP 响应";
            }
            else
            {
                ok = true;
                message = (status >= 200 && status < 400 ? "可用：" : "链路可达（站点返回 " + status + "）：") +
                          via + "，" + elapsed + " ms";
            }

            _logger.Info("STRM Guard: 代理测试 {0} → {1}（{2}）", url, status, message);

            return new
            {
                ok,
                available = ok,
                url,
                proxyUrl,
                proxied,
                status,
                elapsedMs = elapsed,
                message
            };
        }

        public object Post(SetStrmGuardLibraryScope request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var ids = (request == null ? null : request.Ids) ?? "";

            // 归一成「分号分隔的去重列表」，同时校验 id 是否真实存在
            var wanted = ids.Split(new[] { ',', ';', '|', ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var known = new HashSet<string>(
                LibraryScope.SafeFolders(_libraryManager).Select(LibraryScope.IdOf).Where(i => i != null),
                StringComparer.OrdinalIgnoreCase);

            var unknown = wanted.Where(i => !known.Contains(i)).ToList();
            var valid = wanted.Where(i => known.Contains(i)).ToList();

            cfg.LibraryScopeIds = string.Join(";", valid);

            if (Plugin.Instance != null)
            {
                Plugin.Instance.SaveConfiguration();
            }

            _logger.Info("STRM Guard: 媒体库范围设为 {0} 个库（{1}）", valid.Count,
                valid.Count == 0 ? "全部" : string.Join(";", valid));

            return new
            {
                ok = unknown.Count == 0,
                scope = valid,
                mode = valid.Count == 0 ? "all" : "selected",
                rejected = unknown,
                message = unknown.Count == 0
                    ? (valid.Count == 0 ? "已改为处理全部媒体库" : "已保存 " + valid.Count + " 个库")
                    : "有 " + unknown.Count + " 个 id 在本机找不到，已忽略"
            };
        }

        /// <summary>
        /// 测 OpenSubtitles Api-Key。用 /infos/user：200 = key 有效（还能看到当天剩余下载数），401 = key 无效。
        /// 请求走 Governor，所以会套用「服务端 → 出站代理」的域名白名单。
        /// </summary>
        public async Task<object> Post(TestStrmGuardOpenSub request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var key = request != null && !string.IsNullOrWhiteSpace(request.ApiKey)
                ? request.ApiKey.Trim()
                : (cfg.OpenSubtitlesApiKey ?? "").Trim();

            if (string.IsNullOrWhiteSpace(key))
            {
                return new
                {
                    ok = false,
                    available = false,
                    message = "不可用：还没有 Api-Key。登录 opensubtitles.com → API Consumers（/en/consumers）→ NEW CONSUMER 生成后填进来"
                };
            }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var options = new HttpRequestOptions
            {
                Url = "https://api.opensubtitles.com/api/v1/infos/user",
                TimeoutMs = 20000,
                UserAgent = "STRM Guard v0.1.15",
                AcceptHeader = "application/json",
                EnableHttpCompression = true
            };
            options.RequestHeaders["Api-Key"] = key;
            options.RequestHeaders["Accept"] = "application/json";

            string body = null;
            var status = 0;
            string error = null;

            try
            {
                using (var response = await runtime.Governor
                    .SendAsync(_httpClient, options, "GET", CancellationToken.None).ConfigureAwait(false))
                {
                    if (response != null)
                    {
                        status = (int)response.StatusCode;
                        if (response.Content != null)
                        {
                            using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                            {
                                body = await reader.ReadToEndAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error != null)
            {
                _logger.Warn("STRM Guard: OpenSubtitles 探测失败 - {0}", error);
                return new { ok = false, available = false, status, message = "不可用：请求失败 - " + error };
            }

            var proxied = Proxy.OutboundProxy.ShouldProxy(options.Url);

            if (status == 200)
            {
                var detail = ParseInfoUser(body);
                _logger.Info("STRM Guard: OpenSubtitles Api-Key 可用（剩余下载 {0}）", detail);
                return new
                {
                    ok = true,
                    available = true,
                    status,
                    proxied,
                    message = "可用：" + detail
                };
            }

            var snippet = string.IsNullOrWhiteSpace(body)
                ? ""
                : body.Length > 180 ? body.Substring(0, 180) + "…" : body;

            var hint = status == 401
                ? "Api-Key 无效或已被删除"
                : status == 403
                    ? "被拒绝：多半没登录或配额用尽"
                    : status == 406
                        ? "缺少合法 User-Agent（插件已自带，检查是否被中间层改写）"
                        : "HTTP " + status;

            _logger.Warn("STRM Guard: OpenSubtitles Api-Key 不可用 - {0} {1}", hint, snippet);
            return new
            {
                ok = false,
                available = false,
                status,
                proxied,
                message = "不可用：" + hint + (snippet.Length == 0 ? "" : "｜返回：" + snippet)
            };
        }

        private static string ParseInfoUser(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return "返回空内容（key 有效但没有资料）";
            }

            try
            {
                var data = JsonLite.GetObject(body, "data");
                if (data == null)
                {
                    return "Api-Key 有效";
                }

                var parts = new List<string>();
                var uid = JsonLite.GetInt(data, "user_id");
                var level = JsonLite.GetString(data, "level");
                var remaining = JsonLite.GetInt(data, "remaining_downloads");
                var allowed = JsonLite.GetInt(data, "allowed_downloads");

                if (uid.HasValue)
                {
                    parts.Add("用户 " + uid.Value);
                }

                if (!string.IsNullOrWhiteSpace(level))
                {
                    parts.Add("等级 " + level);
                }

                if (remaining.HasValue)
                {
                    parts.Add("今日剩余 " + remaining.Value + " 条");
                }
                else if (allowed.HasValue)
                {
                    parts.Add("今日配额 " + allowed.Value + " 条");
                }

                return parts.Count == 0 ? "Api-Key 有效" : string.Join("，", parts);
            }
            catch
            {
                return "Api-Key 有效（返回内容无法解析）";
            }
        }

        /// <summary>
        /// 拼音排序的目标条目：治理范围内的电影 + 剧集（Series 这一层，不含集）。
        /// </summary>
        private List<BaseItem> GetSortTargets()
        {
            var cfg = Plugin.Settings;
            var scopePaths = LibraryScope.ResolveScopePaths(cfg, _libraryManager);

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Series" },
                Recursive = true
            });

            if (items == null)
            {
                return new List<BaseItem>();
            }

            return items
                .Where(i => i != null && (scopePaths.Length == 0 || LibraryScope.InScope(i.Path, scopePaths)))
                .ToList();
        }

        public object Get(PreviewStrmGuardSortName request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            if (!cfg.EnablePinyinSort)
            {
                return new
                {
                    ok = false,
                    total = 0,
                    pending = 0,
                    keptCustom = 0,
                    noLetter = 0,
                    sample = new List<object>(),
                    message = "拼音首字母排序未启用：去「实验性功能」页打开开关、保存后再试"
                };
            }

            var rows = new List<object>();
            var total = 0;
            var pending = 0;
            var kept = 0;
            var noLetter = 0;

            foreach (var item in GetSortTargets())
            {
                total++;

                var target = PinyinSort.BuildSortName(item.Name);
                if (target == null)
                {
                    noLetter++;
                    continue;
                }

                var current = item.SortName ?? string.Empty;

                // Emby 建条目时会把 SortName 填成 Name，所以「等于原名」视为没定制过、可以改；
                // 只有真被你手工改过（既不等于原名、也不是拼音格式）才按开关保护。
                var untouched = string.IsNullOrWhiteSpace(current) ||
                                string.Equals(current, item.Name, StringComparison.Ordinal);

                if (!untouched && string.Equals(current, target, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!untouched && !cfg.PinyinSortOverwrite)
                {
                    kept++;
                    continue;
                }

                pending++;
                if (rows.Count < 40)
                {
                    rows.Add(new { name = item.Name, current, target });
                }
            }

            return new
            {
                ok = true,
                total,
                pending,
                keptCustom = kept,
                noLetter,
                overwrite = cfg.PinyinSortOverwrite,
                sample = rows,
                message = pending == 0
                    ? "没有需要改的条目（都已符合，或都被「覆盖已有排序」开关挡住）"
                    : "将改写 " + pending + " 条；被保留的自定义排序 " + kept + " 条"
            };
        }

        public object Post(ApplyStrmGuardSortName request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            if (!cfg.EnablePinyinSort)
            {
                return new
                {
                    ok = false,
                    changed = 0,
                    keptCustom = 0,
                    failed = 0,
                    sample = new List<string>(),
                    message = "拼音首字母排序未启用：去「实验性功能」页打开开关、保存后再试"
                };
            }

            var changed = 0;
            var kept = 0;
            var failed = 0;
            var sample = new List<string>();

            foreach (var item in GetSortTargets())
            {
                var target = PinyinSort.BuildSortName(item.Name);
                if (target == null)
                {
                    continue;
                }

                var current = item.SortName ?? string.Empty;

                // Emby 建条目时会把 SortName 填成 Name，所以「等于原名」视为没定制过、可以改；
                // 只有真被你手工改过（既不等于原名、也不是拼音格式）才按开关保护。
                var untouched = string.IsNullOrWhiteSpace(current) ||
                                string.Equals(current, item.Name, StringComparison.Ordinal);

                if (!untouched && string.Equals(current, target, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!untouched && !cfg.PinyinSortOverwrite)
                {
                    kept++;
                    continue;
                }

                try
                {
                    item.SortName = target;
                    item.UpdateToRepository(ItemUpdateType.MetadataEdit);
                    changed++;
                    if (sample.Count < 10)
                    {
                        sample.Add(item.Name + " → " + target);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.Debug("STRM Guard: 写 SortName 失败 {0} - {1}", item.Name, ex.Message);
                }
            }

            _logger.Info("STRM Guard: 拼音排序完成，改写 {0} 条，保留自定义 {1} 条，失败 {2} 条", changed, kept, failed);

            return new
            {
                ok = failed == 0,
                changed,
                keptCustom = kept,
                failed,
                sample,
                message = "已改写 " + changed + " 条 SortName（客户端刷新后按拼音排序）"
            };
        }

        public async Task<object> Get(TestStrmGuardDouban request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var query = request == null ? null : request.Query;
            if (string.IsNullOrWhiteSpace(query))
            {
                return new { ok = false, message = "带上 ?Query=片名 再试，例如 ?Query=沙丘" };
            }

            var cfg = Plugin.Settings;
            if (!cfg.EnableDouban)
            {
                return new { ok = false, message = "豆瓣没启用：先去「刮削源管理」把豆瓣打开" };
            }

            var client = new Scrape.DoubanClient(_httpClient, _jsonSerializer, _logger);
            var kind = request.Kind == null ? "movie" : request.Kind;

            try
            {
                var candidates = await client.SearchAsync(query, System.Threading.CancellationToken.None, kind).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(client.LastError))
                {
                    return new { ok = false, stage = "search", error = client.LastError, message = "豆瓣搜索失败（多为限流/风控，稍后再试）" };
                }

                var list = (candidates ?? new List<Scrape.DoubanSuggestItem>())
                    .Take(5)
                    .Select(c => new { id = c.id, title = c.title, year = c.year, image = c.img })
                    .ToList();

                if (list.Count == 0)
                {
                    return new { ok = true, stage = "search", candidates = list, message = "豆瓣确实没搜到（可以换原名/英文名再试）" };
                }

                var first = candidates[0];
                var subject = await client.GetSubjectAsync(first.id, System.Threading.CancellationToken.None, kind).ConfigureAwait(false);

                return new
                {
                    ok = subject != null,
                    stage = "detail",
                    candidates = list,
                    detail = subject == null
                        ? null
                        : new
                        {
                            id = subject.Id,
                            title = subject.Title,
                            year = subject.Year,
                            rating = subject.Rating,
                            votes = subject.Votes,
                            hasOverview = !string.IsNullOrWhiteSpace(subject.Overview),
                            overview = subject.Overview,
                            poster = subject.PosterUrl
                        },
                    error = client.LastError,
                    message = subject != null ? "豆瓣可用：搜索与详情都拿到了" : "搜索能通、详情没拿到（豆瓣改版或限流）"
                };
            }
            catch (Exception ex)
            {
                return new { ok = false, stage = "request", error = ex.GetType().Name + ": " + ex.Message, message = "请求豆瓣异常（403 多半是限流，等几分钟再试）" };
            }
        }

        /// <summary>
        /// 把「库 id 列表」翻译成路径列表；空 = 用首页治理范围。
        /// 缺集查询和补充元数据都走这里，保证两边选中的库一致。
        /// </summary>
        private string[] MissingScopePaths(string libraryIds)
        {
            var ids = (libraryIds ?? string.Empty)
                .Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ids.Count == 0)
            {
                return LibraryScope.ResolveScopePaths(Plugin.Settings, _libraryManager);
            }

            var paths = new List<string>();
            foreach (var folder in LibraryScope.SafeFolders(_libraryManager))
            {
                var id = LibraryScope.IdOf(folder);
                if (id == null || !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (folder.Locations != null)
                {
                    paths.AddRange(folder.Locations.Where(l => !string.IsNullOrWhiteSpace(l)));
                }
            }

            return paths.ToArray();
        }

        public object Get(GetStrmGuardMissingEpisodes request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var scopePaths = MissingScopePaths(request == null ? null : request.LibraryIds);

            var seriesQuery = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Series" },
                Recursive = true
            });

            var inScope = (seriesQuery == null ? new List<BaseItem>() : seriesQuery.ToList())
                .Where(s => s != null && (scopePaths.Length == 0 || LibraryScope.InScope(s.Path, scopePaths)))
                .ToList();

            if (inScope.Count == 0)
            {
                return new
                {
                    ok = true,
                    series = 0,
                    withMissing = 0,
                    totalMissing = 0,
                    rows = new List<object>(),
                    message = "范围内没有剧集条目"
                };
            }

            // 0.1.28：一次查询拿到范围内所有分集，再按剧集分组。
            // 旧版是「每部剧查一次」（N+1），几百部剧时这个同步接口要跑几十秒，容易被客户端超时掐断。
            var bySeries = new Dictionary<long, List<BaseItem>>();
            try
            {
                var allEpisodes = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Episode" },
                    Recursive = true,
                    ParentIds = inScope.Select(s => s.InternalId).ToArray()
                });

                if (allEpisodes != null)
                {
                    foreach (var ep in allEpisodes)
                    {
                        if (ep == null)
                        {
                            continue;
                        }

                        var key = SeriesKeyOf(ep);
                        if (key == 0)
                        {
                            continue;
                        }

                        List<BaseItem> bucket;
                        if (!bySeries.TryGetValue(key, out bucket))
                        {
                            bucket = new List<BaseItem>();
                            bySeries[key] = bucket;
                        }

                        bucket.Add(ep);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: 读取分集失败 - {0}", ex.Message);
            }

            var rows = new List<KeyValuePair<int, object>>();
            var totalMissing = 0;

            foreach (var series in inScope)
            {
                List<BaseItem> episodes;
                if (!bySeries.TryGetValue(series.InternalId, out episodes) || episodes.Count == 0)
                {
                    continue;
                }

                var gaps = new List<string>();
                var gapCount = 0;

                foreach (var group in episodes.GroupBy(e => e.ParentIndexNumber ?? 0).OrderBy(g => g.Key))
                {
                    var numbers = group.Select(e => e.IndexNumber ?? 0).Where(n => n > 0).Distinct().OrderBy(n => n).ToList();
                    if (numbers.Count == 0)
                    {
                        continue;
                    }

                    // 只算「已入库最小集号 ~ 最大集号」之间的空洞。
                    // 旧版从第 1 集开始数，第二季从第 12 集起步的番会被判成「缺 1-11 集」。
                    var first = numbers[0];
                    var last = numbers[numbers.Count - 1];
                    if (last - first + 1 <= numbers.Count)
                    {
                        continue;
                    }

                    var have = new HashSet<int>(numbers);
                    var missing = Enumerable.Range(first, last - first + 1).Where(n => !have.Contains(n)).ToList();
                    if (missing.Count == 0)
                    {
                        continue;
                    }

                    gapCount += missing.Count;
                    var preview = string.Join(",", missing.Take(12)) + (missing.Count > 12 ? "…" : string.Empty);
                    gaps.Add("第" + group.Key + "季 " + first + "-" + last + " 之间缺 " + preview);
                }

                if (gapCount == 0)
                {
                    continue;
                }

                totalMissing += gapCount;
                rows.Add(new KeyValuePair<int, object>(gapCount, new
                {
                    id = series.Id.ToString("N"),
                    name = series.Name,
                    path = series.Path ?? "",
                    episodes = episodes.Count,
                    missingCount = gapCount,
                    detail = string.Join("；", gaps)
                }));
            }

            var ordered = rows.OrderByDescending(r => r.Key).Take(200).Select(r => r.Value).ToList();

            return new
            {
                ok = true,
                series = inScope.Count,
                withMissing = rows.Count,
                totalMissing,
                rows = ordered,
                message = rows.Count == 0
                    ? "范围内没有发现集号断档"
                    : rows.Count + " 部剧存在集号断档，共缺 " + totalMissing +
                      " 集（只统计已入库最小集号到最大集号之间的空档）"
            };
        }

        /// <summary>分集 → 所属剧集的内部 id。优先 Episode.SeriesId，取不到再从父级往上找 Series。</summary>
        private static long SeriesKeyOf(BaseItem episode)
        {
            var tv = episode as MediaBrowser.Controller.Entities.TV.Episode;
            if (tv != null && tv.SeriesId != 0)
            {
                return tv.SeriesId;
            }

            try
            {
                var parent = episode.GetParent();
                while (parent != null)
                {
                    if (string.Equals(parent.GetType().Name, "Series", StringComparison.OrdinalIgnoreCase))
                    {
                        return parent.InternalId;
                    }

                    parent = parent.GetParent();
                }
            }
            catch (Exception)
            {
                // 目录层级残缺时找不到剧集，按「归不上」处理
            }

            return 0;
        }

        public object Post(FillStrmGuardMissingEpisodes request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var scopePaths = MissingScopePaths(request == null ? null : request.LibraryIds);
            var runtime = StrmGuardRuntime.Current;
            var state = runtime.State;

            var seriesQuery = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Series" },
                Recursive = true
            });

            // 前端勾了具体几部剧时，只处理这几部（不再动范围里的其他剧）
            var picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request != null && !string.IsNullOrWhiteSpace(request.SeriesIds))
            {
                foreach (var one in request.SeriesIds.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    picked.Add(one.Trim().Replace("-", string.Empty));
                }
            }

            var inScope = seriesQuery == null
                ? new List<BaseItem>()
                : seriesQuery.Where(x => x != null &&
                        (scopePaths.Length == 0 || LibraryScope.InScope(x.Path, scopePaths)) &&
                        (picked.Count == 0 || picked.Contains(x.Id.ToString("N"))))
                    .ToList();

            var touched = new List<string>();
            var removed = 0;

            foreach (var series in inScope)
            {
                var prefix = series.Path ?? string.Empty;
                if (prefix.Length == 0)
                {
                    continue;
                }

                // 只清这一部剧自己的刮削标记，别的库不受影响
                var victims = state.GetAll()
                    .Where(r => r != null && r.Path != null &&
                                r.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(r => r.Path)
                    .ToList();

                if (victims.Count == 0)
                {
                    continue;
                }

                foreach (var path in victims)
                {
                    state.Remove(path);
                    removed++;
                }

                touched.Add(series.Name);
            }

            if (removed > 0)
            {
                state.Save();
            }

            // 立刻跑一次增量入库：网盘那边新补的 strm 会被收录，随后刮削任务再把元数据补上
            _taskManager.QueueScheduledTask<Tasks.StrmInventoryTask>();

            _logger.Info("STRM Guard: 缺集补充元数据——重置 {0} 部剧 / {1} 条状态记录，已投递增量入库", touched.Count, removed);

            return new
            {
                ok = true,
                series = touched.Count,
                removedRecords = removed,
                queued = "inventory",
                sample = touched.Take(10).ToList(),
                message = touched.Count == 0
                    ? "没有可补的剧（范围内没扫到缺集，或这些剧本来就没有刮削记录）"
                    : "已重置 " + touched.Count + " 部剧的刮削标记（" + removed +
                      " 条），并投递了一次增量入库；入库完成后刮削任务会自动补元数据"
            };
        }

        public object Get(GetStrmGuardFetchers request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var type = LibraryOptionsService.EmbyTypeOf(request == null ? null : request.Type);
            if (type == null)
            {
                return new { ok = false, message = "Type 只能是 Movie / Series（或 movies / tvshows）" };
            }

            string sample;
            var fetchers = LibraryOptionsService.ReadFetchers(_libraryManager, type, out sample);
            var available = LibraryOptionsService.AllFetcherNames(_appHost);
            var imageAvailable = LibraryOptionsService.AllImageFetcherNames(_appHost);

            return new
            {
                ok = true,
                type,
                sampleLibrary = sample,
                fetchers,
                available,
                imageAvailable,
                order = fetchers,
                message = fetchers.Length == 0
                    ? ("没读到已启用的元数据获取器；这台 Emby 上可用的有 " + available.Count + " 个，勾选后保存即可启用")
                    : "样本库：" + sample
            };
        }

        public object Post(SetStrmGuardFetcherOrder request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var type = LibraryOptionsService.EmbyTypeOf(request == null ? null : request.Type);
            if (type == null)
            {
                return new { ok = false, message = "Type 只能是 Movie / Series（或 movies / tvshows）" };
            }

            var order = (request.Order ?? "")
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();

            if (order.Length == 0)
            {
                return new { ok = false, message = "Order 为空，没有要写的顺序" };
            }

            var ids = LibraryScope.ParseIds(Plugin.Settings).ToList();
            var errors = new List<string>();
            var known = LibraryOptionsService.AllFetcherNames(_appHost);
            var imageNames = LibraryOptionsService.AllImageFetcherNames(_appHost);
            var changes = LibraryOptionsService.ApplyFetcherOrder(_libraryManager, ids, type, order, known, errors, imageNames);

            foreach (var c in changes) { _logger.Info("STRM Guard: 元数据获取器排序 - {0}", c); }
            foreach (var e in errors) { _logger.Warn("STRM Guard: 元数据获取器排序失败 - {0}", e); }

            return new
            {
                ok = errors.Count == 0,
                type,
                order,
                changed = changes,
                errors,
                message = changes.Count == 0
                    ? ("没有可写的库（该类型在治理范围内没有可写库）" + (errors.Count == 0 ? "" : "；失败 " + errors.Count + " 条"))
                    : "已重排 " + changes.Count + " 个库的 " + type + " 元数据获取器"
            };
        }

        /// <summary>电影 / 电视剧分开开关「同库内按元数据合并多版本」。</summary>
        public object Post(ApplyStrmGuardMultiVersion request)
        {
            if (DenyNonAdmin(request)) { return null; }

            if (request == null || (!request.Movies.HasValue && !request.Tv.HasValue))
            {
                return new { ok = false, message = "Movie / Tv 至少给一个值" };
            }

            var ids = LibraryScope.ParseIds(Plugin.Settings).ToList();
            var folders = LibraryScope.SafeFolders(_libraryManager)
                .Where(f => ids.Count == 0 || ids.Contains(LibraryScope.IdOf(f) ?? "", StringComparer.OrdinalIgnoreCase))
                .ToList();

            var changes = new List<string>();
            var errors = new List<string>();
            var touchedNames = new List<string>();

            if (request.Movies.HasValue)
            {
                var movieIds = folders.Where(f => LibraryOptionsService.EmbyTypeOf(f.CollectionType) == "Movie")
                    .Select(LibraryScope.IdOf).ToList();
                touchedNames.AddRange(folders.Where(f => LibraryOptionsService.EmbyTypeOf(f.CollectionType) == "Movie")
                    .Select(f => f.Name));
                changes.AddRange(LibraryOptionsService.Apply(_libraryManager, movieIds,
                    new LibraryPatch { MultiVersionByMetadata = request.Movies.Value }, errors));
            }

            if (request.Tv.HasValue)
            {
                var tvIds = folders.Where(f => LibraryOptionsService.EmbyTypeOf(f.CollectionType) == "Series")
                    .Select(LibraryScope.IdOf).ToList();
                touchedNames.AddRange(folders.Where(f => LibraryOptionsService.EmbyTypeOf(f.CollectionType) == "Series")
                    .Select(f => f.Name));
                changes.AddRange(LibraryOptionsService.Apply(_libraryManager, tvIds,
                    new LibraryPatch { MultiVersionByMetadata = request.Tv.Value }, errors));
            }

            foreach (var c in changes) { _logger.Info("STRM Guard: 多版本合并 - {0}", c); }
            foreach (var e in errors) { _logger.Warn("STRM Guard: 多版本合并失败 - {0}", e); }

            return new
            {
                ok = errors.Count == 0,
                changed = changes,
                errors,
                targets = touchedNames,
                message = changes.Count == 0
                    ? (touchedNames.Count == 0 ? "治理范围内没有电影/剧集库" : "范围内的电影/剧集库本来就是所选值")
                    : "已写入 " + changes.Count + " 处"
            };
        }

        // ───────────── API Key 账号池（0.1.19）─────────────

        /// <summary>四个源各有多少把 key、每把用过几次、有没有在冷却。key 只露头尾 4 位。</summary>
        public object Get(GetStrmGuardKeyPool request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var sources = new List<object>
            {
                PoolView(ApiKeyPool.TmdbSource, "TMDB", cfg.TmdbKeyPoolEnabled, cfg.TmdbApiKey, cfg.TmdbApiKeys),
                PoolView(ApiKeyPool.OpenSubtitlesSource, "OpenSubtitles", cfg.OpenSubtitlesKeyPoolEnabled,
                    cfg.OpenSubtitlesApiKey, cfg.OpenSubtitlesApiKeys),
                PoolView(ApiKeyPool.FanartSource, "Fanart.tv", cfg.FanartKeyPoolEnabled, cfg.FanartApiKey, cfg.FanartApiKeys),
                PoolView(ApiKeyPool.OmdbSource, "OMDb", cfg.OmdbKeyPoolEnabled, cfg.OmdbApiKey, cfg.OmdbApiKeys)
            };

            return new { ok = true, sources };
        }

        private object PoolView(string source, string label, bool enabled, string primary, string extras)
        {
            var keys = ApiKeyPool.Snapshot(source, enabled, primary, extras);
            return new
            {
                source,
                label,
                enabled,
                count = keys.Count,
                ready = keys.Count(k => k.CooldownRemainingSeconds == 0),
                keys
            };
        }

        /// <summary>
        /// 逐把打一次最轻的请求，直接告诉用户「可用 / 不可用 + HTTP 状态」。
        /// 测出来的失败会写回账号池（进冷却），所以测试结果和任务里的实际轮询行为一致。
        /// </summary>
        public async Task<object> Post(TestStrmGuardKeyPool request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var cfg = Plugin.Settings;
            var source = NormalizePoolSource(request == null ? null : request.Source);
            if (source == null)
            {
                return new { ok = false, message = "Source 只能是 tmdb / opensubtitles / fanart / omdb" };
            }

            bool enabled;
            string primary;
            string extras;
            PoolArgs(cfg, source, out enabled, out primary, out extras);

            // 前端会把输入框里的值传过来，所以「刚填完还没保存」也能先测
            if (request.Primary != null)
            {
                primary = request.Primary;
            }

            if (request.Extras != null)
            {
                extras = request.Extras;
            }

            if (request.Enabled)
            {
                enabled = true;
            }

            var keys = ApiKeyPool.Effective(enabled, primary, extras);
            if (keys.Length == 0)
            {
                return new
                {
                    ok = false,
                    source,
                    message = enabled
                        ? "这个源还没有任何 key：主 key 和备用 key 都空着"
                        : "这个源还没填主 key"
                };
            }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var results = new List<object>();
            var okCount = 0;

            // 演练「点测试这一刻」接下来的轮询顺序（只读，不改指针）——放在探测之前，
            // 才能看到还没被冷却前的真实顺序；探测之后顺序会变（坏的被踢出）。
            var rotation = ApiKeyPool.Peek(source, enabled, primary, extras, Math.Min(4, Math.Max(2, keys.Length * 2)))
                .Select(ApiKeyPool.Mask).ToList();

            foreach (var key in keys)
            {
                var probe = await ProbePoolKeyAsync(source, key, runtime, CancellationToken.None).ConfigureAwait(false);

                if (probe.Status > 0)
                {
                    ApiKeyPool.Report(source, key, probe.Status, probe.Ok ? "" : probe.Message);
                }

                if (probe.Ok)
                {
                    okCount++;
                }

                results.Add(new
                {
                    index = results.Count,
                    primary = results.Count == 0,
                    masked = ApiKeyPool.Mask(key),
                    ok = probe.Ok,
                    status = probe.Status,
                    message = probe.Message
                });
            }

            _logger.Info("STRM Guard: 账号池自检 {0} - {1}/{2} 可用", source, okCount, keys.Length);

            var summary = okCount == keys.Length
                ? keys.Length + " 把 key 全部可用"
                : "可用 " + okCount + " / " + keys.Length +
                  (okCount == 0 ? "（全挂了，先修 key 再开账号池）" : "（不可用的会自动跳过）");

            if (rotation.Count > 0)
            {
                summary += "；点测试时的轮询顺序：" + string.Join(" → ", rotation);
            }
            else
            {
                summary += "；当前所有 key 都在冷却，下一轮会退化成主 key 硬扛";
            }

            return new
            {
                ok = okCount > 0,
                source,
                enabled,
                total = keys.Length,
                available = okCount,
                proxied = Proxy.OutboundProxy.ShouldProxy(PoolProbeUrl(source, "x")),
                rotation,
                results,
                message = summary
            };
        }

        private static string NormalizePoolSource(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var s = raw.Trim().ToLowerInvariant();
            if (s == "tmdb" || s == "themoviedb")
            {
                return ApiKeyPool.TmdbSource;
            }

            if (s == "opensubtitles" || s == "opensub" || s == "subtitle")
            {
                return ApiKeyPool.OpenSubtitlesSource;
            }

            if (s == "fanart" || s == "fanart.tv")
            {
                return ApiKeyPool.FanartSource;
            }

            if (s == "omdb")
            {
                return ApiKeyPool.OmdbSource;
            }

            return null;
        }

        private static void PoolArgs(PluginConfiguration cfg, string source, out bool enabled, out string primary, out string extras)
        {
            if (source == ApiKeyPool.TmdbSource)
            {
                enabled = cfg.TmdbKeyPoolEnabled;
                primary = cfg.TmdbApiKey;
                extras = cfg.TmdbApiKeys;
                return;
            }

            if (source == ApiKeyPool.OpenSubtitlesSource)
            {
                enabled = cfg.OpenSubtitlesKeyPoolEnabled;
                primary = cfg.OpenSubtitlesApiKey;
                extras = cfg.OpenSubtitlesApiKeys;
                return;
            }

            if (source == ApiKeyPool.FanartSource)
            {
                enabled = cfg.FanartKeyPoolEnabled;
                primary = cfg.FanartApiKey;
                extras = cfg.FanartApiKeys;
                return;
            }

            enabled = cfg.OmdbKeyPoolEnabled;
            primary = cfg.OmdbApiKey;
            extras = cfg.OmdbApiKeys;
        }

        /// <summary>自检用的最轻请求：TMDB 打 /configuration，Fanart 打固定片 id，OMDb 打固定 imdb id，OpenSub 打 /infos/user。</summary>
        private static string PoolProbeUrl(string source, string key)
        {
            if (source == ApiKeyPool.OmdbSource)
            {
                return "https://www.omdbapi.com/?apikey=" + Uri.EscapeDataString(key) + "&i=tt0111161";
            }

            if (source == ApiKeyPool.OpenSubtitlesSource)
            {
                return "https://api.opensubtitles.com/api/v1/infos/user";
            }

            if (source == ApiKeyPool.FanartSource)
            {
                return "https://webservice.fanart.tv/v3/movies/550?api_key=" + Uri.EscapeDataString(key);
            }

            var baseUrl = Plugin.Settings.TmdbApiBase;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                baseUrl = "https://api.themoviedb.org/3";
            }

            baseUrl = baseUrl.Trim().TrimEnd('/');
            if (!baseUrl.EndsWith("/3", StringComparison.Ordinal))
            {
                baseUrl += "/3";
            }

            return baseUrl + "/configuration?api_key=" + Uri.EscapeDataString(key);
        }

        private sealed class PoolProbeResult
        {
            public bool Ok;
            public int Status;
            public string Message;
        }

        private async Task<PoolProbeResult> ProbePoolKeyAsync(
            string source, string key, StrmGuardRuntime runtime, CancellationToken cancellationToken)
        {
            var url = PoolProbeUrl(source, key);

            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = 20000,
                UserAgent = "STRM Guard v0.1.19",
                AcceptHeader = "application/json",
                EnableHttpCompression = true
            };

            if (source == ApiKeyPool.OpenSubtitlesSource)
            {
                options.RequestHeaders["Api-Key"] = key;
                options.RequestHeaders["Accept"] = "application/json";
            }

            var result = new PoolProbeResult();
            string body = null;

            try
            {
                using (var response = await runtime.Governor
                    .SendAsync(_httpClient, options, "GET", cancellationToken).ConfigureAwait(false))
                {
                    if (response == null)
                    {
                        result.Message = "不可用：空响应";
                        return result;
                    }

                    result.Status = (int)response.StatusCode;

                    if (response.Content != null)
                    {
                        using (var reader = new StreamReader(response.Content, Encoding.UTF8))
                        {
                            body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                result.Message = "不可用：请求失败 - " + ex.Message;
                return result;
            }

            // OMDb 的坑：key 无效也返回 200，错误塞在 body 里
            var invalidInBody = !string.IsNullOrWhiteSpace(body) &&
                (body.IndexOf("Invalid API key", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 body.IndexOf("Request limit reached", StringComparison.OrdinalIgnoreCase) >= 0);

            if (invalidInBody)
            {
                result.Status = 401;
                result.Message = source == ApiKeyPool.OmdbSource
                    ? "不可用：key 无效或当日配额已用尽（OMDb 把错误塞在 200 的 body 里）"
                    : "不可用：key 无效（返回体里明确是 Invalid API key）";
                return result;
            }

            if (result.Status >= 200 && result.Status < 300)
            {
                result.Ok = true;
                result.Message = "可用";
                return result;
            }

            var hint = result.Status == 401
                ? "key 无效或已被删除"
                : result.Status == 403
                    ? "被拒绝（未登录 / 无权限 / 被风控）"
                    : result.Status == 429
                        ? "超配额（换 key 才有效）"
                        : "HTTP " + result.Status;

            var snippet = string.IsNullOrWhiteSpace(body)
                ? ""
                : body.Length > 140 ? body.Substring(0, 140) + "…" : body;

            result.Message = "不可用：" + hint + (snippet.Length == 0 ? "" : "｜" + snippet);
            return result;
        }

        public object Post(ApplyStrmGuardLibraryOptions request)
        {
            if (DenyNonAdmin(request)) { return null; }

            if (request == null)
            {
                return new { ok = false, message = "缺少参数" };
            }

            // 【0.1.14】范围是唯一真相：批量设置只作用于「已保存的媒体库范围」。
            // request.Ids 已停用，传了也不看（范围内核在 LibraryScope，与跑任务的筛选是同一份数据）。
            // 范围为空 = 全部库（与「治理范围」面板的语义完全一致）。
            var ids = LibraryScope.ParseIds(Plugin.Settings).ToList();

            var targets = LibraryScope.SafeFolders(_libraryManager)
                .Where(f => ids.Count == 0 ||
                            ids.Contains(LibraryScope.IdOf(f) ?? "", StringComparer.OrdinalIgnoreCase) ||
                            ids.Contains(f.Name ?? "", StringComparer.OrdinalIgnoreCase))
                .Select(f => f.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();

            var patch = new LibraryPatch
            {
                RealtimeMonitor = request.RealtimeMonitor,
                EnableTmdb = request.EnableTmdb,
                MultiVersionByMetadata = request.MultiVersionByMetadata,
                SaveLocalMetadata = request.SaveLocalMetadata,
                SubtitleLanguages = request.SubtitleLanguages,
                PreferredMetadataLanguage = request.PreferredMetadataLanguage
            };

            var nothingWanted =
                !patch.RealtimeMonitor.HasValue && !patch.EnableTmdb.HasValue &&
                !patch.MultiVersionByMetadata.HasValue && !patch.SaveLocalMetadata.HasValue &&
                string.IsNullOrWhiteSpace(patch.SubtitleLanguages) &&
                string.IsNullOrWhiteSpace(patch.PreferredMetadataLanguage);

            if (nothingWanted)
            {
                return new { ok = false, message = "没有要改的项：至少勾一个开关或填一个字段" };
            }

            var errors = new List<string>();
            var changes = LibraryOptionsService.Apply(_libraryManager, ids, patch, errors);

            var scopeText = ids.Count == 0
                ? "全部 " + targets.Count + " 个库"
                : targets.Count + " 个库（" + string.Join("、", targets) + "）";

            _logger.Info("STRM Guard: 批量库设置作用对象 = {0}", scopeText);

            foreach (var change in changes)
            {
                _logger.Info("STRM Guard: 媒体库设置 - {0}", change);
            }

            foreach (var error in errors)
            {
                _logger.Warn("STRM Guard: 媒体库设置失败 - {0}", error);
            }

            // 改实时监控需要让 Emby 重读库选项，把 4 个常用任务顺手排一次，让新设置立刻生效
            if (patch.RealtimeMonitor.HasValue)
            {
                _taskManager.QueueScheduledTask<Tasks.StrmInventoryTask>();
            }

            return new
            {
                ok = errors.Count == 0,
                changed = changes,
                errors,
                targets,
                scopeMode = ids.Count == 0 ? "all" : "selected",
                message = (targets.Count == 0
                    ? "当前范围的库里没有可写的（全只读或范围指向的库已被删）"
                    : changes.Count == 0
                        ? (errors.Count == 0 ? "范围内 " + targets.Count + " 个库本来就是所选值，无需改动" : "没改动成功，看 errors")
                        : "已写入 " + changes.Count + " 处（对象：" + scopeText + "）") +
                    (errors.Count == 0 ? "" : "；失败 " + errors.Count + " 条")
            };
        }

        public object Post(ResetStrmGuardState request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var what = request == null || string.IsNullOrWhiteSpace(request.What)
                ? "breakers"
                : request.What.Trim().ToLowerInvariant();

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var affected = 0;
            var records = runtime.State.GetAll();

            // 只重试失败条目：只清「真的失败过」的记录，成功的与「本地已有 NFO，跳过」的不动，
            // 避免为了几十条脏名把整库 9000 多条重新排队、白烧 TMDB 配额。
            if (what == "failed" || what == "scrape-failed")
            {
                var failed = 0;
                foreach (var record in records)
                {
                    if (string.IsNullOrWhiteSpace(record.LastError))
                    {
                        continue;
                    }

                    if (record.LastError.IndexOf("跳过", StringComparison.Ordinal) >= 0)
                    {
                        continue;
                    }

                    record.LastScrapeUtcTicks = 0;
                    record.LastError = null;
                    failed++;
                }

                runtime.State.Save();
                _logger.Info("STRM Guard: 重置 failed，重新排队 {0} 条失败记录", failed);
                return new { ok = true, reset = "failed", affected = failed };
            }

            foreach (var record in records)
            {
                var touched = false;

                if (what == "all" || what == "scrape")
                {
                    record.LastScrapeUtcTicks = 0;
                    record.TmdbId = null;
                    touched = true;
                }

                if (what == "all" || what == "probe")
                {
                    record.LastProbeUtcTicks = 0;
                    touched = true;
                }

                if (what == "all" || what == "subtitle")
                {
                    record.LastSubtitleUtcTicks = 0;
                    touched = true;
                }

                if (touched)
                {
                    affected++;
                }
            }

            runtime.State.Save();

            if (what == "all" || what == "breakers")
            {
                runtime.Governor.ResetBreakers();
            }

            if (what == "all" || what == "keypool" || what == "keys")
            {
                ApiKeyPool.Reset(ApiKeyPool.TmdbSource);
                ApiKeyPool.Reset(ApiKeyPool.OpenSubtitlesSource);
                ApiKeyPool.Reset(ApiKeyPool.FanartSource);
                ApiKeyPool.Reset(ApiKeyPool.OmdbSource);
            }

            _logger.Info("STRM Guard: 重置 {0}，影响 {1} 条记录", what, affected);
            return new { ok = true, reset = what, affected };
        }

        public object Post(ResetStrmGuardCounters request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            var cleared = runtime.Governor.ResetCounters();
            var since = runtime.Governor.StatsStartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

            _logger.Info("STRM Guard: 域名请求计数已清空（{0} 个域名），本轮起点 {1}", cleared, since);

            return new
            {
                ok = true,
                cleared,
                since,
                message = "已清空 " + cleared + " 个域名的计数，本轮从 " + since + " 开始重新累计"
            };
        }

        // ─────────────── 自定义抽屉栏：写 Emby 的自定义 CSS ───────────────
        // 为什么不直接让前端 POST /Branding/Configuration：那是 Emby 自己的 API，
        // 走前端 getUrl 拼接时路径会被改写（实测变成 /emby/Brandinguration，404），
        // 而且它整体替换 Branding 配置，容易把用户手写的 LoginDisclaimer 一起清空。
        // 这里改成插件自己读写 IConfigurationManager 的 "branding" 节点（即 config/branding.xml），
        // 只替换本插件自己生成的那一段，其它内容原样保留。
        private const string BrandingKey = "branding";
        private const string BrandingBegin = "/* ===== STRM Guard 抽屉隐藏 begin（插件生成，请勿手改本段） ===== */";
        private const string BrandingEnd = "/* ===== STRM Guard 抽屉隐藏 end ===== */";

        private MediaBrowser.Model.Branding.BrandingOptions GetBrandingOptions()
        {
            try
            {
                return _configManager.GetConfiguration(BrandingKey) as MediaBrowser.Model.Branding.BrandingOptions;
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: 读取 branding 配置失败：" + ex.Message);
                return null;
            }
        }

        private string GetBrandingCss()
        {
            var opt = GetBrandingOptions();
            return opt == null ? string.Empty : (opt.CustomCss ?? string.Empty);
        }

        private static string StripBrandingBlock(string css)
        {
            var s = css ?? string.Empty;
            var i = s.IndexOf(BrandingBegin, StringComparison.Ordinal);
            if (i < 0)
            {
                return s.TrimEnd();
            }

            var j = s.IndexOf(BrandingEnd, i, StringComparison.Ordinal);
            if (j < 0)
            {
                return s.Substring(0, i).TrimEnd();
            }

            return (s.Substring(0, i) + s.Substring(j + BrandingEnd.Length)).TrimEnd();
        }

        private static List<string> ParseBrandingHidden(string css)
        {
            var list = new List<string>();
            var s = css ?? string.Empty;
            var i = s.IndexOf(BrandingBegin, StringComparison.Ordinal);
            if (i < 0)
            {
                return list;
            }

            var j = s.IndexOf(BrandingEnd, i, StringComparison.Ordinal);
            var seg = j < 0 ? s.Substring(i) : s.Substring(i, j - i);
            foreach (System.Text.RegularExpressions.Match m in
                System.Text.RegularExpressions.Regex.Matches(seg, "title=\"([^\"]+)\""))
            {
                var name = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(name) && !list.Contains(name))
                {
                    list.Add(name);
                }
            }

            return list;
        }

        private static string BuildBrandingBlock(List<string> titles)
        {
            if (titles == null || titles.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.Append(BrandingBegin).Append('\n');
            for (var k = 0; k < titles.Count; k++)
            {
                // 两种写法一起输出：4.10/4.9 的 title 挂在内层 listItem-content，
                // 少数主题会直接挂在外层 .navMenuOption，用并集覆盖，换版本/换主题都不会失效。
                var menuName = titles[k].Replace("\"", "\\\"");
                sb.Append(".navMenuOption:has([title=\"").Append(menuName).Append("\"]), ")
                  .Append(".navMenuOption[title=\"").Append(menuName).Append("\"]");
                sb.Append(k == titles.Count - 1 ? "\n" : ",\n");
            }

            sb.Append("{ display: none !important; }\n");
            sb.Append(BrandingEnd);
            return sb.ToString();
        }

        public object Get(GetStrmGuardBranding request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var css = GetBrandingCss();
            return new { ok = true, hidden = ParseBrandingHidden(css), length = css.Length };
        }

        public object Post(SetStrmGuardBranding request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var titles = (request == null || request.Hidden == null)
                ? new List<string>()
                : request.Hidden
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

            var current = GetBrandingCss();
            var merged = StripBrandingBlock(current);
            var block = BuildBrandingBlock(titles);

            var css = block.Length == 0
                ? merged
                : (merged.Length == 0 ? block + "\n" : merged + "\n\n" + block + "\n");

            var opt = GetBrandingOptions();
            if (opt == null)
            {
                return new { ok = false, message = "读不到 Emby 的 branding 配置，改不了自定义 CSS（版本差异）" };
            }

            opt.CustomCss = css;
            _configManager.SaveConfiguration(BrandingKey, opt);

            _logger.Info("STRM Guard: 抽屉隐藏规则已写入，共 {0} 项", titles.Count);

            return new
            {
                ok = true,
                hidden = titles,
                count = titles.Count,
                message = titles.Count == 0
                    ? "已清空本插件的隐藏规则（你手写的 CSS 保持不动）。本页已即时生效；其它页面请按 Ctrl+Shift+R 硬刷新一次——普通 F5 会用浏览器缓存的旧规则"
                    : "已隐藏 " + titles.Count + " 个抽屉入口。本页已即时生效；其它页面请按 Ctrl+Shift+R 硬刷新一次（不用重启 Emby）"
            };
        }

        /// <summary>插件数据目录占用：缓存、报告、状态库各占多少，给面板上的表格用。</summary>
        public object Get(GetStrmGuardStorage request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var plugin = Plugin.Instance;
            var folder = plugin == null ? null : plugin.PluginDataFolder;
            var cfg = Plugin.Settings;

            var usage = StorageJanitor.Inspect(folder, cfg);
            return new
            {
                ok = true,
                usage = new
                {
                    dataFolder = usage.DataFolder,
                    totalMb = usage.TotalMb,
                    doubanMb = usage.DoubanMb,
                    doubanEntries = usage.DoubanEntries,
                    doubanExpired = usage.DoubanExpired,
                    reportMb = usage.ReportMb,
                    reportFiles = usage.ReportFiles,
                    reportExpired = usage.ReportExpired,
                    stateMb = usage.StateMb,
                    tmpFiles = usage.TmpFiles
                },
                config = new
                {
                    enabled = cfg.StorageCleanupEnabled,
                    keepDays = cfg.StorageReportKeepDays,
                    maxMb = cfg.StorageMaxMb,
                    doubanMaxEntries = cfg.DoubanMaxEntries
                }
            };
        }

        /// <summary>
        /// 立刻跑一次存储清理。默认只删过期的（豆瓣 30 天 / 占位 7 天 / 报告按保留天数），
        /// 传 aggressive=true 时连未过期的也按条数或总大小上限淘汰。
        /// </summary>
        public object Post(CleanStrmGuardStorage request)
        {
            if (DenyNonAdmin(request)) { return null; }

            var plugin = Plugin.Instance;
            var folder = plugin == null ? null : plugin.PluginDataFolder;
            var cfg = Plugin.Settings;
            if (cfg == null)
            {
                return new { ok = false, message = "读不到插件配置" };
            }

            // 临时把阈值按「宽松 / 严格」切一下，避免为此再加一套重载
            var originalKeep = cfg.StorageReportKeepDays;
            var originalMax = cfg.StorageMaxMb;
            var originalDouban = cfg.DoubanMaxEntries;
            var aggressive = request != null && request.Aggressive == true;
            try
            {
                if (!aggressive)
                {
                    // 非激进模式：保留天数和上限按配置走，但豆瓣不按条数强杀（只删过期的）
                    cfg.DoubanMaxEntries = 0;
                }

                var result = StorageJanitor.Clean(folder, cfg, _logger);
                return new
                {
                    ok = true,
                    doubanRemoved = result.DoubanRemoved,
                    reportsRemoved = result.ReportsRemoved,
                    tmpRemoved = result.TmpRemoved,
                    freedMb = result.FreedMb,
                    elapsedMs = result.ElapsedMs,
                    message = result.Message
                };
            }
            finally
            {
                // 只改内存里的那份，不回写配置文件
                cfg.StorageReportKeepDays = originalKeep;
                cfg.StorageMaxMb = originalMax;
                cfg.DoubanMaxEntries = originalDouban;
            }
        }
    }
}

