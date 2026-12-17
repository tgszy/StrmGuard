using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;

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

    /// <summary>
    /// 给配置页和 curl 用的轻量接口。所有路由都在 /StrmGuard 下，需要管理员身份（[Authenticated]）。
    /// </summary>
    [Authenticated]
    public class StrmGuardService : IService
    {
        private readonly ILogger _logger;
        private readonly ITaskManager _taskManager;

                public StrmGuardService(ILogger logger, ITaskManager taskManager)
        {
            _logger = logger;
            _taskManager = taskManager;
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
                    scrape = cfg.EnableScrape,
                    subtitle = cfg.EnableSubtitle,
                    sourceOverride = cfg.EnableSourceOverride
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

                default:
                    return new { ok = false, message = "未知任务：" + key + "（inventory/probe/scrape/subtitle）" };
            }
        }

        public object Post(ResetStrmGuardState request)
        {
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


