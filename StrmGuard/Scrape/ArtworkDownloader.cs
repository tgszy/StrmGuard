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

                    var temp = path + ".tmp";
                    using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await response.Content.CopyToAsync(file).ConfigureAwait(false);
                    }

                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    File.Move(temp, path);
                    return true;
                }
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
    }
}
