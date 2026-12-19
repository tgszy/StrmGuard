using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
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
        private readonly IItemRepository _itemRepository;
        private readonly IApplicationHost _appHost;
        private readonly IProviderManager _providerManager;

        // 0.1.24：豆瓣本地缓存的命中统计，一轮结束打一行日志，方便判断缓存有没有真的生效。
        private int _doubanCacheHits;

        // 0.1.24：被「占位」拦住的请求数（豆瓣确实没这个条目，不再重复问）。
        private int _doubanMissSkip;

        // 0.1.25：豆瓣排障——本轮真正打网络失败的次数 / 豆瓣明确没有的次数。
        private int _doubanFailures;

        // 0.1.29：两级限速器（滑动窗口），并发跑的时候靠它们压总量
        private RateGate _scrapeGate;
        private RateGate _doubanGate;
        private int _doubanNoMatch;

        // 0.1.25：一轮内只打一次「豆瓣熔断」日志。
        private bool _doubanBreakerLogged;

        // 0.1.30：剧集组（绝对集号）映射缓存，按 TMDB 剧集 id 存，一轮内同一部剧只拉一次。
        private readonly Dictionary<int, List<TmdbEpisode>> _episodeGroupCache =
            new Dictionary<int, List<TmdbEpisode>>();

        private readonly object _episodeGroupSync = new object();

        /// <summary>
        /// 元数据刮削语言：按勾选顺序当优先级。搜索只用第一个；
        /// 详情会按顺序问下去，取第一个有简介（overview 非空）的结果。
        /// </summary>
        public static List<string> Languages(PluginConfiguration cfg)
        {
            var list = (cfg == null ? "" : cfg.ScrapeLanguages ?? "")
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (list.Count == 0 && cfg != null)
            {
                if (!string.IsNullOrWhiteSpace(cfg.TmdbLanguage)) { list.Add(cfg.TmdbLanguage.Trim()); }
                if (!string.IsNullOrWhiteSpace(cfg.TmdbFallbackLanguage) &&
                    !list.Contains(cfg.TmdbFallbackLanguage.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(cfg.TmdbFallbackLanguage.Trim());
                }
            }

            if (list.Count == 0) { list.Add("zh-CN"); }
            return list;
        }

        private static string Lang(PluginConfiguration cfg)
        {
            return Languages(cfg)[0];
        }

        /// <summary>语言优先级里的第二选择，用作电影详情的兜底语言。</summary>
        private static string FallbackLanguage(PluginConfiguration cfg)
        {
            var list = Languages(cfg);
            return list.Count > 1 ? list[1] : (cfg.TmdbFallbackLanguage ?? "en-US");
        }

        private static string[] SeriesScopes(PluginConfiguration cfg)
        {
            return (cfg == null ? "" : cfg.ScrapeSeriesScopes ?? "")
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().ToLowerInvariant())
                .Where(s => s.Length > 0)
                .Distinct()
                .ToArray();
        }

        public StrmScrapeTask(
            ILogger logger,
            IHttpClient httpClient,
            IJsonSerializer jsonSerializer,
            IFileSystem fileSystem,
            ILibraryManager libraryManager,
            ISessionManager sessionManager,
            IItemRepository itemRepository,
            IApplicationHost appHost,
            IProviderManager providerManager)
        {
            _logger = logger;
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _fileSystem = fileSystem;
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
            _itemRepository = itemRepository;
            _appHost = appHost;
            _providerManager = providerManager;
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
            get { return "用 TMDB 中文数据补简介、标题与海报（可回退豆瓣），按开关决定是否写 NFO，写完通知 Emby 读取本地元数据。"; }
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

            if (!cfg.EnableScrape)
            {
                _logger.Info("STRM Guard: 刮削已关闭，跳过");
                return;
            }

            if (ApiKeyPool.Effective(cfg.TmdbKeyPoolEnabled, cfg.TmdbApiKey, cfg.TmdbApiKeys).Length == 0)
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

            // 0.1.24：计数器每轮清零，日志里的数字只代表这一轮
            _doubanCacheHits = 0;
            _doubanMissSkip = 0;
            _doubanFailures = 0;
            _doubanNoMatch = 0;
            _doubanBreakerLogged = false;

            // 0.1.29：限速器按轮建，配额每轮重置（不再靠每条固定 sleep）
            // 0.1.31：改成「配置没变就复用」——电影阶段与剧集阶段必须共用同一个令牌桶，
            // 以前两段各 new 一个，实际出站速率是设定值的 2 倍，调大 ScrapePerMinute 最容易撞 429。
            _scrapeGate = EnsureGate(_scrapeGate, cfg.ScrapePerMinute);
            _doubanGate = EnsureGate(_doubanGate, cfg.DoubanPerMinute < 1 ? 6 : cfg.DoubanPerMinute);

            // 0.1.21：把「代理服务器」的作用范围铺到 Emby 内置元数据获取器。
            // 之后 Emby 原生的 TheMovieDb 刮削（简介/演员/季海报）也会走代理，不再全是直连报错。
            Proxy.ProviderProxy.Apply(_appHost, _providerManager, _logger, "scrape");

            // ---- 0.1.20：剧集（Series）这一层先刮 ----
            // Emby 自带的 TheMovieDb 元数据获取器在墙内直连不通（日志里全是 "Error in TheMovieDb"），
            // 所以剧集海报/元数据只能由插件自己走代理取；Series 阶段用独立预算，不抢 strm 的名额。
            await ScrapeSeriesAsync(client, cfg, stateStore, progress, cancellationToken).ConfigureAwait(false);

            var items = new List<MediaBrowser.Controller.Entities.BaseItem>();
            var localSkip = 0;
            var episodeSkip = 0;

            foreach (var candidate in StrmLibraryHelper.GetStrmItems(_libraryManager))
            {
                // 剧集文件（SxxExx / 第N集 / Season 目录）不归「电影」这条路管：
                // 否则会把每集当电影去查 TMDB，还往剧集目录里写 movie 版 .nfo，污染剧集元数据。
                if (LooksLikeEpisode(candidate))
                {
                    episodeSkip++;
                    continue;
                }

                var record = stateStore.Get(candidate.Path);
                if (record != null && record.LastScrapeUtcTicks != 0)
                {
                    continue;
                }

                // 本地已经刮过（同目录已有同名 .nfo），就不再花 TMDB 配额重刮一次；
                // 这一条同时解决「换了库目录、状态记录对不上路径」导致的整库重刮。
                if (cfg.ScrapeSkipLocalNfo && HasLocalNfo(candidate.Path))
                {
                    var exist = stateStore.GetOrAdd(candidate.Path);
                    exist.LastScrapeUtcTicks = StrmRecord.Now;
                    exist.LastError = "本地已有 NFO，跳过";
                    localSkip++;
                    continue;
                }

                items.Add(candidate);
            }

            if (episodeSkip > 0)
            {
                _logger.Info("STRM Guard: 跳过 {0} 个剧集文件（SxxExx / 第N集，归剧集刮削管，不按电影刮）", episodeSkip);
            }

            if (localSkip > 0)
            {
                stateStore.Save();
                _logger.Info("STRM Guard: 本地已有 NFO 跳过 {0} 个（不重复刮削）", localSkip);
            }

            if (_doubanCacheHits > 0 || _doubanMissSkip > 0 || _doubanFailures > 0 || _doubanNoMatch > 0)
            {
                _logger.Info("STRM Guard: 豆瓣缓存命中 {0} 次、占位跳过 {1} 次、豆瓣明确无匹配 {2} 次、请求失败 {3} 次（命中即零请求，省豆瓣流控）",
                    _doubanCacheHits, _doubanMissSkip, _doubanNoMatch, _doubanFailures);
            }

            if (items.Count == 0)
            {
                progress.Report(100);
                return;
            }

            _logger.Info("STRM Guard: 待刮削 {0} 个", items.Count);

            // 每轮上限：把「一次跑多久」变成可控数字，而不是靠 2 小时硬超时兜底
            var maxPerRun = cfg.ScrapeMaxPerRun < 1 ? 200 : cfg.ScrapeMaxPerRun;
            if (items.Count > maxPerRun)
            {
                _logger.Info("STRM Guard: 本轮只刮 {0} 个（上限 ScrapeMaxPerRun={1}，剩余 {2} 个下轮继续）",
                    maxPerRun, maxPerRun, items.Count - maxPerRun);
                items = items.Take(maxPerRun).ToList();
            }

            // 剧集阶段复用同一个令牌桶：电影 + 剧集合起来才是 ScrapePerMinute 的真实额度
            _scrapeGate = EnsureGate(_scrapeGate, cfg.ScrapePerMinute);
            _doubanGate = EnsureGate(_doubanGate, cfg.DoubanPerMinute < 1 ? 6 : cfg.DoubanPerMinute);

            // 0.1.29：并发刮削。以前是「串行 + 每条 sleep(60000/ScrapePerMinute)」，
            // 实测 20 秒/条，470 条要两个多小时；瓶颈其实不是带宽，是排队等配额。
            // 现在并发跑，配额交给 RateGate 的滑动窗口统一裁决，总速率仍受 ScrapePerMinute 约束。
            var concurrency = cfg.ScrapeConcurrency < 1 ? 1 : cfg.ScrapeConcurrency;
            if (concurrency > items.Count)
            {
                concurrency = items.Count < 1 ? 1 : items.Count;
            }

            var done = 0;
            var riskStop = 0;

            if (concurrency > 1)
            {
                _logger.Info("STRM Guard: 本轮并发 {0} 条，限速 {1} 条/分钟（电影+剧集共用同一配额）", concurrency, cfg.ScrapePerMinute < 1 ? 1 : cfg.ScrapePerMinute);
            }

            using (var seats = new SemaphoreSlim(concurrency, concurrency))
            {
                var running = new List<Task>();

                foreach (var item in items)
                {
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref riskStop) != 0)
                    {
                        break;
                    }

                    await seats.WaitAsync(cancellationToken).ConfigureAwait(false);

                    var current = item;
                    running.Add(Task.Run(async () =>
                    {
                        try
                        {
                            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref riskStop) != 0)
                            {
                                return;
                            }

                            await _scrapeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

                            var record = stateStore.GetOrAdd(current.Path);

                            try
                            {
                                var ok = await ScrapeOneAsync(client, current, cfg, record, cancellationToken).ConfigureAwait(false);
                                if (ok)
                                {
                                    record.LastScrapeUtcTicks = StrmRecord.Now;
                                    stateStore.MarkDirty();

                                    await NotifyEmbyAsync(current, cfg, cancellationToken).ConfigureAwait(false);
                                    _logger.Info("STRM Guard: 刮削完成 {0}", current.Path);
                                }
                                else
                                {
                                    // 没搜到也记一次，避免每轮都去 TMDB 白跑；可通过配置页“重置刮削标记”重试。
                                    // 0.1.19 起连「时间戳」一起落盘：否则这类命名解析不出来/中文名搜不到的条目
                                    // 每轮都会重新进队列，白烧配额（实测 193 条动漫单集一直重复请求）。
                                    record.LastError = "TMDB 未匹配";
                                    record.LastScrapeUtcTicks = StrmRecord.Now;
                                    stateStore.MarkDirty();
                                }
                            }
                            catch (RiskControlException ex)
                            {
                                Interlocked.Exchange(ref riskStop, 1);
                                _logger.Warn("STRM Guard: 刮削暂停（{0}）", ex.Message);
                            }
                            catch (OperationCanceledException)
                            {
                                Interlocked.Exchange(ref riskStop, 1);
                            }
                            catch (Exception ex)
                            {
                                record.LastError = ex.Message;
                                stateStore.MarkDirty();
                                _logger.Warn("STRM Guard: 刮削失败 {0} - {1}", current.Path, ex.Message);
                            }

                            var handled = Interlocked.Increment(ref done);
                            // 每处理一条只检查「该不该落盘」，真正写盘最多 20 秒一次；
                            // 循环结束后还会无条件存一次，保证最后几条不丢。
                            stateStore.SaveIfDue(20000);
                            progress.Report(100.0 * handled / items.Count);
                        }
                        finally
                        {
                            seats.Release();
                        }
                    }, cancellationToken));
                }

                try
                {
                    await Task.WhenAll(running).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 刮削结束，处理 {0} 个", done);
        }

        /// <summary>
        /// 剧集是否落在「剧集刮削范围」内。多选时是「或」关系：命中任意一条就刮。
        /// 勾什么刮什么：一个都不勾就一部都不刮（不再退回「只刮没海报的」）。
        /// </summary>
        /// <summary>同一个令牌桶复用：配置里的每分钟上限变了才重建（跨阶段共享配额）。</summary>
        private static RateGate EnsureGate(RateGate gate, int perMinute)
        {
            var want = perMinute < 1 ? 1 : perMinute;
            if (gate == null || gate.PerMinute != want)
            {
                return new RateGate(want);
            }

            return gate;
        }

        private bool SeriesInScope(BaseItem series, string[] scopes)
        {
            if (scopes == null || scopes.Length == 0)
            {
                return false;
            }

            var dir = series.Path ?? "";
            var images = series.ImageInfos ?? new ItemImageInfo[0];
            var hasPoster = images.Any(i => i != null && i.Type == ImageType.Primary) ||
                            (dir.Length > 0 && (File.Exists(Path.Combine(dir, "poster.jpg")) ||
                                                File.Exists(Path.Combine(dir, "folder.jpg")) ||
                                                File.Exists(Path.Combine(dir, "poster.png"))));
            var hasThumb = images.Any(i => i != null && i.Type == ImageType.Thumb) ||
                           (dir.Length > 0 && (File.Exists(Path.Combine(dir, "thumb.jpg")) ||
                                               File.Exists(Path.Combine(dir, "landscape.jpg"))));
            // 0.1.31：艺术图 = 背景图 fanart / backdrop（插件会真的去 TMDB 下这张图，所以这项不会永远命中）
            var hasArt = images.Any(i => i != null && i.Type == ImageType.Backdrop) ||
                         (dir.Length > 0 && (File.Exists(Path.Combine(dir, "fanart.jpg")) ||
                                             File.Exists(Path.Combine(dir, "backdrop.jpg")) ||
                                             File.Exists(Path.Combine(dir, "art.jpg")) ||
                                             File.Exists(Path.Combine(dir, "fanart.png"))));
            var overview = (series.Overview ?? "").Trim();
            if (overview.Length == 0)
            {
                // 库查询默认不带 Overview，本地有 tvshow.nfo 时直接读 plot 兜底
                overview = ReadNfoPlot(Path.Combine(dir, "tvshow.nfo"));
            }
            var hasOverview = overview.Length > 0;
            var hasZhOverview = hasOverview && Regex.IsMatch(overview, "[\u4e00-\u9fff]");

            foreach (var scope in scopes)
            {
                switch (scope)
                {
                    case "noimage":
                        if (!hasPoster) { return true; }
                        break;
                    case "nothumb":
                        if (!hasThumb) { return true; }
                        break;
                    case "noart":
                        if (!hasArt) { return true; }
                        break;
                    case "nooverview":
                        if (!hasOverview) { return true; }
                        break;
                    case "nozhoverview":
                        if (!hasZhOverview) { return true; }
                        break;
                    case "defaultepisodetitle":
                        if (HasDefaultEpisodeTitle(series)) { return true; }
                        break;
                    case "all":
                        return true;
                }
            }

            return false;
        }

        /// <summary>库里没简介但本地 tvshow.nfo 有：直接把 plot 写回 Emby（不联网、不占配额）。</summary>
        private bool BackfillOverviewFromNfo(BaseItem series)
        {
            try
            {
                if (series == null || series.InternalId <= 0) { return false; }
                if (!string.IsNullOrWhiteSpace(series.Overview)) { return false; }
                var dir = series.Path;
                if (string.IsNullOrWhiteSpace(dir)) { return false; }
                var plot = ReadNfoPlot(Path.Combine(dir, "tvshow.nfo"));
                if (string.IsNullOrWhiteSpace(plot)) { return false; }
                series.Overview = plot;
                series.UpdateToRepository(ItemUpdateType.MetadataEdit);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 简介回填失败 {0} - {1}", series.Path, ex.Message);
                return false;
            }
        }

        /// <summary>从本地 tvshow.nfo 里读 &lt;plot&gt;（库查询不带 Overview 时的兜底）。</summary>
        private static string ReadNfoPlot(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { return ""; }

                var text = File.ReadAllText(path);
                var m = Regex.Match(text, @"<plot>\s*(.*?)\s*</plot>", RegexOptions.Singleline);
                return m.Success ? m.Groups[1].Value.Trim() : "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>该剧下的集标题还是默认值（Episode 1 / 第1集 / 等于文件名）时返回 true。</summary>
        private bool HasDefaultEpisodeTitle(BaseItem series)
        {
            try
            {
                var episodes = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ParentIds = new[] { series.InternalId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Episode" },
                    Limit = 3
                });

                foreach (var ep in episodes)
                {
                    if (ep == null) { continue; }

                    var name = (ep.Name ?? "").Trim();
                    if (name.Length == 0) { return true; }
                    if (Regex.IsMatch(name, @"^(Episode|Ep|E)\s*\d+$", RegexOptions.IgnoreCase)) { return true; }
                    if (Regex.IsMatch(name, @"^第?\s*\d+\s*[集话話]$")) { return true; }

                    var stem = string.IsNullOrWhiteSpace(ep.Path)
                        ? null
                        : Path.GetFileNameWithoutExtension(ep.Path);
                    if (stem != null && string.Equals(name, stem.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 判断默认集标题失败 {0} - {1}", series.Path, ex.Message);
            }

            return false;
        }

        /// <summary>
        /// 剧集（Series）刮削：搜 TMDB → 写 tvshow.nfo → 下 poster/fanart → 直接记进库。
        /// 单独一轮，上限 ScrapeSeriesPerRun（默认 60），失败/未匹配也落时间戳，不会每轮重复烧配额。
        /// </summary>
        private async Task ScrapeSeriesAsync(
            TmdbClient client,
            PluginConfiguration cfg,
            StrmStateStore stateStore,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            List<BaseItem> all;
            try
            {
                all = StrmLibraryHelper.GetSeriesItems(_libraryManager);
            }
            catch (Exception ex)
            {
                _logger.Warn("STRM Guard: 取剧集列表失败 - {0}", ex.Message);
                return;
            }

            if (all.Count == 0)
            {
                _logger.Info("STRM Guard: 没有剧集条目，跳过 Series 刮削");
                return;
            }

            var todo = new List<BaseItem>();
            var scopes = SeriesScopes(cfg);
            var outOfScope = 0;
            var backfilled = 0;
            var retried = 0;

            foreach (var series in all)
            {
                // 老条目只有 tvshow.nfo、Emby 库里简介是空的：先把文件里的简介灌回库，不花 TMDB 配额
                if (BackfillOverviewFromNfo(series)) { backfilled++; }

                if (scopes.Length == 0) { continue; }

                // 0.1.30 修：判断顺序反过来 —— 「勾什么、缺什么」优先于「刮过就不再刮」。
                // 旧版只要 rec.LastScrapeUtcTicks != 0 就 continue，于是「上次没搜到 / 上次 TMDB 就没给海报」
                // 的剧集，之后不管勾多少次「缺海报」都永不重试 —— 媒体库里一张海报都没有就是这么卡出来的。
                if (!SeriesInScope(series, scopes))
                {
                    outOfScope++;
                    continue;
                }

                var rec = stateStore.Get(series.Path);
                if (rec != null && rec.LastScrapeUtcTicks != 0)
                {
                    // 仍然缺 → 按退避时间重试，别每轮都去撞同一个不存在的图；0 = 不重试
                    var retryHours = cfg.ScrapeSeriesRetryHours;
                    if (retryHours <= 0)
                    {
                        continue;
                    }

                    var last = new DateTime(rec.LastScrapeUtcTicks, DateTimeKind.Utc);
                    if (DateTime.UtcNow - last < TimeSpan.FromHours(retryHours))
                    {
                        continue;
                    }

                    retried++;
                }

                todo.Add(series);
            }

            if (retried > 0)
            {
                _logger.Info("STRM Guard: {0} 部剧之前刮过但仍缺范围内的图/简介，按退避 {1} 小时重试",
                    retried, cfg.ScrapeSeriesRetryHours);
            }

            if (backfilled > 0)
            {
                _logger.Info("STRM Guard: 从本地 tvshow.nfo 回填简介 {0} 部（Emby 后台之前是空的）", backfilled);
            }

            if (scopes.Length == 0)
            {
                _logger.Info("STRM Guard: 剧集刮削范围一个都没勾，本轮不刮剧集（勾什么刮什么）");
                return;
            }

            if (outOfScope > 0)
            {
                _logger.Info("STRM Guard: 剧集范围（{0}）排除 {1} 部（这些都不缺，不再重刮）",
                    scopes.Length == 0 ? "无海报" : string.Join("+", scopes), outOfScope);
            }

            if (todo.Count == 0)
            {
                _logger.Info("STRM Guard: 剧集都处理过了（共 {0} 部）", all.Count);
                return;
            }

            var cap = cfg.ScrapeSeriesPerRun < 1 ? 60 : cfg.ScrapeSeriesPerRun;
            var batch = todo.Take(cap).ToList();
            _logger.Info("STRM Guard: 待刮剧集 {0}/{1} 部，本轮 {2} 部", todo.Count, all.Count, batch.Count);

            // 0.1.30：剧集也并发。以前是串行 + 每条 sleep(60000/ScrapePerMinute)，
            // 一部剧要「搜索 + 详情 + 两张图」四次往返，60 部剧能干到十几分钟。
            // 现在配额统一交给 _scrapeGate 的滑动窗口，并发只负责把等待时间叠起来。
            var okCount = 0;
            var done = 0;
            var riskStop = 0;
            var concurrency = cfg.ScrapeConcurrency < 1 ? 1 : cfg.ScrapeConcurrency;
            if (concurrency > 4)
            {
                concurrency = 4; // 剧集每次要拉两张图，比电影重，上限收到 4
            }

            if (concurrency > batch.Count)
            {
                concurrency = batch.Count < 1 ? 1 : batch.Count;
            }

            using (var seats = new SemaphoreSlim(concurrency, concurrency))
            {
                var running = new List<Task>();

                foreach (var series in batch)
                {
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref riskStop) != 0)
                    {
                        break;
                    }

                    await seats.WaitAsync(cancellationToken).ConfigureAwait(false);

                    var current = series;
                    running.Add(Task.Run(async () =>
                    {
                        try
                        {
                            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref riskStop) != 0)
                            {
                                return;
                            }

                            await _scrapeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

                            var record = stateStore.GetOrAdd(current.Path);
                            try
                            {
                                if (await ScrapeOneSeriesAsync(client, current, cfg, record, cancellationToken).ConfigureAwait(false))
                                {
                                    Interlocked.Increment(ref okCount);
                                }
                            }
                            catch (RiskControlException ex)
                            {
                                Interlocked.Exchange(ref riskStop, 1);
                                _logger.Warn("STRM Guard: 剧集刮削暂停（{0}）", ex.Message);
                            }
                            catch (OperationCanceledException)
                            {
                                Interlocked.Exchange(ref riskStop, 1);
                            }
                            catch (Exception ex)
                            {
                                record.LastError = ex.Message;
                                _logger.Warn("STRM Guard: 剧集刮削失败 {0} - {1}", current.Path, ex.Message);
                            }

                            var handled = Interlocked.Increment(ref done);
                            stateStore.MarkDirty();
                            stateStore.SaveIfDue(20000);
                            progress.Report(100.0 * handled / batch.Count);
                        }
                        finally
                        {
                            seats.Release();
                        }
                    }, cancellationToken));
                }

                try
                {
                    await Task.WhenAll(running).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 剧集刮削结束，成功 {0}/{1} 部（并发 {2}）", okCount, done, concurrency);
        }

        private async Task<bool> ScrapeOneSeriesAsync(
            TmdbClient client,
            BaseItem series,
            PluginConfiguration cfg,
            StrmRecord record,
            CancellationToken cancellationToken)
        {
            var rawName = series.Name;
            if (string.IsNullOrWhiteSpace(rawName))
            {
                record.LastError = "剧集名为空";
                record.LastScrapeUtcTicks = StrmRecord.Now;
                return false;
            }

            TmdbSearchItem pick = null;

            // 0.1.21：剧集名同样支持 tmdb-id 与目录回退（C沧元图 / D大主宰2 / 春之舞.2026 这些脏名字）
            var idInPath = TitleResolver.ExtractTmdbId(series.Path) ?? TitleResolver.ExtractTmdbId(rawName);
            if (idInPath.HasValue)
            {
                var byIdInPath = await client.GetTvAsync(idInPath.Value, Lang(cfg), cancellationToken).ConfigureAwait(false);
                if (byIdInPath != null)
                {
                    return await WriteSeriesAsync(series, byIdInPath, cfg, record, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var query in SeriesQueries(rawName, series.Path))
            {
                var hits = await client.SearchTvAsync(query, Lang(cfg), cancellationToken).ConfigureAwait(false);
                pick = PickBestStrict(hits, query);
                if (pick != null)
                {
                    _logger.Debug("STRM Guard: 剧集命中查询 «{0}»（{1}）", query, series.Path);
                    break;
                }
            }

            if (pick == null)
            {
                record.LastError = "TMDB 未匹配";
                record.LastScrapeUtcTicks = StrmRecord.Now;
                return false;
            }

            // 详情按「语言优先级」依次问：取第一个有简介的结果，避免中文没简介时整条空着
            TmdbTv tv = null;
            foreach (var lang in Languages(cfg))
            {
                tv = await client.GetTvAsync(pick.id, lang, cancellationToken).ConfigureAwait(false);
                if (tv != null && !string.IsNullOrWhiteSpace(tv.overview))
                {
                    record.Language = lang;
                    break;
                }
            }

            if (tv == null)
            {
                record.LastError = "TMDB 详情为空";
                record.LastScrapeUtcTicks = StrmRecord.Now;
                return false;
            }

            return await WriteSeriesAsync(series, tv, cfg, record, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// 先按标准季集查；查不到、或回来没简介时，若开了剧集组就按「绝对集号」在组内再找一次。
        /// 动漫的分割季（第 13 集 = S02E01）、单季超长番（1200 集）都靠这一步。
        /// </summary>
        private async Task<TmdbEpisode> GetEpisodeWithGroupAsync(
            TmdbClient client,
            int showId,
            int season,
            int episode,
            PluginConfiguration cfg,
            CancellationToken cancellationToken)
        {
            TmdbEpisode standard = null;
            try
            {
                standard = await client.GetEpisodeAsync(showId, season, episode, Lang(cfg), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 标准季集查询失败 S{0}E{1} - {2}", season, episode, ex.Message);
            }

            if (standard != null && !string.IsNullOrWhiteSpace(standard.overview))
            {
                return standard;
            }

            if (cfg.EnableEpisodeGroup != true)
            {
                return standard;
            }

            var flat = await GetFlatGroupEpisodesAsync(client, showId, cfg, cancellationToken).ConfigureAwait(false);
            if (flat == null || flat.Count == 0)
            {
                return standard;
            }

            // 绝对集号：单季（season<=1）时就是解析出来的集号；
            // 多季时按「本季之前的集数 + 本集号」估，估不出来就用集号本身。
            TmdbEpisode byAbsolute = null;
            if (episode >= 1 && episode <= flat.Count)
            {
                byAbsolute = flat[episode - 1];
            }

            if (byAbsolute == null)
            {
                return standard;
            }

            if (standard == null)
            {
                _logger.Debug("STRM Guard: 剧集组命中 {0}（绝对第 {1} 集 → S{2}E{3}）",
                    showId, episode, byAbsolute.season_number, byAbsolute.episode_number);
                return byAbsolute;
            }

            // 标准结果在、但没简介：组里有就用组的（集号仍取标准结果，避免写错季集）
            if (string.IsNullOrWhiteSpace(standard.overview) && !string.IsNullOrWhiteSpace(byAbsolute.overview))
            {
                byAbsolute.season_number = standard.season_number;
                byAbsolute.episode_number = standard.episode_number;
                return byAbsolute;
            }

            return standard;
        }

        /// <summary>把某部剧的剧集组拍平成一个按播出顺序排列的集列表（一轮内缓存）。</summary>
        private async Task<List<TmdbEpisode>> GetFlatGroupEpisodesAsync(
            TmdbClient client,
            int showId,
            PluginConfiguration cfg,
            CancellationToken cancellationToken)
        {
            lock (_episodeGroupSync)
            {
                List<TmdbEpisode> cached;
                if (_episodeGroupCache.TryGetValue(showId, out cached))
                {
                    return cached;
                }
            }

            List<TmdbEpisode> flat = null;
            try
            {
                var refs = await client.GetEpisodeGroupsAsync(showId, cancellationToken).ConfigureAwait(false);
                TmdbEpisodeGroupRef pick = null;

                var wanted = (cfg.EpisodeGroupId ?? "").Trim();
                if (wanted.Length > 0 && refs != null)
                {
                    pick = refs.FirstOrDefault(r => string.Equals(r.id, wanted, StringComparison.OrdinalIgnoreCase));
                }

                if (pick == null && refs != null && refs.Count > 0)
                {
                    pick = refs.FirstOrDefault(r => r.type == cfg.EpisodeGroupType) ?? refs[0];
                }

                if (pick != null)
                {
                    var group = await client.GetEpisodeGroupAsync(pick.id, Lang(cfg), cancellationToken)
                        .ConfigureAwait(false);

                    if (group != null && group.groups != null)
                    {
                        flat = group.groups
                            .OrderBy(g => g.order)
                            .Where(g => g != null && g.episodes != null)
                            .SelectMany(g => g.episodes)
                            .Where(e => e != null)
                            .ToList();

                        _logger.Debug("STRM Guard: 剧集组 {0}（{1}，type={2}）共 {3} 集",
                            pick.name, pick.id, pick.type, flat.Count);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 剧集组查询失败 {0} - {1}", showId, ex.Message);
            }

            lock (_episodeGroupSync)
            {
                // 上限保护：key 是 TMDB show id，长跑进程里只增不减（库大时能攒到几万条）。
                // 满了就清空重建，代价只是多打几次剧集组接口。
                if (_episodeGroupCache.Count >= 2000 && !_episodeGroupCache.ContainsKey(showId))
                {
                    _episodeGroupCache.Clear();
                }

                _episodeGroupCache[showId] = flat ?? new List<TmdbEpisode>();
                return _episodeGroupCache[showId];
            }
        }

        /// <summary>把剧照记进 Emby 库（只写文件不登记的话，详情页仍然看不到单集剧照）。</summary>
        private void AttachEpisodeThumb(BaseItem item, string stillPath)
        {
            if (item == null || _itemRepository == null || item.InternalId <= 0 || string.IsNullOrWhiteSpace(stillPath))
            {
                return;
            }

            try
            {
                var images = new List<ItemImageInfo>(item.ImageInfos ?? new ItemImageInfo[0]);
                if (images.Any(i => i != null && i.Type == ImageType.Thumb))
                {
                    return;
                }

                images.Add(new ItemImageInfo
                {
                    Path = stillPath,
                    Type = ImageType.Thumb,
                    DateModified = DateTimeOffset.UtcNow
                });

                _itemRepository.SaveImages(item.InternalId, images.ToArray());
                item.ImageInfos = images.ToArray();
                item.UpdateToRepository(ItemUpdateType.ImageUpdate);
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 单集剧照登记失败 {0} - {1}", item.Path, ex.Message);
            }
        }

        /// <summary>把剧集元数据与图写进剧集目录并推进 Emby（按 tmdb-id 命中和按名字搜索命中共用）。</summary>
        private async Task<bool> WriteSeriesAsync(
            BaseItem series,
            TmdbTv tv,
            PluginConfiguration cfg,
            StrmRecord record,
            CancellationToken cancellationToken)
        {
            var dir = series.Path;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                record.LastError = "剧集目录不存在";
                record.LastScrapeUtcTicks = StrmRecord.Now;
                return false;
            }

            if (cfg.WriteNfo)
            {
                var xml = NfoWriter.BuildTvShowNfo(tv);
                NfoWriter.WriteSeriesNfo(dir, xml, cfg.OverwriteExistingNfo);
            }

            // 简介也要写进 Emby 库，只写 tvshow.nfo 的话后台详情页是空的（Emby 关着本地元数据保存）
            var overviewChanged = false;
            if (!string.IsNullOrWhiteSpace(tv.overview) &&
                !string.Equals((series.Overview ?? "").Trim(), tv.overview.Trim(), StringComparison.Ordinal))
            {
                series.Overview = tv.overview.Trim();
                overviewChanged = true;
            }

            var images = new List<ItemImageInfo>(series.ImageInfos ?? new ItemImageInfo[0]);

            if (!string.IsNullOrWhiteSpace(tv.poster_path))
            {
                var posterPath = Path.Combine(dir, "poster.jpg");
                var saved = await ArtworkDownloader.SaveAsync(
                    _httpClient, _logger, TmdbClient.ImageUrl(cfg.PosterSize, tv.poster_path),
                    posterPath, cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                if ((saved || File.Exists(posterPath)) && !images.Any(i => i != null && i.Type == ImageType.Primary))
                {
                    images.Add(NewImage(posterPath, ImageType.Primary));
                }
            }

            if (!string.IsNullOrWhiteSpace(tv.backdrop_path))
            {
                var fanartPath = Path.Combine(dir, "fanart.jpg");
                var saved = await ArtworkDownloader.SaveAsync(
                    _httpClient, _logger, TmdbClient.ImageUrl(cfg.BackdropSize, tv.backdrop_path),
                    fanartPath, cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                if ((saved || File.Exists(fanartPath)) && !images.Any(i => i != null && i.Type == ImageType.Backdrop))
                {
                    images.Add(NewImage(fanartPath, ImageType.Backdrop));
                }
            }

            if (images.Count > 0 && _itemRepository != null && series.InternalId > 0)
            {
                try
                {
                    _itemRepository.SaveImages(series.InternalId, images.ToArray());
                    series.ImageInfos = images.ToArray();
                    series.UpdateToRepository(overviewChanged ? ItemUpdateType.MetadataEdit : ItemUpdateType.ImageUpdate);
                }
                catch (Exception ex)
                {
                    _logger.Warn("STRM Guard: 剧集写图失败 {0} - {1}", series.Path, ex.Message);
                }
            }
            else if (overviewChanged && series.InternalId > 0)
            {
                try
                {
                    series.UpdateToRepository(ItemUpdateType.MetadataEdit);
                }
                catch (Exception ex)
                {
                    _logger.Warn("STRM Guard: 剧集写简介失败 {0} - {1}", series.Path, ex.Message);
                }
            }

            record.TmdbId = tv.id.ToString();
            record.Status = "ok";
            record.LastError = "";
            record.LastScrapeUtcTicks = StrmRecord.Now;
            return true;
        }

        /// <summary>
        /// 剧集名的搜索查询：Emby 显示名 + 目录回退候选（0.1.21 起合并），
        /// 常见脏尾巴（结尾年份、开头单字母前缀、尾部补充括号）都做降级。最多 5 次搜索。
        /// </summary>
        /// <summary>是不是剧集文件（按文件名 SxxExx / 第N集 / 路径里有 Season/ 判定）。</summary>
        /// <summary>
        /// 0.1.28：先用 Emby 自己的条目类型判断（Episode / Season 下的条目 / 直接挂在 Series 下），
        /// 类型认不出来才退回文件名正则。
        /// 旧版只认 SxxExx / 第N集 / Season 目录，动漫的「[组] 名字 - 12」一个都不命中，
        /// 于是被当电影刮，还把 movie 版 nfo 写进剧集目录（0.1.23 清掉的那 373 个文件就是这么来的）。
        /// </summary>
        private static bool LooksLikeEpisode(MediaBrowser.Controller.Entities.BaseItem item)
        {
            if (item == null)
            {
                return false;
            }

            var typeName = item.GetType().Name;
            if (string.Equals(typeName, "Episode", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                var parent = item.GetParent();
                if (parent != null)
                {
                    var parentType = parent.GetType().Name;
                    if (string.Equals(parentType, "Season", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parentType, "Series", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // GetParent 在极少数残缺条目上会抛，忽略后走文件名兜底
            }

            return LooksLikeEpisodeByPath(item.Path);
        }

        /// <summary>兜底：文件名里有 SxxExx / 第N集，或者路径里有 Season 目录。</summary>
        private static bool LooksLikeEpisodeByPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) { return false; }
            var name = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(name) && EpisodePattern.IsMatch(name)) { return true; }
            return path.IndexOf("/Season ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf("/Seasons/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static readonly Regex EpisodePattern =
            new Regex(@"(?i)(?:^|[\s._\-\[\]()])(?:S\d{1,2}\s*E\d{1,3}|\u7b2c\s*\d{1,4}\s*[\u96c6\u8bdd\u8a71])",
                RegexOptions.Compiled);

        private static IEnumerable<string> SeriesQueries(string raw, string path)
        {
            var list = new List<string>();
            var name = (raw ?? "").Trim();

            if (name.Length > 0)
            {
                list.Add(name);

                var noYear = Regex.Replace(name, @"[\.\s\-_]*[\(（]?\d{4}[\)）]?$", "").Trim();
                if (noYear.Length > 1 && noYear != name)
                {
                    list.Add(noYear);
                }

                var baseName = noYear.Length > 1 ? noYear : name;
                var noPrefix = Regex.Replace(baseName, @"^[A-Za-z](?=[^\x00-\x7F])", "").Trim();
                if (noPrefix.Length > 1 && !list.Contains(noPrefix))
                {
                    list.Add(noPrefix);
                }
            }

            foreach (var candidate in TitleResolver.Resolve(path))
            {
                if (candidate.Title.Length > 1 && !list.Contains(candidate.Title))
                {
                    list.Add(candidate.Title);
                }
            }

            return list.Take(5).ToList();
        }

        /// <summary>剧集匹配只认「完全一样」或「互相包含」，拿 popularity 兜底会把不相干的剧挂错海报。</summary>
        private static TmdbSearchItem PickBestStrict(List<TmdbSearchItem> candidates, string wantedTitle)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return null;
            }

            var normalized = Normalize(wantedTitle);
            if (normalized.Length == 0)
            {
                return null;
            }

            var exact = candidates.FirstOrDefault(c => Normalize(c.DisplayTitle) == normalized);
            if (exact != null)
            {
                return exact;
            }

            return candidates
                .Where(c => Normalize(c.DisplayTitle).Contains(normalized) || normalized.Contains(Normalize(c.DisplayTitle)))
                .OrderByDescending(c => c.popularity)
                .FirstOrDefault();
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

        private async Task<bool> ScrapeOneAsync(
            TmdbClient client,
            MediaBrowser.Controller.Entities.BaseItem item,
            PluginConfiguration cfg,
            StrmRecord record,
            CancellationToken cancellationToken)
        {
            var parsed = NameParser.Parse(item.Path);

            // 0.1.21：候选标题不再只认文件名 —— 文件名不可用（[01]、[4K]、138_4K…）时逐级回退父目录，
            // 任何一级写了 {tmdb-123} / [tmdbid=123] 就直接按 id 取详情，不搜索、不猜。
            var candidates = TitleResolver.Resolve(item.Path);
            if (candidates.Count == 0)
            {
                record.LastError = "标题不可用（文件名与父目录都解析不出片名）";
                return false;
            }

            if (parsed.IsEpisode)
            {
                var idCandidate = candidates.FirstOrDefault(c => c.TmdbId.HasValue);

                int showId;
                string showTitle;
                string showDate;

                if (idCandidate != null)
                {
                    var byId = await client.GetTvAsync(idCandidate.TmdbId.Value, Lang(cfg), cancellationToken)
                        .ConfigureAwait(false);
                    if (byId == null)
                    {
                        return false;
                    }

                    showId = byId.id;
                    showTitle = byId.name;
                    showDate = byId.first_air_date;
                }
                else
                {
                    TmdbSearchItem show = null;
                    var searched = 0;
                    foreach (var cand in candidates)
                    {
                        if (searched >= 4)
                        {
                            break;
                        }

                        var shows = await client.SearchTvAsync(cand.Title, Lang(cfg), cancellationToken)
                            .ConfigureAwait(false);
                        searched++;

                        show = PickBestStrict(shows, cand.Title) ?? PickBest(shows, cand.Title);
                        if (show != null)
                        {
                            _logger.Debug("STRM Guard: 剧集命中候选 {0}（{1}）", cand, item.Path);
                            break;
                        }
                    }

                    if (show == null)
                    {
                        return false;
                    }

                    showId = show.id;
                    showTitle = show.DisplayTitle;
                    showDate = show.DisplayDate;
                }

                var season = parsed.Season ?? 1;
                var episodeNumber = parsed.Episode ?? 1;

                // 0.1.30：标准季集查不到（或回来没简介）时，退回 TMDB 剧集组按「绝对集号」匹配。
                // 动漫分割季（第 13 集其实是 S02E01）只能靠这个对上。
                var detail = await GetEpisodeWithGroupAsync(client, showId, season, episodeNumber, cfg, cancellationToken)
                    .ConfigureAwait(false);

                if (detail == null)
                {
                    return false;
                }

                int? year = null;
                if (!string.IsNullOrWhiteSpace(showDate) && showDate.Length >= 4)
                {
                    int y;
                    if (int.TryParse(showDate.Substring(0, 4), out y))
                    {
                        year = y;
                    }
                }

                // 单集剧照：以前只写 nfo、从不下图，所以「单集剧照」在媒体库里永远是空的
                string thumbName = null;
                if (cfg.DownloadImages && !string.IsNullOrWhiteSpace(detail.still_path))
                {
                    var epDir = Path.GetDirectoryName(item.Path);
                    if (!string.IsNullOrEmpty(epDir))
                    {
                        var epBase = Path.GetFileNameWithoutExtension(item.Path);
                        var stillPath = Path.Combine(epDir, epBase + "-thumb.jpg");
                        var saved = await ArtworkDownloader.SaveAsync(
                            _httpClient, _logger, TmdbClient.ImageUrl("w300", detail.still_path),
                            stillPath, cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);

                        if (saved || File.Exists(stillPath))
                        {
                            thumbName = Path.GetFileName(stillPath);
                            AttachEpisodeThumb(item, stillPath);
                        }
                    }
                }

                if (cfg.WriteNfo)
                {
                    var xml = NfoWriter.BuildEpisodeNfo(showTitle, year, detail, thumbName, null);
                    NfoWriter.WriteSiblingNfo(item.Path, xml, cfg.OverwriteExistingNfo, false);
                }

                record.TmdbId = showId.ToString();
                record.Status = "ok";
                return true;
            }

            TmdbMovie movieDetail = null;
            var chosenTitle = candidates[0].Title;
            int? chosenYear = candidates[0].Year;

            var movieIdCandidate = candidates.FirstOrDefault(c => c.TmdbId.HasValue);
            if (movieIdCandidate != null)
            {
                movieDetail = await client.GetMovieAsync(movieIdCandidate.TmdbId.Value, Lang(cfg),
                    FallbackLanguage(cfg), cancellationToken).ConfigureAwait(false);

                if (movieDetail != null)
                {
                    _logger.Debug("STRM Guard: 电影按 tmdb-id 命中 {0}（{1}）", movieIdCandidate.TmdbId, item.Path);
                }
            }

            if (movieDetail == null)
            {
                // 单条目最多 4 次 TMDB 搜索：够覆盖「文件名 → 父目录 → 更上一层」，又不至于把配额烧穿。
                var searched = 0;
                foreach (var cand in candidates)
                {
                    if (searched >= 4)
                    {
                        break;
                    }

                    var queryYear = cand.Year ?? parsed.Year;
                    var movies = await client.SearchMovieAsync(cand.Title, queryYear, Lang(cfg), cancellationToken)
                        .ConfigureAwait(false);
                    searched++;

                    if ((movies == null || movies.Count == 0) && queryYear.HasValue && searched < 4)
                    {
                        movies = await client.SearchMovieAsync(cand.Title, null, Lang(cfg), cancellationToken)
                            .ConfigureAwait(false);
                        searched++;
                    }

                    var hit = PickBest(movies, cand.Title);
                    if (hit == null)
                    {
                        continue;
                    }

                    movieDetail = await client.GetMovieAsync(hit.id, Lang(cfg), FallbackLanguage(cfg),
                        cancellationToken).ConfigureAwait(false);

                    if (movieDetail != null)
                    {
                        chosenTitle = cand.Title;
                        chosenYear = cand.Year ?? queryYear;
                        _logger.Debug("STRM Guard: 电影命中候选 {0}（{1}）", cand, item.Path);
                        break;
                    }
                }
            }

            if (movieDetail == null)
            {
                return false;
            }

            if (!string.Equals(chosenTitle, parsed.Title, StringComparison.OrdinalIgnoreCase))
            {
                // 豆瓣/OMDb 仍按「真正用来搜索的那个标题」走，避免拿 [01] 去查豆瓣
                parsed = new ParsedName
                {
                    Title = chosenTitle,
                    Year = chosenYear ?? parsed.Year,
                    IsEpisode = false
                };
            }

            // ── v0.3 多源聚合：TMDB 打底，豆瓣补中文评分/简介，OMDb 补 IMDb 评分，Fanart.tv 补 logo ──
            // 0.1.29：豆瓣只在「真有缺口」时才问。TMDB 已经给了中文简介和海报的条目，
            // 再走一次豆瓣搜索 + 详情纯属白烧配额（约 1.5 秒 + 一个限速令牌）。
            var douban = ShouldAskDouban(cfg, movieDetail)
                ? await TryDoubanAsync(parsed, cfg, movieDetail.imdb_id, cancellationToken).ConfigureAwait(false)
                : null;
            var omdb = await TryOmdbAsync(movieDetail, parsed, cfg, cancellationToken).ConfigureAwait(false);
            var fanart = await TryFanartAsync(movieDetail, cfg, cancellationToken).ConfigureAwait(false);

            var merged = MetadataAggregator.Build(movieDetail, douban, omdb, fanart, cfg)
                         ?? MetadataAggregator.Build(movieDetail, null, null, null, cfg);

            if (merged == null)
            {
                return false;
            }

            if (cfg.WriteNfo)
            {
                var xml = NfoWriter.BuildMovieNfo(merged);
                NfoWriter.WriteSiblingNfo(item.Path, xml, cfg.OverwriteExistingNfo, true);
            }

            if (cfg.DownloadImages)
            {
                await DownloadArtworkAsync(merged, item.Path, cfg, cancellationToken).ConfigureAwait(false);
            }

            record.TmdbId = merged.TmdbId;
            record.ImdbId = merged.ImdbId;
            record.DoubanId = merged.DoubanId;
            record.Status = "ok";
            return true;
        }

        /// <summary>
        /// 豆瓣补充：0.1.24 起改成「缓存优先」——同一部片子只真正请求一次。
        /// 顺序：本地缓存 → 占位（豆瓣确实没有）→ 网络（先用 IMDb id 搜，再用片名搜）→ 写缓存。
        /// 豆瓣失败永远只表示「没有豆瓣数据」，不影响 TMDB 主流程。
        /// </summary>
        private async Task<DoubanSubject> TryDoubanAsync(
            ParsedName parsed,
            PluginConfiguration cfg,
            string imdbId,
            CancellationToken cancellationToken)
        {
            if (!cfg.EnableDouban || string.IsNullOrWhiteSpace(parsed.Title))
            {
                return null;
            }

            // 0.1.25：豆瓣按 IP 限流很凶（实测同 IP 连打十几个请求就 403 / invalid_request）。
            // 一轮里失败到 3 次就本轮停手，别把剩下几百条全喂给风控，也别让占位被污染。
            if (_doubanFailures >= 3)
            {
                if (!_doubanBreakerLogged)
                {
                    _doubanBreakerLogged = true;
                    _logger.Info("STRM Guard: 豆瓣连续失败 3 次，本轮不再请求豆瓣（下一轮再试）；已命中缓存的不受影响");
                }

                return null;
            }

            var cache = new DoubanCache(_jsonSerializer, _logger);
            var key = DoubanCache.MakeKey(imdbId, parsed.Title, parsed.Year);

            DoubanSubject cached;
            if (cache.TryGet(key, out cached))
            {
                _doubanCacheHits++;
                _logger.Debug("STRM Guard: 豆瓣命中缓存 {0} - {1}", key, parsed.Title);
                return cached;
            }

            if (cache.IsKnownMissing(key))
            {
                _doubanMissSkip++;
                return null;
            }

            try
            {
                // 0.1.29：配额在「要发请求」之前领，不在请求之后补睡。
                // 以前是每条命中都硬等 60/DoubanPerMinute 秒（6 次/分钟 = 每条 10 秒），
                // 缓存命中的、不需要豆瓣的条目也被拖慢；现在只有真要发请求才排队。
                if (_doubanGate != null)
                {
                    await _doubanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                var client = new DoubanClient(_httpClient, _jsonSerializer, _logger);

                // 先用 IMDb id 搜：豆瓣的 suggest 端点认 tt 号，能避开中文译名不一致、同名片的问题。
                DoubanSuggestItem pick = null;
                if (!string.IsNullOrWhiteSpace(imdbId))
                {
                    var byImdb = await client.SearchAsync(imdbId, cancellationToken).ConfigureAwait(false);
                    pick = byImdb == null
                        ? null
                        : byImdb.FirstOrDefault(i => i != null && !string.IsNullOrWhiteSpace(i.id));
                }

                if (pick == null)
                {
                    var candidates = await client.SearchAsync(parsed.Title, cancellationToken).ConfigureAwait(false);
                    pick = DoubanClient.PickBest(candidates, parsed.Title, parsed.Year);
                }

                if (pick == null)
                {
                    // 0.1.25：先分清「豆瓣确实没有」和「被限流/解析失败」——
                    // 后者绝不能落占位，否则 7 天内这部片再也不会问豆瓣。
                    if (!string.IsNullOrEmpty(client.LastError))
                    {
                        _doubanFailures++;
                        if (_doubanFailures <= 20)
                        {
                            _logger.Info("STRM Guard: 豆瓣请求失败（第 {0} 次，不落占位）{1} - {2}",
                                _doubanFailures, parsed.Title, client.LastError);
                        }

                        return null;
                    }

                    // 豆瓣确实没有这条，落占位，7 天内不再问
                    cache.StoreMissing(key);
                    _doubanNoMatch++;
                    if (_doubanNoMatch <= 20)
                    {
                        _logger.Info("STRM Guard: 豆瓣无匹配（已落 7 天占位）{0} / imdb={1} / key={2}",
                            parsed.Title, string.IsNullOrWhiteSpace(imdbId) ? "-" : imdbId, key);
                    }

                    return null;
                }

                DoubanSubject subject = null;
                if (cfg.DoubanFetchDetail)
                {
                    subject = await client.GetSubjectAsync(pick.id, cancellationToken).ConfigureAwait(false);
                }

                if (subject == null)
                {
                    subject = new DoubanSubject
                    {
                        Id = pick.id,
                        Title = pick.title,
                        Year = pick.YearValue,
                        PosterUrl = pick.img
                    };
                }

                cache.Store(key, subject);
                return subject;
            }
            catch (RiskControlException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 0.1.25：豆瓣排障——失败原因从 Debug 提到 Info，前 20 条记明细，之后只记计数。
                // 典型原因：403（风控/需登录）、超时、DNS 解析不到（走代理的域名白名单没含 douban）。
                _doubanFailures++;
                if (_doubanFailures <= 20)
                {
                    _logger.Info("STRM Guard: 豆瓣请求失败（第 {0} 次）{1} - {2}: {3}",
                        _doubanFailures, parsed.Title, ex.GetType().Name, ex.Message);
                }

                return null;
            }
        }

        private async Task<OmdbMovie> TryOmdbAsync(TmdbMovie movie, ParsedName parsed, PluginConfiguration cfg, CancellationToken cancellationToken)
        {
            if (!cfg.EnableOmdb || ApiKeyPool.Effective(cfg.OmdbKeyPoolEnabled, cfg.OmdbApiKey, cfg.OmdbApiKeys).Length == 0)
            {
                return null;
            }

            try
            {
                var client = new OmdbClient(_httpClient, _jsonSerializer, _logger);
                return await client.GetAsync(movie == null ? null : movie.imdb_id, parsed.Title, parsed.Year, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RiskControlException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: OMDb 补充失败 - {0}", ex.Message);
                return null;
            }
        }

        private async Task<FanartResult> TryFanartAsync(TmdbMovie movie, PluginConfiguration cfg, CancellationToken cancellationToken)
        {
            if (!cfg.EnableFanart || ApiKeyPool.Effective(cfg.FanartKeyPoolEnabled, cfg.FanartApiKey, cfg.FanartApiKeys).Length == 0 || movie == null || movie.id <= 0)
            {
                return null;
            }

            try
            {
                var client = new FanartClient(_httpClient, _jsonSerializer, _logger);
                return await client.GetAsync(movie.id, cancellationToken).ConfigureAwait(false);
            }
            catch (RiskControlException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: Fanart.tv 补充失败 - {0}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 豆瓣要不要问：开关打开，且（「只补缺」关掉 = 每条都问）或（缺中文简介 / 缺海报）。
        /// </summary>
        private static bool ShouldAskDouban(PluginConfiguration cfg, TmdbMovie movie)
        {
            if (cfg == null || !cfg.EnableDouban)
            {
                return false;
            }

            if (!cfg.DoubanOnlyWhenMissing)
            {
                return true;
            }

            if (movie == null)
            {
                return true;
            }

            return !HasChinese(movie.overview) || string.IsNullOrWhiteSpace(movie.poster_path);
        }

        /// <summary>正文里有没有汉字 —— 用来判断 TMDB 给的是不是中文简介。</summary>
        private static bool HasChinese(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (var ch in text)
            {
                if (ch >= '\u4e00' && ch <= '\u9fff')
                {
                    return true;
                }
            }

            return false;
        }

        private static int DoubanIntervalMs(PluginConfiguration cfg)
        {
            var perMinute = cfg.DoubanPerMinute < 1 ? 6 : cfg.DoubanPerMinute;
            return (int)Math.Ceiling(60000.0 / perMinute);
        }

        private async Task DownloadArtworkAsync(MergedMovie movie, string strmPath, PluginConfiguration cfg, CancellationToken cancellationToken)
        {
            var dir = Path.GetDirectoryName(strmPath);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            var baseName = Path.GetFileNameWithoutExtension(strmPath);

            if (!string.IsNullOrWhiteSpace(movie.PosterUrl))
            {
                await SaveImageAsync(movie.PosterUrl, Path.Combine(dir, "poster.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                await SaveImageAsync(movie.PosterUrl, Path.Combine(dir, baseName + "-poster.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
            }

            var backdrop = movie.BackdropUrl;
            if (!string.IsNullOrWhiteSpace(backdrop))
            {
                await SaveImageAsync(backdrop, Path.Combine(dir, "fanart.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                await SaveImageAsync(backdrop, Path.Combine(dir, baseName + "-fanart.jpg"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
            }

            if (cfg.WriteClearlogo && !string.IsNullOrWhiteSpace(movie.LogoUrl))
            {
                await SaveImageAsync(movie.LogoUrl, Path.Combine(dir, "clearlogo.png"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
                await SaveImageAsync(movie.LogoUrl, Path.Combine(dir, baseName + "-clearlogo.png"), cfg.OverwriteExistingPoster, cancellationToken).ConfigureAwait(false);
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

        /// <summary>
        /// 判断这个 strm 旁边是否已经躺着刮削产物（同名 .nfo，或文件夹级 movie.nfo）。
        /// 有就说明「这个资源本地已经有元数据了」，不必再去 TMDB 花配额。
        /// </summary>
        private static bool HasLocalNfo(string strmPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(strmPath))
                {
                    return false;
                }

                var dir = Path.GetDirectoryName(strmPath);
                if (string.IsNullOrEmpty(dir))
                {
                    return false;
                }

                var baseName = Path.GetFileNameWithoutExtension(strmPath);
                if (!string.IsNullOrEmpty(baseName) && File.Exists(Path.Combine(dir, baseName + ".nfo")))
                {
                    return true;
                }

                return File.Exists(Path.Combine(dir, "movie.nfo"));
            }
            catch
            {
                return false;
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


