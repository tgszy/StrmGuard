using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 媒体信息旁车：有码流就导出到 &lt;名&gt;-mediainfo.xml；没码流但旁边有旁车就**零请求**恢复。
    /// 这是「整库重建 strm 后不用重新 probe」的关键——重建只动了 strm 文件，旁车还在。
    /// </summary>
    public class StrmMediaInfoTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly ISessionManager _sessionManager;

        public StrmMediaInfoTask(
            ILogger logger,
            ILibraryManager libraryManager,
            IItemRepository itemRepository,
            ISessionManager sessionManager)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 媒体信息旁车"; }
        }

        public string Key
        {
            get { return "StrmGuardMediaInfo"; }
        }

        public string Description
        {
            get { return "把已探测到的媒体信息落盘成 mediainfo 旁车；条目丢失信息时从旁车零请求恢复，避免整库重建后重新探测网盘。"; }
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
                    IntervalTicks = TimeSpan.FromHours(6).Ticks,
                    MaxRuntimeTicks = TimeSpan.FromHours(2).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            if (!cfg.EnableMediaInfoCache)
            {
                _logger.Info("STRM Guard: 媒体信息旁车已关闭，跳过");
                return;
            }

            string reason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out reason))
            {
                _logger.Info("STRM Guard: 媒体信息旁车跳过（{0}）", reason);
                return;
            }

            var state = runtime.State;
            var items = StrmLibraryHelper.GetStrmItems(_libraryManager);
            _logger.Info("STRM Guard: 媒体信息旁车开始，库内 {0} 个 strm", items.Count);

            var exported = 0;
            var restored = 0;
            var handled = 0;
            var cap = cfg.MediaInfoCachePerRun < 1 ? 100 : cfg.MediaInfoCachePerRun;

            foreach (var item in items)
            {
                if (cancellationToken.IsCancellationRequested || handled >= cap)
                {
                    break;
                }

                var sidecar = MediaInfoCache.SidecarPath(item.Path);
                if (string.IsNullOrEmpty(sidecar))
                {
                    continue;
                }

                var record = state.GetOrAdd(item.Path);
                var hasStreams = HasStreams(item);

                try
                {
                    if (hasStreams)
                    {
                        if (File.Exists(sidecar))
                        {
                            continue;
                        }

                        var streams = item.GetMediaStreams();
                        var file = MediaInfoCache.FromStreams(streams, item.RunTimeTicks ?? 0, StrmFile.ReadTarget(item.Path));
                        if (MediaInfoCache.Write(sidecar, file, false))
                        {
                            exported++;
                            handled++;
                            _logger.Debug("STRM Guard: 导出媒体信息 {0} [{1}]", item.Path, file.Summary);
                        }
                    }
                    else if (cfg.MediaInfoRestoreBeforeProbe)
                    {
                        MediaInfoFile cached;
                        if (!MediaInfoCache.TryRead(sidecar, out cached))
                        {
                            continue;
                        }

                        var streams = MediaInfoCache.ToStreams(cached);
                        if (streams.Count == 0)
                        {
                            continue;
                        }

                        _itemRepository.SaveMediaStreams(item.InternalId, streams, cancellationToken);
                        item.UpdateToRepository(ItemUpdateType.MetadataEdit);
                        restored++;
                        handled++;
                        record.LastError = null;
                        _logger.Info("STRM Guard: 从旁车恢复媒体信息 {0} [{1}]", item.Path, cached.Summary);
                    }
                }
                catch (Exception ex)
                {
                    record.LastError = ex.Message;
                    _logger.Warn("STRM Guard: 媒体信息旁车处理失败 {0} - {1}", item.Path, ex.Message);
                }

                if (handled > 0 && handled % 20 == 0)
                {
                    state.Save();
                    await Task.Yield();
                }

                progress.Report(cap == 0 ? 100 : Math.Min(100.0, 100.0 * handled / cap));
            }

            state.Save();
            _logger.Info("STRM Guard: 媒体信息旁车结束，导出 {0}，恢复 {1}", exported, restored);
        }

        private static bool HasStreams(BaseItem item)
        {
            try
            {
                var streams = item.GetMediaStreams();
                return streams != null && streams.Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
