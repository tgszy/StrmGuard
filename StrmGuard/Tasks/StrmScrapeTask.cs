using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Scrape;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 中文刮削：文件名解析 → TMDB 搜索 → 落 NFO + 海报/背景图 → 通知 Emby 读取本地元数据。
    /// 直接落盘而不是走 Emby 的远程刮削，好处是：不动 BT/网盘，不受 Emby 刮削器语言配置影响，
    /// 而且 NFO 可以版本化，换库不用重刮。
    /// </summary>
    public class StrmScrapeTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IFileSystem _fileSystem;
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;

        public StrmScrapeTask(
            ILogger logger,
            IHttpClient httpClient,
            IJsonSerializer jsonSerializer,
            IFileSystem fileSystem,
            ILibraryManager libraryManager,
            ISessionManager sessionManager)
        {
            _logger = logger;
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _fileSystem = fileSystem;
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
        }

        public string Name
        {
            get { return "STRM 中文刮削"; }
        }

        public string Key
        {
            get { return "StrmGuardScrape"; }
        }

        public string Description
        {
            get { return "用 TMDB 中文数据为 STRM 条目生成 NFO 与海报，写完通知 Emby 读取本地元数据。"; }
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
                    IntervalTicks = TimeSpan.FromHours(1).Ticks,
                    MaxRuntimeTicks = TimeSpan.FromHours(2).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var cfg = Plugin.Settings;
            var runtime = StrmGuardRuntime.Current;
            runtime.Attach(_logger, Plugin.Instance == null ? null : Plugin.Instance.DataFolderPath);

            if (!cfg.EnableScrape)
            {
                _logger.Info("STRM Guard: 刮削已关闭，跳过");
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.TmdbApiKey))
            {
                _logger.Warn("STRM Guard: 未配置 TMDB API Key，刮削跳过");
                return;
            }

            string skipReason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out skipReason))
            {
                _logger.Info("STRM Guard: 刮削跳过（{0}）", skipReason);
                return;
            }

            var stateStore = runtime.State;
            var client = new TmdbClient(_httpClient, _jsonSerializer, _logger);

            var items = StrmLibraryHelper.GetStrmItems(_libraryManager)
                .Where(i =>
                {
                    var record = stateStore.Get(i.Path);
                    return record == null || record.LastScrapeUtcTicks == 0;
                })
                .ToList();

            if (items.Count == 0)
            {
                progress.Report(100);
                return;
            }

            _logger.Info("STRM Guard: 待刮削 {0} 个", items.Count);
            var perMinute = cfg.ScrapePerMinute < 1 ? 1 : cfg.ScrapePerMinute;
            var intervalMs = (int)Math.Ceiling(60000.0 / perMinute);

            var done = 0;
            foreach (var item in items)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var record = stateStore.GetOrAdd(item.Path);

                try
                {
                    var ok = await ScrapeOneAsync(client, item, cfg, record, cancellationToken).ConfigureAwait(false);
                    if (ok)
                    {
                        record.LastScrapeUtcTicks = StrmRecord.Now;
                        stateStore.Save();

                        await NotifyEmbyAsync(item, cfg, cancellationToken).ConfigureAwait(false);
                        _logger.Info("STRM Guard: 刮削完成 {0}", item.Path);
                    }
                    else
                    {
                        // 没搜到也记一次，避免每轮都去 TMDB 白跑；可通过配置页“重置刮削标记”重试
                        record.LastError = "TMDB 未匹配";
                        stateStore.Save();
                    }
                }
                catch (RiskControlException ex)
                {
                    _logger.Warn("STRM Guard: 刮削暂停（{0}）", ex.Message);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    record.LastError = ex.Message;
                    stateStore.Save();
                    _logger.Warn("STRM Guard: 刮削失败 {0} - {1}", item.Path, ex.Message);
                }

                done++;
                progress.Report(100.0 * done / items.Count);
                await Task.Delay(intervalMs, cancellationToken).ConfigureAwait(false);
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 刮削结束，处理 {0} 个", done);
        }

        private async Task<bool> ScrapeOneAsync(
            TmdbClient client,
            MediaBrowser.Controller.Entities.BaseItem item,
            PluginConfiguration cfg,
            StrmRecord record,
            CancellationToken cancellationToken)
        {
            var parsed = NameParser.Parse(item.Path);
            if (string.IsNullOrWhiteSpace(parsed.Title))
            {
                return false;
            }

            if (parsed.IsEpisode)
            {
                var shows = await client.SearchTvAsync(parsed.Title, cfg.TmdbLanguage, cancellationToken).ConfigureAwait(false);
                var show = PickBest(shows, parsed.Title);
                if (show == null)
                {
                    return false;
                }

                var season = parsed.Season ?? 1;
                var episode = parsed.Episode ?? 1;
                var detail = await client.GetEpisodeAsync(show.id, season, episode, cfg.TmdbLanguage, cancellationToken)
                    .ConfigureAwait(false);

                if (detail == null)
                {
                    return false;
                }

                if (cfg.WriteNfo)
                {
                    int? year = null;
                    if (!string.IsNullOrWhiteSpace(show.DisplayDate) && show.DisplayDate.Length >= 4)
                    {
                        int y;
                        if (int.TryParse(show.DisplayDate.Substring(0, 4), out y))
                        {
                            year = y;
                        }
                    }

                    var xml = NfoWriter.BuildEpisodeNfo(show.DisplayTitle, year, detail);
                    NfoWriter.WriteSiblingNfo(item.Path, xml, cfg.OverwriteExistingNfo, false);
                }

                record.TmdbId = show.id.ToString();
                record.Status = "ok";
                return true;
            }

            var movies = await client.SearchMovieAsync(parsed.Title, parsed.Year, cfg.TmdbLanguage, cancellationToken)
                .ConfigureAwait(false);

            if ((movies == null || movies.Count == 0) && parsed.Year.HasValue)
            {
                movies = await client.SearchMovieAsync(parsed.Title, null, cfg.TmdbLanguage, cancellationToken)
                    .ConfigureAwait(false);
            }

            var movie = PickBest(movies, parsed.Title);
            if (movie == null)
            {
                return false;
            }

            var movieDetail = await client.GetMovieAsync(movie.id, cfg.TmdbLanguage, cfg.TmdbFallbackLanguage, cancellationToken)
                .ConfigureAwait(false);

            if (movieDetail == null)
            {
                return false;
            }

            if (cfg.WriteNfo)
            {
                var xml = NfoWriter.BuildMovieNfo(movieDetail);
                NfoWriter.WriteSiblingNfo(item.Path, xml, cfg.OverwriteExistingNfo, true);
            }

            if (cfg.DownloadImages)
            {
                await DownloadArtworkAsync(movieDetail, item.Path, cfg, cancellationToken).ConfigureAwait(false);
            }

            record.TmdbId = movie.id.ToString();
            record.Status = "ok";
            return true;
        }

        private async Task DownloadArtworkAsync(TmdbMovie movie, string strmPath, PluginConfiguration cfg, CancellationToken cancellationToken)
        {
            var dir = Path.GetDirectoryName(strmPath);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            var baseName = Path.GetFileNameWithoutExtension(strmPath);

            var poster = TmdbClient.ImageUrl(cfg.PosterSize, movie.poster_path);
            if (!string.IsNullOrWhiteSpace(poster))
            {
                await SaveImageAsync(poster, Path.Combine(dir, "poster.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                await SaveImageAsync(poster, Path.Combine(dir, baseName + "-poster.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
            }

            var backdrop = TmdbClient.ImageUrl(cfg.BackdropSize, movie.backdrop_path);
            if (!string.IsNullOrWhiteSpace(backdrop))
            {
                await SaveImageAsync(backdrop, Path.Combine(dir, "fanart.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                await SaveImageAsync(backdrop, Path.Combine(dir, baseName + "-fanart.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task SaveImageAsync(string url, string path, bool overwrite, CancellationToken cancellationToken)
        {
            try
            {
                if (!overwrite && File.Exists(path))
                {
                    return;
                }

                var options = new HttpRequestOptions
                {
                    Url = url,
                    TimeoutMs = 30000,
                    UserAgent = "StrmGuard/0.1 (Emby plugin)",
                    EnableHttpCompression = false
                };

                using (var response = await StrmGuardRuntime.Current.Governor
                    .SendAsync(_httpClient, options, "GET", cancellationToken).ConfigureAwait(false))
                {
                    if (response == null || response.Content == null)
                    {
                        return;
                    }

                    using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await response.Content.CopyToAsync(file).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 图片下载失败 {0} - {1}", url, ex.Message);
            }
        }

        private TmdbSearchItem PickBest(List<TmdbSearchItem> candidates, string wantedTitle)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return null;
            }

            var normalized = Normalize(wantedTitle);

            var exact = candidates.FirstOrDefault(c => Normalize(c.DisplayTitle) == normalized);
            if (exact != null)
            {
                return exact;
            }

            var contains = candidates.FirstOrDefault(c =>
                Normalize(c.DisplayTitle).Contains(normalized) || normalized.Contains(Normalize(c.DisplayTitle)));
            if (contains != null)
            {
                return contains;
            }

            return candidates.OrderByDescending(c => c.popularity).First();
        }

        private static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            var chars = value.Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '：' && c != '-' && c != '·')
                .ToArray();
            return new string(chars).ToLowerInvariant();
        }

        private async Task NotifyEmbyAsync(MediaBrowser.Controller.Entities.BaseItem item, PluginConfiguration cfg, CancellationToken cancellationToken)
        {
            try
            {
                var options = new MetadataRefreshOptions(_fileSystem)
                {
                    ReplaceAllMetadata = false,
                    MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ReplaceAllImages = false,
                    EnableRemoteContentProbe = false,
                    EnableThumbnailImageExtraction = false,
                    Recursive = false
                };

                await item.RefreshMetadata(options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 通知 Emby 刷新失败 {0} - {1}", item.Path, ex.Message);
            }
        }
    }
}
