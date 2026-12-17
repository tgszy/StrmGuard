using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 媒体信息探测：只对"还没有码流信息"的 strm 条目做一次远端探测，
    /// 探测节奏由 ProbePerMinute 控制，探测成功过的条目不会再碰——这是避免网盘风控的关键。
    /// </summary>
    public class StrmProbeTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly IFileSystem _fileSystem;
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;

        public StrmProbeTask(ILogger logger, IFileSystem fileSystem, ILibraryManager libraryManager, ISessionManager sessionManager)
        {
            _logger = logger;
            _fileSystem = fileSystem;
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 媒体信息探测"; }
        }

        public string Key
        {
            get { return "StrmGuardProbe"; }
        }

        public string Description
        {
            get { return "对缺少码流信息的 STRM 条目做一次远端探测（时长/分辨率/音轨），按分钟限速，避免触发网盘风控。"; }
        }

        public string Category
        {
            get { return "STRM Guard"; }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfo.TriggerInterval,
                    IntervalTicks = TimeSpan.FromHours(2).Ticks,
                    MaxRuntimeTicks = TimeSpan.FromHours(3).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

            if (!cfg.EnableProbe)
            {
                _logger.Info("STRM Guard: 媒体信息探测已关闭，跳过");
                return;
            }

            string skipReason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out skipReason))
            {
                _logger.Info("STRM Guard: 探测跳过（{0}）", skipReason);
                return;
            }

            var all = StrmLibraryHelper.GetStrmItems(_libraryManager);
            var stateStore = runtime.State;

            var candidates = new List<MediaBrowser.Controller.Entities.BaseItem>();
            foreach (var item in all)
            {
                if (!StrmLibraryHelper.HasMediaStreams(item, cfg.ProbeOnlyMissingStreams))
                {
                    continue;
                }

                var record = stateStore.Get(item.Path);
                if (record != null && record.LastProbeUtcTicks > 0)
                {
                    // 探测成功过就不再重复请求网盘
                    continue;
                }

                candidates.Add(item);
            }

            var maxPerRun = cfg.ProbeMaxPerRun < 1 ? 1 : cfg.ProbeMaxPerRun;
            if (candidates.Count > maxPerRun)
            {
                candidates = candidates.Take(maxPerRun).ToList();
            }

            _logger.Info("STRM Guard: 待探测 {0} 个（库里共 {1} 个 strm）", candidates.Count, all.Count);
            if (candidates.Count == 0)
            {
                progress.Report(100);
                return;
            }

            var perMinute = cfg.ProbePerMinute < 1 ? 1 : cfg.ProbePerMinute;
            var intervalMs = (int)Math.Ceiling(60000.0 / perMinute);

            var done = 0;
            var consecutiveFailures = 0;

            foreach (var item in candidates)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.Info("STRM Guard: 探测被取消");
                    break;
                }

                var record = stateStore.GetOrAdd(item.Path);

                try
                {
                    var options = new MetadataRefreshOptions(_fileSystem)
                    {
                        EnableRemoteContentProbe = true,
                        ReplaceAllMetadata = false,
                        MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ReplaceAllImages = false,
                        EnableThumbnailImageExtraction = false,
                        Recursive = false
                    };

                    await item.RefreshMetadata(options, cancellationToken).ConfigureAwait(false);

                    record.LastProbeUtcTicks = StrmRecord.Now;
                    record.Status = "ok";
                    record.LastError = "";
                    stateStore.Save();

                    consecutiveFailures = 0;
                    _logger.Info("STRM Guard: 探测完成 [{0}/{1}] {2}", done + 1, candidates.Count, item.Path);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    record.LastError = ex.Message;
                    stateStore.Save();

                    _logger.Warn("STRM Guard: 探测失败 {0} - {1}", item.Path, ex.Message);

                    // 连续失败说明网盘/解析侧已经异常，先收手，下一轮再来
                    if (consecutiveFailures >= 3)
                    {
                        _logger.Warn("STRM Guard: 连续 3 次失败，本轮探测提前结束");
                        break;
                    }
                }

                done++;
                progress.Report(100.0 * done / candidates.Count);
                await Task.Delay(intervalMs, cancellationToken).ConfigureAwait(false);
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 探测任务结束，处理 {0} 个", done);
        }
    }
}
