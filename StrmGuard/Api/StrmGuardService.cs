using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Proxy;
using StrmGuard.Tuning;

namespace StrmGuard.Api
{
    [Route("/StrmGuard/Status", "GET", Summary = "STRM Guard 运行状态")]
    public class GetStrmGuardStatus : IReturn<object>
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
        /// <summary>breakers | scrape | probe | subtitle | all</summary>
        public string What { get; set; }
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
        /// <summary>分号分隔的库 ItemId；留空 = 作用到当前已保存的范围（范围也空则全部库）。</summary>
        public string Ids { get; set; }

        public bool? RealtimeMonitor { get; set; }
        public bool? EnableTmdb { get; set; }
        public bool? MultiVersionByMetadata { get; set; }
        public bool? SaveLocalMetadata { get; set; }
        /// <summary>字幕下载语言，逗号分隔；支持 zh-cn / chi / eng 这类写法，内部归一成三字母码。</summary>
        public string SubtitleLanguages { get; set; }
        public string PreferredMetadataLanguage { get; set; }
    }

    /// <summary>
    /// 给配置页和 curl 用的轻量接口。所有路由都在 /StrmGuard 下，需要管理员身份（[Authenticated]）。
    /// </summary>
    [Authenticated]
    public class StrmGuardService : IService
    {
        private readonly ILogger _logger;
        private readonly ITaskManager _taskManager;
        private readonly IServerConfigurationManager _configManager;
        private readonly IApplicationPaths _appPaths;
        private readonly ILibraryManager _libraryManager;

        public StrmGuardService(
            ILogger logger,
            ITaskManager taskManager,
            IServerConfigurationManager configManager,
            IApplicationPaths appPaths,
            ILibraryManager libraryManager)
        {
            _logger = logger;
            _taskManager = taskManager;
            _configManager = configManager;
            _appPaths = appPaths;
            _libraryManager = libraryManager;
        }

        public object Get(GetStrmGuardStatus request)
        {
            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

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
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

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
                    safeToApply = i.SafeToApply
                }).ToList(),
                warnings = health.Warnings
            };
        }

        public object Post(ApplyStrmGuardServer request)
        {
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
        /// 局域网代理入口。**这个路由不能要求 Emby 鉴权**——播放器不会带 api_key，
        /// 安全性完全由签名（路径 + 过期时间 + 密钥）承担，所以它只能代理"库里真实存在的 strm"。
        /// </summary>
        public object Get(ProxyPlayRequest request)
        {
            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

            if (!cfg.EnableLanProxy)
            {
                return Forbid(request, "代理未开启");
            }

            string path;
            string error;
            var secret = ProxyLink.EnsureSecret(cfg);
            if (!ProxyLink.Verify(request.p, request.e, request.k, secret, out path, out error))
            {
                return Forbid(request, error);
            }

            if (string.IsNullOrWhiteSpace(path) ||
                !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path))
            {
                return Forbid(request, "路径无效");
            }

            var target = StrmFile.ReadTarget(path);
            if (string.IsNullOrWhiteSpace(target) || !target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return Forbid(request, "strm 目标无效");
            }

            var record = runtime.State.GetOrAdd(path);
            record.Target = target;
            record.LastProxyUtcTicks = StrmRecord.Now;
            runtime.State.Save();

            _logger.Info("STRM Guard: 代理播放 {0} -> {1}", path, target);

            var response = request.Request == null ? null : request.Request.Response;
            if (response == null)
            {
                return new { ok = false, message = "无法获取响应上下文" };
            }

            if (cfg.ProxyUseRedirect)
            {
                response.Redirect(target);
                return null;
            }

            response.StatusCode = 200;
            response.ContentType = "text/plain; charset=utf-8";
            return target;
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
            var cfg = Plugin.Settings;
            if (!cfg.EnableLanProxy)
            {
                return new { ok = false, message = "先在插件设置里开启「局域网代理」" };
            }

            var path = request == null ? null : request.Path;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new { ok = false, message = "路径不存在：" + path };
            }

            var baseUrl = ProxyLink.ResolveBaseUrl(cfg);
            if (string.IsNullOrWhiteSpace(baseUrl) && request.Request != null)
            {
                baseUrl = GuessBaseUrl(request.Request.AbsoluteUri);

                // 记住这次请求看到的地址：之后播放时（没有请求上下文）就能直接拿来拼代理地址
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    ProxyLink.LastKnownBaseUrl = baseUrl;
                    _logger.Info("STRM Guard: 记住本机地址 {0}（建议在设置里把 ProxyBaseUrl 写死）", baseUrl);
                }
            }

            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new { ok = false, message = "请先填 ProxyBaseUrl，例如 http://192.168.1.10:8096" };
            }

            var secret = ProxyLink.EnsureSecret(cfg);
            var url = ProxyLink.BuildUrl(baseUrl, path, secret, cfg.ProxyLinkTtlMinutes);

            return new
            {
                ok = !string.IsNullOrWhiteSpace(url),
                url,
                expireMinutes = cfg.ProxyLinkTtlMinutes,
                target = StrmFile.ReadTarget(path),
                message = string.IsNullOrWhiteSpace(url) ? "生成失败" : "链接在有效期内可重复使用"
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

        public object Post(SetStrmGuardLibraryScope request)
        {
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

        public object Post(ApplyStrmGuardLibraryOptions request)
        {
            if (request == null)
            {
                return new { ok = false, message = "缺少参数" };
            }

            // 没传 Ids 就用已保存的范围；范围也空 = 全部库
            var ids = string.IsNullOrWhiteSpace(request.Ids)
                ? LibraryScope.ParseIds(Plugin.Settings).ToList()
                : request.Ids.Split(new[] { ',', ';', '|', ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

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
                message = changes.Count == 0
                    ? (errors.Count == 0 ? "所选项目本来就是这些值，无需改动" : "没改动成功，看 errors")
                    : "已写入 " + changes.Count + " 个库"
            };
        }

        public object Post(ResetStrmGuardState request)        {
            var what = request == null || string.IsNullOrWhiteSpace(request.What)
                ? "breakers"
                : request.What.Trim().ToLowerInvariant();

            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

            var affected = 0;
            var records = runtime.State.GetAll();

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

            _logger.Info("STRM Guard: 重置 {0}，影响 {1} 条记录", what, affected);
            return new { ok = true, reset = what, affected };
        }
    }
}
