using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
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
        private readonly IItemRepository _itemRepository;
        private readonly ISessionManager _sessionManager;

        public StrmProbeTask(ILogger logger, IFileSystem fileSystem, ILibraryManager libraryManager, IItemRepository itemRepository, ISessionManager sessionManager)
        {
            _logger = logger;
            _fileSystem = fileSystem;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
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
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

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

            var maxPerRun = cfg.ProbeMaxPerRun < 1 ? 1 : cfg.ProbeMaxPerRun;
            var retryTicks = TimeSpan.FromHours(cfg.ProbeRetryHours < 1 ? 1 : cfg.ProbeRetryHours).Ticks;
            var now = StrmRecord.Now;

            // 分三档：从没碰过的（0）-> 曾经 ok 但码流丢了要返修（1）-> 失败过且已过退避期（2）
            var picked = new List<Tuple<int, MediaBrowser.Controller.Entities.BaseItem>>();
            foreach (var item in all)
            {
                if (!StrmLibraryHelper.NeedsProbe(item, cfg.ProbeOnlyMissingStreams))
                {
                    continue;
                }

                var record = stateStore.Get(item.Path);
                if (record == null || record.LastProbeUtcTicks <= 0)
                {
                    picked.Add(Tuple.Create(0, item));
                    continue;
                }

                var claimedOk = string.Equals(record.Status, "ok", StringComparison.OrdinalIgnoreCase);
                if (claimedOk)
                {
                    // 记录说 ok，但库里还是没有码流（旧版本假成功、或整库重建丢了信息）-> 立即返修
                    picked.Add(Tuple.Create(1, item));
                    continue;
                }

                // 失败过：退避期内不再撞同一个坑，否则每轮都被同一个坏地址占满名额
                if (now - record.LastProbeUtcTicks >= retryTicks)
                {
                    picked.Add(Tuple.Create(2, item));
                }
            }

            var candidates = picked
                .OrderBy(p => p.Item1)
                .Select(p => p.Item2)
                .Take(maxPerRun)
                .ToList();

            _logger.Info("STRM Guard: 待探测 {0} 个（库里共 {1} 个 strm，缺码流 {2} 个）",
                candidates.Count, all.Count, picked.Count);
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
                    var target = StrmFile.ReadTarget(item.Path);
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        throw new InvalidOperationException("strm 里没有可用的目标地址");
                    }

                    var timeout = cfg.ProbeTimeoutSeconds < 5 ? 5 : cfg.ProbeTimeoutSeconds;
                    var probed = MediaProbe.Probe(target, cfg.ProbeToolPath, timeout * 1000);
                    if (!probed.Ok)
                    {
                        throw new InvalidOperationException("ffprobe 未解析出任何码流");
                    }

                    _itemRepository.SaveMediaStreams(item.InternalId, probed.Streams, cancellationToken);

                    if (probed.RunTimeTicks > 0)
                    {
                        item.RunTimeTicks = probed.RunTimeTicks;
                    }

                    item.UpdateToRepository(ItemUpdateType.MetadataEdit);

                    // 顺手落旁车，整库重建后可以零请求恢复
                    var sidecar = MediaInfoCache.SidecarPath(item.Path);
                    if (!string.IsNullOrEmpty(sidecar))
                    {
                        MediaInfoCache.Write(sidecar, MediaInfoCache.FromStreams(probed.Streams, probed.RunTimeTicks, target), true);
                    }

                    record.LastProbeUtcTicks = StrmRecord.Now;
                    record.Status = "ok";
                    record.LastError = "";
                    stateStore.Save();

                    consecutiveFailures = 0;
                    _logger.Info("STRM Guard: 探测完成 [{0}/{1}] {2} [{3}]", done + 1, candidates.Count, item.Path, probed.Summary);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    record.LastError = ex.Message;
                    record.Status = "fail";
                    record.LastProbeUtcTicks = StrmRecord.Now;
                    stateStore.Save();

                    _logger.Warn("STRM Guard: 探测失败 {0} - {1}", item.Path, ex.Message);

                    // 连续失败说明网盘/解析侧整体异常，先收手，下一轮再来；
                    // 阈值别设太小，否则零星几个坏地址就会把一整轮探测打断。
                    if (consecutiveFailures >= 8)
                    {
                        _logger.Warn("STRM Guard: 连续 8 次失败，本轮探测提前结束");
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
