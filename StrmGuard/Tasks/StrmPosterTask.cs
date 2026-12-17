using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Scrape;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 缺失海报补齐：只处理「没有主图」的条目。
    /// 与刮削任务的区别：这里不写 NFO、不动标题，只补图片，而且直接把图记进库
    /// （IItemRepository.SaveImages），比走 RefreshMetadata 少一整轮 provider 请求。
    /// </summary>
    public class StrmPosterTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly ISessionManager _sessionManager;

        public StrmPosterTask(
            ILogger logger,
            IHttpClient httpClient,
            IJsonSerializer jsonSerializer,
            ILibraryManager libraryManager,
            IItemRepository itemRepository,
            ISessionManager sessionManager)
        {
            _logger = logger;
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 缺失海报补齐"; }
        }

        public string Key
        {
            get { return "StrmGuardPoster"; }
        }

        public string Description
        {
            get { return "为没有主图的 STRM 电影条目补 TMDB 海报与背景（已有 TmdbId 才处理，不重复刮削）。"; }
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
                    IntervalTicks = TimeSpan.FromHours(3).Ticks,
                    MaxRuntimeTicks = TimeSpan.FromHours(1).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

            if (!cfg.EnablePosterFill)
            {
                _logger.Info("STRM Guard: 海报补齐已关闭，跳过");
                return;
            }

            if (ApiKeyPool.Effective(cfg.TmdbKeyPoolEnabled, cfg.TmdbApiKey, cfg.TmdbApiKeys).Length == 0)
            {
                _logger.Warn("STRM Guard: 未配置 TMDB API Key，海报补齐跳过");
                return;
            }

            string reason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out reason))
            {
                _logger.Info("STRM Guard: 海报补齐跳过（{0}）", reason);
                return;
            }

            var state = runtime.State;
            var client = new TmdbClient(_httpClient, _jsonSerializer, _logger);

            var targets = new List<BaseItem>();
            foreach (var item in StrmLibraryHelper.GetStrmItems(_libraryManager))
            {
                if (item is MediaBrowser.Controller.Entities.TV.Episode)
                {
                    continue; // 剧集海报在 Series 上，交给刮削任务
                }

                if (HasPrimaryImage(item))
                {
                    continue;
                }

                targets.Add(item);
            }

            if (targets.Count == 0)
            {
                _logger.Info("STRM Guard: 没有缺图条目");
                progress.Report(100);
                return;
            }

            var cap = cfg.PosterFillPerRun < 1 ? 100 : cfg.PosterFillPerRun;
            _logger.Info("STRM Guard: 缺图 {0} 个，本轮处理 {1} 个", targets.Count, Math.Min(cap, targets.Count));

            var filled = 0;
            var handled = 0;

            foreach (var item in targets)
            {
                if (cancellationToken.IsCancellationRequested || handled >= cap)
                {
                    break;
                }

                var record = state.GetOrAdd(item.Path);
                var tmdbId = ReadTmdbId(item, record);
                if (!tmdbId.HasValue)
                {
                    _logger.Debug("STRM Guard: 缺 TmdbId，先跑刮削再补图 - {0}", item.Path);
                    continue;
                }

                handled++;

                try
                {
                    var movie = await client.GetMovieAsync(tmdbId.Value, cfg.TmdbLanguage, cfg.TmdbFallbackLanguage, cancellationToken)
                        .ConfigureAwait(false);

                    if (movie == null)
                    {
                        continue;
                    }

                    var dir = Path.GetDirectoryName(item.Path);
                    if (string.IsNullOrEmpty(dir))
                    {
                        continue;
                    }

                    var baseName = Path.GetFileNameWithoutExtension(item.Path);
                    var images = new List<ItemImageInfo>(item.ImageInfos ?? new ItemImageInfo[0]);
                    var added = false;

                    if (!string.IsNullOrWhiteSpace(movie.poster_path))
                    {
                        var posterUrl = TmdbClient.ImageUrl(cfg.PosterSize, movie.poster_path);
                        var posterPath = Path.Combine(dir, "poster.jpg");
                        if (await ArtworkDownloader.SaveAsync(_httpClient, _logger, posterUrl, posterPath, cfg.OverwriteExistingPoster, cancellationToken)
                                .ConfigureAwait(false) || File.Exists(posterPath))
                        {
                            images.Add(NewImage(posterPath, ImageType.Primary));
                            added = true;
                        }

                        // 顺手给一份「名字-poster.jpg」，多版本目录里各版本都能对上
                        await ArtworkDownloader.SaveAsync(_httpClient, _logger, posterUrl,
                            Path.Combine(dir, baseName + "-poster.jpg"), cfg.OverwriteExistingPoster, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (!string.IsNullOrWhiteSpace(movie.backdrop_path))
                    {
                        var fanartUrl = TmdbClient.ImageUrl(cfg.BackdropSize, movie.backdrop_path);
                        var fanartPath = Path.Combine(dir, "fanart.jpg");
                        if (await ArtworkDownloader.SaveAsync(_httpClient, _logger, fanartUrl, fanartPath, cfg.OverwriteExistingPoster, cancellationToken)
                                .ConfigureAwait(false) || File.Exists(fanartPath))
                        {
                            if (!images.Any(i => i.Type == ImageType.Backdrop))
                            {
                                images.Add(NewImage(fanartPath, ImageType.Backdrop));
                                added = true;
                            }
                        }
                    }

                    if (!added)
                    {
                        continue;
                    }

                    _itemRepository.SaveImages(item.InternalId, images.ToArray());
                    item.ImageInfos = images.ToArray();
                    item.UpdateToRepository(ItemUpdateType.ImageUpdate);

                    filled++;
                    _logger.Info("STRM Guard: 已补图 {0}", item.Path);
                }
                catch (RiskControlException ex)
                {
                    _logger.Warn("STRM Guard: 补图暂停（{0}）", ex.Message);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    record.LastError = ex.Message;
                    _logger.Warn("STRM Guard: 补图失败 {0} - {1}", item.Path, ex.Message);
                }

                progress.Report(100.0 * handled / Math.Min(cap, targets.Count));
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }

            state.Save();
            _logger.Info("STRM Guard: 海报补齐结束，补 {0} 个", filled);
        }

        private static bool HasPrimaryImage(BaseItem item)
        {
            var images = item.ImageInfos;
            return images != null && images.Any(i => i != null && i.Type == ImageType.Primary);
        }

        private static int? ReadTmdbId(BaseItem item, StrmRecord record)
        {
            try
            {
                string value;
                if (item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out value))
                {
                    int parsed;
                    if (int.TryParse(value, out parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch (Exception)
            {
            }

            if (record != null && !string.IsNullOrWhiteSpace(record.TmdbId))
            {
                int parsed;
                if (int.TryParse(record.TmdbId, out parsed))
                {
                    return parsed;
                }
            }

            return null;
        }

        private static ItemImageInfo NewImage(string path, ImageType type)
        {
            return new ItemImageInfo
            {
                Path = path,
                Type = type,
                DateModified = DateTimeOffset.UtcNow,
                Width = 0,
                Height = 0
            };
        }
    }
}
