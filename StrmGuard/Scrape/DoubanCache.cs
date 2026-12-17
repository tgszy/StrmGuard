using System;
using System.IO;
using System.Text;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using StrmGuard.Core;

namespace StrmGuard.Scrape
{
    /// <summary>
    /// 豆瓣元数据本地缓存（0.1.24）。
    ///
    /// 为什么要它：豆瓣没有官方 API，靠抓页面；同一个条目反复刮削就是反复请求，
    /// 而豆瓣对流控极其敏感（403 + 验证码）。改成「空间换稳定」：
    ///   命中 → 直接读本地 JSON，零请求；
    ///   没命中 → 请求一次，结果落盘，以后都命中；
    ///   豆瓣确实没有这个条目 → 落一个占位目录（0_ 开头），以后不再重复请求。
    ///
    /// 目录布局（与神医助手同思路，但不占用媒体库目录，放在插件数据目录下）：
    ///   &lt;插件数据目录&gt;/douban/tt0117381/all.json      命中缓存
    ///   &lt;插件数据目录&gt;/douban/0_tt0117381              占位：豆瓣查不到（空目录）
    ///   &lt;插件数据目录&gt;/douban/t_一级恐惧_1996/all.json 没有 IMDb id 时按「标题+年份」当 key
    /// </summary>
    public sealed class DoubanCache
    {
        /// <summary>命中缓存的有效期：30 天。过期的会重抓一次，用来更新评分。</summary>
        private const int HitDays = 30;

        /// <summary>占位的有效期：7 天。给豆瓣补录留个机会，又不至于天天白问。</summary>
        private const int MissDays = 7;

        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;

        public DoubanCache(IJsonSerializer json, ILogger logger)
        {
            _json = json;
            _logger = logger;
        }

        /// <summary>缓存根目录。<c>StrmGuardRuntime</c> 已由任务入口 Attach 到插件数据目录。</summary>
        public static string Root
        {
            get { return Path.Combine(StrmGuardRuntime.Current.DataFolder, "douban"); }
        }

        /// <summary>
        /// 生成缓存 key：优先 IMDb id（跨语言、跨改名都稳），没有才退回「标题+年份」。
        /// 返回 null 表示这条没法缓存（标题空且没有 imdb），调用方直接走网络。
        /// </summary>
        public static string MakeKey(string imdbId, string title, int? year)
        {
            if (!string.IsNullOrWhiteSpace(imdbId))
            {
                var id = imdbId.Trim().ToLowerInvariant();
                if (id.StartsWith("tt", StringComparison.Ordinal) && id.Length > 2)
                {
                    return id;
                }
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var builder = new StringBuilder(title.Length);
            foreach (var c in title)
            {
                if (char.IsLetterOrDigit(c))
                {
                    builder.Append(char.ToLowerInvariant(c));
                }
            }

            if (builder.Length == 0)
            {
                return null;
            }

            return "t_" + builder + (year.HasValue && year.Value > 1800 ? "_" + year.Value : string.Empty);
        }

        /// <summary>读缓存；过期或不存在返回 false。</summary>
        public bool TryGet(string key, out DoubanSubject subject)
        {
            subject = null;
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            try
            {
                var file = Path.Combine(Root, key, "all.json");
                if (!File.Exists(file))
                {
                    return false;
                }

                if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalDays > HitDays)
                {
                    return false;
                }

                var cached = _json.DeserializeFromFile<DoubanSubject>(file);
                if (cached == null || string.IsNullOrEmpty(cached.Id))
                {
                    return false;
                }

                subject = cached;
                return true;
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 豆瓣缓存读取失败 {0} - {1}", key, ex.Message);
                return false;
            }
        }

        /// <summary>这个 key 是否已经被判定「豆瓣没有」（占位未过期）。</summary>
        public bool IsKnownMissing(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            try
            {
                var dir = Path.Combine(Root, "0_" + key);
                return Directory.Exists(dir) &&
                       (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir)).TotalDays <= MissDays;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>写缓存。subject 必须有 Id。</summary>
        public void Store(string key, DoubanSubject subject)
        {
            if (string.IsNullOrEmpty(key) || subject == null || string.IsNullOrEmpty(subject.Id))
            {
                return;
            }

            try
            {
                var dir = Path.Combine(Root, key);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                _json.SerializeToFile(subject, Path.Combine(dir, "all.json"));
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 豆瓣缓存写入失败 {0} - {1}", key, ex.Message);
            }
        }

        /// <summary>记一个「豆瓣没有这个条目」的占位，避免以后反复请求。</summary>
        public void StoreMissing(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            try
            {
                var dir = Path.Combine(Root, "0_" + key);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("STRM Guard: 豆瓣占位写入失败 {0} - {1}", key, ex.Message);
            }
        }

        /// <summary>统计：已缓存条目数 / 占位数（给体检页用）。</summary>
        public static void Count(out int cached, out int missing)
        {
            cached = 0;
            missing = 0;
            try
            {
                if (!Directory.Exists(Root))
                {
                    return;
                }

                foreach (var dir in Directory.GetDirectories(Root))
                {
                    if (Path.GetFileName(dir).StartsWith("0_", StringComparison.Ordinal))
                    {
                        missing++;
                    }
                    else
                    {
                        cached++;
                    }
                }
            }
            catch (Exception)
            {
                // 统计失败不影响主流程
            }
        }
    }
}
