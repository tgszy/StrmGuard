using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using StrmGuard.Core;

namespace StrmGuard.Scrape
{
    /// <summary>图片下载（走同一个风控闸门），刮削与补图共用。</summary>
    public static class ArtworkDownloader
    {
        /// <summary>
        /// 同一张图在同一个目录里要落两个名字（poster.jpg 和「原名-poster.jpg」），
        /// 以前两个名字各下一次，等于把 TMDB 图片接口打了两遍。这里按 URL 缓存最近下载的字节，
        /// 第二轮直接拿内存里的内容写盘。
        /// </summary>
        private static readonly object CacheSync = new object();
        private static readonly System.Collections.Generic.Dictionary<string, byte[]> Cache =
            new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Queue<string> CacheOrder =
            new System.Collections.Generic.Queue<string>();
        private const int CacheMax = 16;

        public static async Task<bool> SaveAsync(
            IHttpClient http,
            ILogger logger,
            string url,
            string path,
            bool overwrite,
            CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(path))
                {
                    return false;
                }

                if (!overwrite && File.Exists(path))
                {
                    return false;
                }

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var bytes = TryGetCached(url);
                if (bytes == null)
                {
                    var options = new HttpRequestOptions
                    {
                        Url = url,
                        TimeoutMs = 30000,
                        UserAgent = "StrmGuard/0.2 (Emby plugin)",
                        EnableHttpCompression = false
                    };

                    using (var response = await StrmGuardRuntime.Current.Governor
                        .SendAsync(http, options, "GET", cancellationToken).ConfigureAwait(false))
                    {
                        if (response == null || response.Content == null)
                        {
                            return false;
                        }

                        using (var buffer = new MemoryStream())
                        {
                            await response.Content.CopyToAsync(buffer).ConfigureAwait(false);
                            bytes = buffer.ToArray();
                        }
                    }

                    PutCache(url, bytes);
                }

                var temp = path + ".tmp";
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await file.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                File.Move(temp, path);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (logger != null)
                {
                    logger.Debug("STRM Guard: 图片下载失败 {0} - {1}", url, ex.Message);
                }

                return false;
            }
        }

        private static byte[] TryGetCached(string url)
        {
            lock (CacheSync)
            {
                byte[] bytes;
                return Cache.TryGetValue(url, out bytes) ? bytes : null;
            }
        }

        private static void PutCache(string url, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return;
            }

            lock (CacheSync)
            {
                if (Cache.ContainsKey(url))
                {
                    Cache[url] = bytes;
                    return;
                }

                while (Cache.Count >= CacheMax && CacheOrder.Count > 0)
                {
                    var oldest = CacheOrder.Dequeue();
                    Cache.Remove(oldest);
                }

                Cache[url] = bytes;
                CacheOrder.Enqueue(url);
            }
        }
    }
}
