using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace StrmGuard.Scrape
{
    public class MergedRating
    {
        public string Source { get; set; }
        public double Value { get; set; }
        public int? Votes { get; set; }
        public int Max { get; set; }
        public bool IsDefault { get; set; }

        public MergedRating()
        {
            Max = 10;
        }
    }

    public class MergedActor
    {
        public string Name { get; set; }
        public string Role { get; set; }
        public string Thumb { get; set; }
        public int Order { get; set; }
    }

    public class MergedMovie
    {
        public string TmdbId { get; set; }
        public string ImdbId { get; set; }
        public string DoubanId { get; set; }

        public string Title { get; set; }
        public string OriginalTitle { get; set; }
        public string Tagline { get; set; }
        public string Overview { get; set; }
        public string ReleaseDate { get; set; }
        public string Status { get; set; }
        public string OriginalLanguage { get; set; }
        public string Studio { get; set; }
        public string Rated { get; set; }

        public int? Year { get; set; }
        public int? RuntimeMinutes { get; set; }

        public List<string> Genres { get; set; }
        public List<string> Directors { get; set; }
        public List<string> Writers { get; set; }
        public List<MergedActor> Actors { get; set; }
        public List<MergedRating> Ratings { get; set; }
        public List<string> Sources { get; set; }

        public string PosterUrl { get; set; }
        public string BackdropUrl { get; set; }
        public string LogoUrl { get; set; }
        public string ClearArtUrl { get; set; }

        public MergedMovie()
        {
            Genres = new List<string>();
            Directors = new List<string>();
            Writers = new List<string>();
            Actors = new List<MergedActor>();
            Ratings = new List<MergedRating>();
            Sources = new List<string>();
        }

        /// <summary>主评分：豆瓣优先（国内用户的习惯），没有就 IMDb，再没有 TMDB。</summary>
        public MergedRating PrimaryRating
        {
            get
            {
                var order = new[] { "douban", "imdb", "tmdb" };
                foreach (var source in order)
                {
                    var hit = Ratings.FirstOrDefault(r => string.Equals(r.Source, source, StringComparison.OrdinalIgnoreCase));
                    if (hit != null)
                    {
                        return hit;
                    }
                }

                return null;
            }
        }
    }

    /// <summary>
    /// 多源元数据聚合。原则：**以 TMDB 为骨架，其它站点只做"补字段"**，不做字段覆盖。
    ///
    /// 这样做的好处是结果可预测：TMDB 有中文标题/简介/演职员结构，豆瓣和 OMDb 的中文简介
    /// 往往和 TMDB 重复甚至更旧，覆盖只会让 NFO 变乱。所以每个字段都有明确的"第一优先源"。
    /// </summary>
    public static class MetadataAggregator
    {
        public static MergedMovie Build(
            TmdbMovie tmdb,
            DoubanSubject douban,
            OmdbMovie omdb,
            FanartResult fanart,
            PluginConfiguration cfg)
        {
            var merged = new MergedMovie();
            if (tmdb == null && douban == null && omdb == null)
            {
                return null;
            }

            // ── ID ──
            if (tmdb != null && tmdb.id > 0)
            {
                merged.TmdbId = tmdb.id.ToString(CultureInfo.InvariantCulture);
                merged.Sources.Add("tmdb");
            }

            merged.ImdbId = FirstNonEmpty(tmdb == null ? null : tmdb.imdb_id, omdb == null ? null : omdb.imdbID);
            if (!string.IsNullOrWhiteSpace(merged.ImdbId) && (omdb != null || tmdb != null))
            {
                if (omdb != null && !merged.Sources.Contains("imdb"))
                {
                    merged.Sources.Add("imdb");
                }
            }

            if (douban != null && !string.IsNullOrWhiteSpace(douban.Id))
            {
                merged.DoubanId = douban.Id;
                merged.Sources.Add("douban");
            }

            // ── 标题 / 年份 / 简介：TMDB 优先，豆瓣兜底 ──
            merged.Title = FirstNonEmpty(tmdb == null ? null : tmdb.title, douban == null ? null : douban.Title, omdb == null ? null : omdb.Title);
            merged.OriginalTitle = FirstNonEmpty(tmdb == null ? null : tmdb.original_title, merged.Title);
            merged.Overview = FirstNonEmpty(tmdb == null ? null : tmdb.overview, douban == null ? null : douban.Overview, omdb == null ? null : omdb.Plot);
            merged.Tagline = FirstNonEmpty(tmdb == null ? null : tmdb.tagline);
            merged.ReleaseDate = FirstNonEmpty(tmdb == null ? null : tmdb.release_date, omdb == null ? null : omdb.Released);
            merged.Status = FirstNonEmpty(tmdb == null ? null : tmdb.status);
            merged.OriginalLanguage = FirstNonEmpty(tmdb == null ? null : tmdb.original_language, omdb == null ? null : omdb.Language);
            merged.Rated = FirstNonEmpty(omdb == null ? null : omdb.Rated);

            merged.Year = (tmdb != null && tmdb.Year.HasValue) ? tmdb.Year
                : (douban != null && douban.Year.HasValue) ? douban.Year
                : (omdb != null ? omdb.YearValue : null);

            merged.RuntimeMinutes = (tmdb != null && tmdb.runtime.HasValue && tmdb.runtime.Value > 0) ? tmdb.runtime
                : (omdb != null ? omdb.RuntimeMinutes : null);

            // ── 分类：TMDB 结构化的优先，没有才用 OMDb 的逗号串 ──
            if (tmdb != null && tmdb.genres != null)
            {
                merged.Genres.AddRange(tmdb.genres.Where(g => g != null && !string.IsNullOrWhiteSpace(g.name)).Select(g => g.name));
            }

            if (merged.Genres.Count == 0 && omdb != null && !string.IsNullOrWhiteSpace(omdb.Genre))
            {
                merged.Genres.AddRange(Split(omdb.Genre));
            }

            if (tmdb != null && tmdb.production_companies != null && tmdb.production_companies.Count > 0)
            {
                merged.Studio = tmdb.production_companies[0].name;
            }

            // ── 演职员：TMDB 优先，OMDb 只在 TMDB 缺失时兜底（OMDb 没有角色名）──
            if (tmdb != null && tmdb.credits != null)
            {
                if (tmdb.credits.crew != null)
                {
                    merged.Directors.AddRange(tmdb.credits.crew
                        .Where(c => c != null && string.Equals(c.job, "Director", StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct());

                    merged.Writers.AddRange(tmdb.credits.crew
                        .Where(c => c != null && string.Equals(c.department, "Writing", StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct()
                        .Take(3));
                }

                if (tmdb.credits.cast != null)
                {
                    merged.Actors.AddRange(tmdb.credits.cast
                        .Where(c => c != null && !string.IsNullOrWhiteSpace(c.name))
                        .OrderBy(c => c.order)
                        .Take(15)
                        .Select(c => new MergedActor
                        {
                            Name = c.name,
                            Role = c.character,
                            Order = c.order,
                            Thumb = string.IsNullOrWhiteSpace(c.profile_path) ? null : TmdbClient.ImageUrl("w185", c.profile_path)
                        }));
                }
            }

            if (merged.Directors.Count == 0 && omdb != null)
            {
                merged.Directors.AddRange(Split(omdb.Director));
            }

            if (merged.Actors.Count == 0 && omdb != null)
            {
                var order = 0;
                foreach (var name in Split(omdb.Actors))
                {
                    merged.Actors.Add(new MergedActor { Name = name, Order = order++ });
                }
            }

            // ── 评分：三个源都收，主评分按 豆瓣 > IMDb > TMDB ──
            if (tmdb != null && tmdb.vote_average > 0)
            {
                merged.Ratings.Add(new MergedRating
                {
                    Source = "tmdb",
                    Value = Math.Round(tmdb.vote_average, 1),
                    Votes = tmdb.vote_count > 0 ? tmdb.vote_count : (int?)null
                });
            }

            if (omdb != null && omdb.ImdbRating.HasValue && omdb.ImdbRating.Value > 0)
            {
                merged.Ratings.Add(new MergedRating
                {
                    Source = "imdb",
                    Value = omdb.ImdbRating.Value,
                    Votes = omdb.ImdbVotes
                });
            }

            if (douban != null && douban.Rating > 0)
            {
                merged.Ratings.Add(new MergedRating
                {
                    Source = "douban",
                    Value = douban.Rating,
                    Votes = douban.Votes > 0 ? douban.Votes : (int?)null
                });
            }

            var primary = merged.PrimaryRating;
            if (primary != null)
            {
                primary.IsDefault = true;
            }

            // ── 图片：海报 TMDB → 豆瓣；背景 TMDB → Fanart.tv；logo 只有 Fanart.tv 有 ──
            merged.PosterUrl = FirstNonEmpty(
                tmdb == null ? null : TmdbClient.ImageUrl(cfg.PosterSize, tmdb.poster_path),
                douban == null ? null : douban.PosterUrl,
                fanart == null ? null : fanart.PosterUrl);

            merged.BackdropUrl = cfg.PreferFanartBackdrop
                ? FirstNonEmpty(fanart == null ? null : fanart.BackgroundUrl,
                    tmdb == null ? null : TmdbClient.ImageUrl(cfg.BackdropSize, tmdb.backdrop_path))
                : FirstNonEmpty(tmdb == null ? null : TmdbClient.ImageUrl(cfg.BackdropSize, tmdb.backdrop_path),
                    fanart == null ? null : fanart.BackgroundUrl);

            merged.LogoUrl = fanart == null ? null : fanart.LogoUrl;
            merged.ClearArtUrl = fanart == null ? null : fanart.ClearArtUrl;

            if (fanart != null && (!string.IsNullOrWhiteSpace(fanart.LogoUrl) || !string.IsNullOrWhiteSpace(fanart.BackgroundUrl)))
            {
                merged.Sources.Add("fanart");
            }

            return merged;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
            {
                return null;
            }

            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return null;
        }

        private static IEnumerable<string> Split(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase))
            {
                return new string[0];
            }

            return value
                .Split(new[] { ',', '，', '/', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => v.Trim())
                .Where(v => v.Length > 0 && !string.Equals(v, "N/A", StringComparison.OrdinalIgnoreCase));
        }
    }
}
