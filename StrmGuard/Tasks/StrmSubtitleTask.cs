using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using StrmGuard.Core;
using StrmGuard.Scrape;
using StrmGuard.Subtitles;

namespace StrmGuard.Tasks
{
    /// <summary>
    /// 字幕落地：按 TMDB id 去 OpenSubtitles 找中文/英文字幕，转成 UTF-8 写成 strm 同名外部字幕。
    /// 选择"落盘 sidecar"而不是走 Emby 字幕插件的理由：
    ///   - 外部字幕跟随媒体文件夹，客户端直连网盘时也能播；
    ///   - 不依赖 Emby 的字幕下载器配置和语言偏好；
    ///   - 一旦落地就不会重复请求，天然省额度、避风控。
    /// </summary>
    public class StrmSubtitleTask : IScheduledTask
    {
        private readonly ILogger _logger;
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IFileSystem _fileSystem;
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;

        public StrmSubtitleTask(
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
            get { return "STRM 字幕落地"; }
        }

        public string Key
        {
            get { return "StrmGuardSubtitle"; }
        }

        public string Description
        {
            get { return "按语言优先级从 OpenSubtitles 找外挂字幕，统一转 UTF-8 后写进媒体目录。"; }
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

            if (!cfg.EnableSubtitle)
            {
                _logger.Info("STRM Guard: 字幕任务已关闭，跳过");
                return;
            }

            if (ApiKeyPool.Effective(cfg.OpenSubtitlesKeyPoolEnabled, cfg.OpenSubtitlesApiKey, cfg.OpenSubtitlesApiKeys).Length == 0)
            {
                _logger.Warn("STRM Guard: 未配置 OpenSubtitles Api-Key，字幕任务跳过");
                return;
            }

            string skipReason;
            if (GuardRules.ShouldSkip(cfg, _sessionManager, DateTime.Now, out skipReason))
            {
                _logger.Info("STRM Guard: 字幕任务跳过（{0}）", skipReason);
                return;
            }

            var stateStore = runtime.State;
            var client = new OpenSubtitlesClient(_httpClient, _jsonSerializer, _logger);

            var items = StrmLibraryHelper.GetStrmItems(_libraryManager)
                .Where(i =>
                {
                    var record = stateStore.Get(i.Path);
                    return record == null || record.LastSubtitleUtcTicks == 0;
                })
                .ToList();

            if (items.Count == 0)
            {
                progress.Report(100);
                return;
            }

            var perMinute = cfg.SubtitlePerMinute < 1 ? 1 : cfg.SubtitlePerMinute;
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
                    if (cfg.SubtitleSkipIfExists && HasSidecarSubtitle(item.Path))
                    {
                        record.LastSubtitleUtcTicks = StrmRecord.Now;
                        stateStore.Save();
                        continue;
                    }

                    var tmdbId = ResolveTmdbId(record);
                    if (tmdbId <= 0)
                    {
                        _logger.Debug("STRM Guard: {0} 还没有 TMDB id，先跑刮削再来找字幕", item.Path);
                        continue;
                    }

                    var parsed = NameParser.Parse(item.Path);
                    var download = await client.FindAndDownloadAsync(
                        tmdbId, parsed.IsEpisode, parsed.Season, parsed.Episode,
                        cfg.SubtitleLanguages, cancellationToken).ConfigureAwait(false);

                    if (download == null)
                    {
                        record.LastError = "未找到字幕";
                        stateStore.Save();
                        continue;
                    }

                    var text = cfg.SubtitleConvertToUtf8
                        ? SubtitleText.Decode(download.Content)
                        : System.Text.Encoding.UTF8.GetString(download.Content);

                    if (!SubtitleText.LooksLikeSubtitle(text))
                    {
                        record.LastError = "字幕内容不像字幕文件";
                        stateStore.Save();
                        continue;
                    }

                    var extension = SubtitleText.PickExtension(text, download.FileName);
                    var language = SubtitleText.NormalizeLanguage(download.Language);
                    var baseName = Path.GetFileNameWithoutExtension(item.Path);
                    var dir = Path.GetDirectoryName(item.Path);

                    if (!string.IsNullOrEmpty(dir))
                    {
                        var target = Path.Combine(dir, baseName + "." + language + extension);
                        File.WriteAllBytes(target, SubtitleText.EncodeUtf8(text));
                        _logger.Info("STRM Guard: 字幕已落地 {0}", target);

                        // 顺带补一份不带语言后缀的版本，给认不出语言后缀的老客户端
                        var plain = Path.Combine(dir, baseName + extension);
                        if (!File.Exists(plain))
                        {
                            File.WriteAllBytes(plain, SubtitleText.EncodeUtf8(text));
                        }

                        record.LastSubtitleUtcTicks = StrmRecord.Now;
                        record.Status = "ok";
                        record.LastError = "";
                        stateStore.Save();

                        await NotifyEmbyAsync(item, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (RiskControlException ex)
                {
                    _logger.Warn("STRM Guard: 字幕任务暂停（{0}）", ex.Message);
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
                    _logger.Warn("STRM Guard: 字幕处理失败 {0} - {1}", item.Path, ex.Message);
                }

                done++;
                progress.Report(100.0 * done / items.Count);
                await Task.Delay(intervalMs, cancellationToken).ConfigureAwait(false);
            }

            stateStore.Save();
            _logger.Info("STRM Guard: 字幕任务结束，处理 {0} 个", done);
        }

        private static int ResolveTmdbId(StrmRecord record)
        {
            if (record != null && !string.IsNullOrWhiteSpace(record.TmdbId))
            {
                int id;
                if (int.TryParse(record.TmdbId, out id))
                {
                    return id;
                }
            }

            return 0;
        }

        private static bool HasSidecarSubtitle(string strmPath)
        {
            try
            {
                var dir = Path.GetDirectoryName(strmPath);
                if (string.IsNullOrEmpty(dir))
                {
                    return false;
                }

                var baseName = Path.GetFileNameWithoutExtension(strmPath);
                foreach (var ext in new[] { ".srt", ".ass", ".ssa", ".vtt" })
                {
                    if (File.Exists(Path.Combine(dir, baseName + ext)))
                    {
                        return true;
                    }

                    var matches = Directory.GetFiles(dir, baseName + ".*" + ext);
                    if (matches.Length > 0)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private async Task NotifyEmbyAsync(MediaBrowser.Controller.Entities.BaseItem item, CancellationToken cancellationToken)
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
                _logger.Debug("STRM Guard: 字幕刷新通知失败 - {0}", ex.Message);
            }
        }
    }
}
