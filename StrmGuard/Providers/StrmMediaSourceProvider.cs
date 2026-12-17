using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using StrmGuard.Core;
using StrmGuard.Proxy;

namespace StrmGuard.Providers
{
    /// <summary>
    /// 播放源接管（beta，默认关闭）。
    ///
    /// 只做一件事：把 strm 里的直链作为 MediaSource 交给 Emby。
    /// **不再有任何代理地址** —— 0.1.14 起播放链路完全不经过插件，
    /// 插件只在「刮削 / 字幕 / 补图 / 探测」这些自己的出站请求上按需走局域网代理。
    /// </summary>
    public class StrmMediaSourceProvider : IMediaSourceProvider
    {
        private readonly ILogger _logger;

        public StrmMediaSourceProvider(ILogger logger)
        {
            _logger = logger;
        }

        public Task<List<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            var results = new List<MediaSourceInfo>();

            var cfg = Plugin.Settings;
            if (!cfg.EnableSourceOverride || item == null || !StrmLibraryHelper.IsStrmItem(item))
            {
                return Task.FromResult(results);
            }

            var target = StrmFile.ReadTarget(item.Path);
            if (string.IsNullOrWhiteSpace(target) || !target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(results);
            }

            var record = StrmGuardRuntime.Current.State.Get(item.Path);
            if (record != null)
            {
                record.Target = target;
            }

            // 播放地址永远是 strm 里的原始直链：插件不接管、不改写、不走代理。
            // 出站代理（OutboundProxy）只作用于插件自己去刮削/取字幕的那些外网请求。
            var playPath = target;

            var source = new MediaSourceInfo
            {
                Id = item.Id.ToString("N"),
                Name = item.Name,
                Path = playPath,
                Protocol = MediaProtocol.Http,
                Type = MediaSourceType.Default,
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                Container = GuessContainer(target)
            };

#pragma warning disable 612 // 4.9 起标记为过时，为了兼容旧版本仍显式关闭探测
            source.SupportsProbing = false;
#pragma warning restore 612

            results.Add(source);
            _logger.Debug("STRM Guard: 为 {0} 接管播放源 -> {1}", item.Path, playPath);
            return Task.FromResult(results);
        }

        private static string GuessContainer(string url)
        {
            try
            {
                var path = new Uri(url).AbsolutePath;
                var ext = System.IO.Path.GetExtension(path);
                if (!string.IsNullOrEmpty(ext) && ext.Length <= 6)
                {
                    return ext.TrimStart('.').ToLowerInvariant();
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

#if EMBY410
        public Task<ILiveStream> OpenMediaSource(string openToken, string consumerId, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
#else
        public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
#endif
        {
            return Task.FromResult<ILiveStream>(null);
        }
    }
}
