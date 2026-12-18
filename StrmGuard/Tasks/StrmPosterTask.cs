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
            progress = StrmGuard.Core.ProgressThrottle.Wrap(progress);

            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.PluginDataFolder);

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
                _logger.Info("STRM Guard: 电影没有缺图条目");

                // 0.1.30：以前这里直接 return，于是「只有剧集缺海报」的库永远补不上。
                var onlySeries = await FillSeriesPostersAsync(client, cfg, state, capOf(cfg), cancellationToken)
                    .ConfigureAwait(false);
                if (onlySeries > 0)
                {
                    _logger.Info("STRM Guard: 剧集补图 {0} 部（电影无缺图）", onlySeries);
                }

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

            // 剧集（Series）的主图与背景：刮削任务按「剧集刮削范围」走，这里再给一条纯补图的兜底路径
            var seriesFilled = await FillSeriesPostersAsync(client, cfg, state, capOf(cfg), cancellationToken)
                .ConfigureAwait(false);
            if (seriesFilled > 0)
            {
                _logger.Info("STRM Guard: 剧集补图 {0} 部", seriesFilled);
            }
        }

        private static int capOf(PluginConfiguration cfg)
        {
            return cfg.PosterFillPerRun < 1 ? 100 : cfg.PosterFillPerRun;
        }

        /// <summary>
        /// 给缺主图的剧集补 poster.jpg + fanart.jpg 并登记进库。
        /// 只认已有的 TMDB id（ProviderIds / 状态记录 / tvshow.nfo），不搜索、不猜 —— 搜索归刮削任务。
        /// </summary>
        private async Task<int> FillSeriesPostersAsync(
            TmdbClient client,
            PluginConfiguration cfg,
            StrmStateStore state,
            int budget,
            CancellationToken cancellationToken)
        {
            List<BaseItem> seriesList;
            try
            {
                seriesList = StrmLibraryHelper.GetSeriesItems(_libraryManager);
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: 剧集补图取列表失败 - {0}", ex.Message);
                return 0;
            }

            if (seriesList == null || seriesList.Count == 0)
            {
                return 0;
            }

            var filled = 0;

            foreach (var series in seriesList)
            {
                if (cancellationToken.IsCancellationRequested || filled >= budget)
                {
                    break;
                }

                if (series == null)
                {
                    continue;
                }

                var dir = series.Path ?? "";
                if (dir.Length == 0 || !Directory.Exists(dir))
                {
                    continue;
                }

                if (HasPrimaryImage(series) || File.Exists(Path.Combine(dir, "poster.jpg")))
                {
                    continue;
                }

                var record = state.GetOrAdd(series.Path);
                var tmdbId = ReadSeriesTmdbId(series, record);
                if (!tmdbId.HasValue)
                {
                    continue;
                }

                try
                {
                    var tv = await client.GetTvAsync(tmdbId.Value, cfg.TmdbLanguage, cancellationToken)
                        .ConfigureAwait(false);

                    if (tv == null)
                    {
                        continue;
                    }

                    var images = new List<ItemImageInfo>(series.ImageInfos ?? new ItemImageInfo[0]);
                    var added = false;

                    if (!string.IsNullOrWhiteSpace(tv.poster_path))
                    {
                        var posterPath = Path.Combine(dir, "poster.jpg");
                        if (await ArtworkDownloader.SaveAsync(_httpClient, _logger,
                                TmdbClient.ImageUrl(cfg.PosterSize, tv.poster_path), posterPath,
                                cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false)
                            || File.Exists(posterPath))
                        {
                            if (!images.Any(i => i != null && i.Type == ImageType.Primary))
                            {
                                images.Add(NewImage(posterPath, ImageType.Primary));
                                added = true;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(tv.backdrop_path))
                    {
                        var fanartPath = Path.Combine(dir, "fanart.jpg");
                        if (await ArtworkDownloader.SaveAsync(_httpClient, _logger,
                                TmdbClient.ImageUrl(cfg.BackdropSize, tv.backdrop_path), fanartPath,
                                cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false)
                            || File.Exists(fanartPath))
                        {
                            if (!images.Any(i => i != null && i.Type == ImageType.Backdrop))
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

                    if (_itemRepository != null && series.InternalId > 0)
                    {
                        _itemRepository.SaveImages(series.InternalId, images.ToArray());
                        series.ImageInfos = images.ToArray();
                        series.UpdateToRepository(ItemUpdateType.ImageUpdate);
                    }

                    filled++;
                    _logger.Info("STRM Guard: 已补剧集图 {0}", series.Path);
                }
                catch (RiskControlException ex)
                {
                    _logger.Warn("STRM Guard: 剧集补图暂停（{0}）", ex.Message);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    record.LastError = ex.Message;
                    _logger.Warn("STRM Guard: 剧集补图失败 {0} - {1}", series.Path, ex.Message);
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }

            state.Save();
            return filled;
        }

        /// <summary>剧集的 TMDB id：库里的 ProviderIds → 状态记录 → 本地 tvshow.nfo。</summary>
        private static int? ReadSeriesTmdbId(BaseItem series, StrmRecord record)
        {
            try
            {
                string value;
                if (series.ProviderIds != null && series.ProviderIds.TryGetValue("Tmdb", out value))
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

            var dir = series.Path;
            if (string.IsNullOrWhiteSpace(dir))
            {
                return null;
            }

            var nfo = Path.Combine(dir, "tvshow.nfo");
            try
            {
                if (!File.Exists(nfo))
                {
                    return null;
                }

                var text = File.ReadAllText(nfo);
                var match = System.Text.RegularExpressions.Regex.Match(text, @"<tmdbid>\s*(\d+)\s*</tmdbid>");
                if (match.Success)
                {
                    int parsed;
                    if (int.TryParse(match.Groups[1].Value, out parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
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
