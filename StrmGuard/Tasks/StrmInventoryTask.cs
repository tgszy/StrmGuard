using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 增量入库：
    ///   1) 对比文件系统与状态库，只把"新增/变更"的 strm 上报给 Emby 的文件监视器（比全库扫描轻得多）；
    ///   2) 可选对 strm 指向的地址做一次可达性探测，把死链标记出来；
    ///   3) 可选清理已经从磁盘消失的条目。
    /// </summary>
    public class StrmInventoryTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly ILibraryMonitor _libraryMonitor;
        private readonly IHttpClient _httpClient;
        private readonly ISessionManager _sessionManager;

        public StrmInventoryTask(
            ILogger logger,
            ILibraryManager libraryManager,
            ILibraryMonitor libraryMonitor,
            IHttpClient httpClient,
            ISessionManager sessionManager)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _libraryMonitor = libraryMonitor;
            _httpClient = httpClient;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 增量入库"; }
        }

        public string Key
        {
            get { return "StrmGuardInventory"; }
        }

        public string Description
        {
            get { return "扫描 STRM 根目录，增量上报给 Emby；可选检测死链与清理已删除条目。"; }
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
                    IntervalTicks = TimeSpan.FromMinutes(30).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

            if (!cfg.EnableInventory)
            {
                _logger.Info("STRM Guard: 增量入库已关闭，跳过");
                return;
            }

            string skipReason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out skipReason))
            {
                _logger.Info("STRM Guard: 增量入库跳过（{0}）", skipReason);
                return;
            }

            var roots = StrmLibraryHelper.ResolveRoots(cfg, _libraryManager);
            if (roots.Count == 0)
            {
                _logger.Warn("STRM Guard: 没有配置 STRM 根目录，也没有可用的媒体库路径");
                return;
            }

            var excludes = GuardRules.Split(cfg.ExcludeFolders);
            var files = new List<string>();
            foreach (var root in roots)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var found = StrmFile.EnumerateStrmFiles(root, excludes);
                files.AddRange(found);
                _logger.Info("STRM Guard: 根目录 {0} 命中 {1} 个 strm", root, found.Count());
            }

            progress.Report(5);

            // 小雅/CD2 一类同步工具产出的文件名常是 SxxExx；如果这批文件在「电影」类型的库里，
            // Emby 不会按剧集解析，会退化成一个叫「Season 01」的 Movie 条目。这里提前给出提示。
            var episodeLike = files.Count(StrmFile.LooksLikeEpisode);
            if (episodeLike > 0)
            {
                _logger.Info("STRM Guard: 本批 {0} 个 strm 中有 {1} 个是 SxxExx 剧集命名；" +
                             "请确认它们落在「电视节目」类型的媒体库，否则 Emby 会按电影解析成同名条目",
                    files.Count, episodeLike);
            }

            var changed = new List<string>();
            var stateStore = runtime.State;

            foreach (var file in files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    continue;
                }

                var record = stateStore.Get(file);
                var isNew = record == null;
                var isChanged = !isNew &&
                                (record.Length != info.Length ||
                                 record.LastWriteUtcTicks != info.LastWriteTimeUtc.Ticks);

                if (!isNew && !isChanged)
                {
                    continue;
                }

                record = stateStore.GetOrAdd(file);
                record.Length = info.Length;
                record.LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
                record.Target = StrmFile.ReadTarget(file);
                record.LastScanUtcTicks = StrmRecord.Now;
                if (string.IsNullOrEmpty(record.Status))
                {
                    record.Status = "unknown";
                }

                changed.Add(file);
            }

            _logger.Info("STRM Guard: 共 {0} 个 strm，其中 {1} 个新增/变更", files.Count, changed.Count);
            progress.Report(15);

            // ── 上报给 Emby（分批，避免一次打爆文件监视器）
            if (cfg.ReportFileSystemChanged && changed.Count > 0)
            {
                var batchSize = cfg.InventoryBatchSize < 1 ? 1 : cfg.InventoryBatchSize;
                var index = 0;

                foreach (var file in changed)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        _libraryMonitor.ReportFileSystemChanged(file);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("STRM Guard: 上报失败 {0} - {1}", file, ex.Message);
                    }

                    index++;
                    if (index % batchSize == 0)
                    {
                        progress.Report(15 + 55.0 * index / changed.Count);
                        await Task.Delay(cfg.InventoryBatchDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                }

                _logger.Info("STRM Guard: 已向 Emby 上报 {0} 个文件变更，条目会在「库监视去抖」时间（默认 90 秒，可调到 30 秒）后出现",
                    changed.Count);
            }

            // ── 死链检测（可选，走风控闸门）
            if (cfg.ValidateStrmTargets)
            {
                await ValidateTargetsAsync(cfg, changed, cancellationToken).ConfigureAwait(false);
            }

            stateStore.Save();
            progress.Report(80);

            // ── 清理：库里有条目，但磁盘上的 strm 已经没了
            await HandleMissingAsync(cfg, roots, cancellationToken).ConfigureAwait(false);

            // ── 兜底全库扫描
            if (cfg.QueueFullLibraryScan)
            {
                try
                {
                    _libraryManager.QueueLibraryScan();
                    _logger.Info("STRM Guard: 已排入一次全库扫描");
                }
                catch (Exception ex)
                {
                    _logger.Warn("STRM Guard: 触发全库扫描失败 - {0}", ex.Message);
                }
            }

            var pruned = stateStore.Prune(File.Exists);
            if (pruned > 0)
            {
                stateStore.Save();
                _logger.Info("STRM Guard: 清理 {0} 条失效状态记录", pruned);
            }

            progress.Report(100);
            _logger.Info("STRM Guard: 增量入库完成");
        }

        private async Task ValidateTargetsAsync(PluginConfiguration cfg, List<string> files, CancellationToken cancellationToken)
        {
            var runtime = StrmGuardRuntime.Current;
            var governor = runtime.Governor;
            var stateStore = runtime.State;
            var checkedCount = 0;

            foreach (var file in files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var record = stateStore.GetOrAdd(file);
                var target = record.Target ?? StrmFile.ReadTarget(file);
                record.Target = target;

                if (string.IsNullOrWhiteSpace(target) || !target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    record.Status = "unknown";
                    record.LastValidateUtcTicks = StrmRecord.Now;
                    continue;
                }

                try
                {
                    var options = new HttpRequestOptions
                    {
                        Url = target,
                        TimeoutMs = cfg.RequestTimeoutMs,
                        EnableKeepAlive = false
                    };
                    options.RequestHeaders["Range"] = "bytes=0-1";

                    var response = await governor.SendAsync(_httpClient, options, "GET", cancellationToken)
                        .ConfigureAwait(false);

                    var code = (int)response.StatusCode;
                    record.Status = code >= 200 && code < 400 ? "ok" : "dead";
                    record.LastError = code >= 400 ? "HTTP " + code : "";
                    record.LastValidateUtcTicks = StrmRecord.Now;

                    if (response.Content != null)
                    {
                        response.Content.Dispose();
                    }

                    response.Dispose();
                }
                catch (RiskControlException ex)
                {
                    _logger.Warn("STRM Guard: 跳过校验（{0}）", ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    record.Status = "dead";
                    record.LastError = ex.Message;
                    record.LastValidateUtcTicks = StrmRecord.Now;
                }

                checkedCount++;
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 死链检测完成，处理 {0} 个", checkedCount);
        }

        private async Task HandleMissingAsync(PluginConfiguration cfg, List<string> roots, CancellationToken cancellationToken)
        {
            var missing = new List<MediaBrowser.Controller.Entities.BaseItem>();

            foreach (var root in roots)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var query = new MediaBrowser.Controller.Entities.InternalItemsQuery
                    {
                        HasPath = true,
                        Recursive = true,
                        PathStartsWith = root,
                        ExcludeItemTypes = new[]
                        {
                            "Folder", "CollectionFolder", "UserView", "Series", "Season", "Trailer", "Playlist"
                        }
                    };

                    var items = _libraryManager.GetItemList(query);
                    foreach (var item in items)
                    {
                        if (!StrmLibraryHelper.IsStrmItem(item))
                        {
                            continue;
                        }

                        if (!File.Exists(item.Path))
                        {
                            missing.Add(item);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Debug("STRM Guard: 查询缺失条目失败 {0} - {1}", root, ex.Message);
                }
            }

            if (missing.Count == 0)
            {
                return;
            }

            _logger.Info("STRM Guard: 发现 {0} 个 strm 条目在磁盘上已不存在", missing.Count);

            if (!cfg.DeleteMissingItems)
            {
                // 不删也能让 Emby 自己发现：把路径上报一次，扫描时会移除
                foreach (var item in missing)
                {
                    try
                    {
                        _libraryMonitor.ReportFileSystemChanged(item.Path);
                    }
                    catch (Exception)
                    {
                    }
                }

                return;
            }

            foreach (var item in missing)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    _libraryManager.DeleteItem(item, new DeleteOptions
                    {
                        DeleteFileLocation = false,
                        DeleteFromExternalProvider = false
                    });

                    StrmGuardRuntime.Current.State.Remove(item.Path);
                    _logger.Info("STRM Guard: 已移除条目 {0}", item.Path);
                }
                catch (Exception ex)
                {
                    _logger.Warn("STRM Guard: 移除条目失败 {0} - {1}", item.Path, ex.Message);
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
