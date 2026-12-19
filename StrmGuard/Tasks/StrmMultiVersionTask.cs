using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.MultiVersion;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 多版本合并：把同一部片的多个码率/片源 strm 改成 Emby 认识的多版本命名。
    /// 默认 dry-run，只出 CSV 报告；确认后关掉 dry-run 才会真的改名。
    /// 纯本地文件操作，零网络请求，也不改 strm 内容。
    /// </summary>
    public class StrmMultiVersionTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly ILibraryMonitor _libraryMonitor;
        private readonly ISessionManager _sessionManager;

        public StrmMultiVersionTask(
            ILogger logger,
            ILibraryManager libraryManager,
            ILibraryMonitor libraryMonitor,
            ISessionManager sessionManager)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _libraryMonitor = libraryMonitor;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 多版本合并"; }
        }

        public string Key
        {
            get { return "StrmGuardMultiVersion"; }
        }

        public string Description
        {
            get { return "按配置模式整理同一部片的多份 strm：只出报告 / 打开库级按元数据合并 / 按规则改名，默认只出报告、不动文件。"; }
        }

        public string Category
        {
            get { return "STRM Guard"; }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // 0.1.31：故意不给默认触发器。插件注册的 8 个任务全部改成「手动触发」，
            // 需要定时跑请到 Emby → 计划任务 → 「STRM Guard」分类下自己加触发器。
            // 插件自己不写触发器，就不会在升级后偷偷跑起来占带宽。
            return new TaskTriggerInfo[0];
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            if (!cfg.EnableMultiVersion)
            {
                _logger.Info("STRM Guard: 多版本合并已关闭，跳过");
                return;
            }

            string reason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out reason))
            {
                _logger.Info("STRM Guard: 多版本合并跳过（{0}）", reason);
                return;
            }

            var items = StrmLibraryHelper.GetStrmItems(_libraryManager);
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            var plans = MultiVersionPlanner.Build(paths);
            var actionable = plans.Where(p => p.Actionable).ToList();

            _logger.Info("STRM Guard: 多版本扫描 {0} 个 strm，发现 {1} 组候选，其中 {2} 组需要改名",
                paths.Count, plans.Count, actionable.Count);

            foreach (var plan in plans.Where(p => !string.IsNullOrEmpty(p.Note)))
            {
                _logger.Info("STRM Guard: [{0}] {1} -> {2}", plan.Note, plan.Directory, plan.BaseName);
            }

            if (actionable.Count == 0)
            {
                progress.Report(100);
                return;
            }

            // ── 模式判定：report（默认）/ metadata（原生按元数据合并）/ rename（真改名）
            var mode = string.IsNullOrWhiteSpace(cfg.MultiVersionMode) ? "report" : cfg.MultiVersionMode.Trim().ToLowerInvariant();
            if (mode == "report" && !cfg.MultiVersionDryRun)
            {
                // 老配置升级上来：MultiVersionDryRun=false 表示以前就想改名
                mode = "rename";
            }

            if (mode == "metadata")
            {
                var errors = new List<string>();
                var changes = StrmGuard.Tuning.LibraryOptionsService.Apply(
                    _libraryManager,
                    StrmGuard.Core.LibraryScope.ParseIds(cfg),
                    new StrmGuard.Tuning.LibraryPatch { MultiVersionByMetadata = true },
                    errors);

                foreach (var change in changes)
                {
                    _logger.Info("STRM Guard: 已开启按元数据合并多版本 - {0}", change);
                }

                foreach (var error in errors)
                {
                    _logger.Warn("STRM Guard: 开多版本合并失败 - {0}", error);
                }

                _logger.Info("STRM Guard: 多版本模式=metadata，未改动任何文件；候选 {0} 组（报告仍会生成）", actionable.Count);
                WriteReport(runtime.DataFolder, plans);
                progress.Report(100);
                return;
            }

            if (mode != "rename")
            {
                var report = WriteReport(runtime.DataFolder, plans);
                _logger.Info("STRM Guard: 多版本模式=report，只出报告 {0}；文件一个都没改", report);
                progress.Report(100);
                return;
            }

            _logger.Warn("STRM Guard: 多版本模式=rename —— 会重命名 strm。若这些库由小雅/CD2 等工具按路径或哈希同步，" +
                         "改名会被视为「删一个 + 新增一个」，可能触发重复下载。建议改用 metadata 模式。");

            var changed = 0;
            var done = 0;
            var state = runtime.State;

            foreach (var plan in actionable)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var renamed = MultiVersionPlanner.Apply(plan, cfg.MultiVersionRenameCompanions,
                    message => _logger.Info("STRM Guard: {0}", message));

                changed += renamed;

                // 改名后让 Emby 立刻感知：旧的条目会失效，新路径需要入库
                foreach (var entry in plan.Entries.Where(e => e.Changed))
                {
                    var newPath = Path.Combine(plan.Directory, entry.NewName);
                    try
                    {
                        _libraryMonitor.ReportFileSystemChanged(entry.Path);
                        _libraryMonitor.ReportFileSystemChanged(newPath);

                        var oldRecord = state.Get(entry.Path);
                        if (oldRecord != null)
                        {
                            state.Remove(entry.Path);
                            oldRecord.Path = newPath;
                            state.GetOrAdd(newPath);
                            var target = state.Get(newPath);
                            if (target != null)
                            {
                                target.Length = oldRecord.Length;
                                target.LastWriteUtcTicks = oldRecord.LastWriteUtcTicks;
                                target.Target = oldRecord.Target;
                                target.Status = oldRecord.Status;
                                target.LastProbeUtcTicks = oldRecord.LastProbeUtcTicks;
                                target.LastScrapeUtcTicks = oldRecord.LastScrapeUtcTicks;
                                target.LastSubtitleUtcTicks = oldRecord.LastSubtitleUtcTicks;
                                target.TmdbId = oldRecord.TmdbId;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("STRM Guard: 改名后通知失败 {0} - {1}", newPath, ex.Message);
                    }
                }

                done++;
                progress.Report(100.0 * done / actionable.Count);
                await Task.Yield();
            }

            state.Save();
            _logger.Info("STRM Guard: 多版本合并结束，改名 {0} 个文件", changed);
        }

        private string WriteReport(string dataFolder, List<MergePlan> plans)
        {
            try
            {
                if (string.IsNullOrEmpty(dataFolder) || !Directory.Exists(dataFolder))
                {
                    return "(数据目录不可用)";
                }

                var path = Path.Combine(dataFolder, "multiversion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv");
                File.WriteAllText(path, MultiVersionPlanner.BuildReportCsv(plans), new System.Text.UTF8Encoding(true));
                return path;
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: 写多版本报告失败 - {0}", ex.Message);
                return "(写报告失败)";
            }
        }
    }
}
