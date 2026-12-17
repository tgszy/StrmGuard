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
    /// 播放源接管。
    ///
    /// 两种用法：
    ///   A) EnableLanProxy = true（推荐）：返回的 Path 是插件的签名代理地址，
    ///      客户端只看到 Emby 地址，插件在真正播放的瞬间重新读 strm，拿到最新直链后再 302。
    ///   B) 只开 EnableSourceOverride：返回 strm 里的原始直链（v0.1 的 beta 行为）。
    ///
    /// 注意：
    ///   - 不同 Emby 版本对"内置源 + 插件源"的合并策略不完全一致，先在小库验证；
    ///   - Emby 4.10 起 OpenMediaSource 多了一个 consumerId 参数，用条件编译区分（见 csproj EMBY410）。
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
            var useProxy = cfg.EnableLanProxy;
            if ((!cfg.EnableSourceOverride && !useProxy) || item == null || !StrmLibraryHelper.IsStrmItem(item))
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

            var playPath = target;
            if (useProxy)
            {
                var secret = ProxyLink.EnsureSecret(cfg);
                var baseUrl = ProxyLink.ResolveBaseUrl(cfg);
                var proxyUrl = ProxyLink.BuildUrl(baseUrl, item.Path, secret, cfg.ProxyLinkTtlMinutes);
                if (string.IsNullOrWhiteSpace(proxyUrl))
                {
                    _logger.Warn("STRM Guard: 代理地址生成失败（请检查 ProxyBaseUrl），本次回退为原始直链");
                }
                else
                {
                    playPath = proxyUrl;
                }
            }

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
