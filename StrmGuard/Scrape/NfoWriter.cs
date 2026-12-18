using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace StrmGuard.Scrape
{
    /// <summary>
    /// 生成 Emby/Kodi 都能读的 NFO。
    /// 单文件 strm 用 &lt;文件名&gt;.nfo；同时补一份 movie.nfo，兼容按文件夹识别的库。
    /// </summary>
    public static class NfoWriter
    {
        /// <summary>
        /// XmlWriter 走 StringBuilder 时，XML 声明会写成 encoding="utf-16"（因为 StringWriter 报的是 UTF-16），
        /// 而文件实际用 UTF-8 无 BOM 落盘，Kodi/Emby 读中文时容易乱码。这里强制声明成 utf-8。
        /// </summary>
        private sealed class Utf8StringWriter : StringWriter
        {
            public Utf8StringWriter(StringBuilder sb)
                : base(sb, CultureInfo.InvariantCulture)
            {
            }

            public override Encoding Encoding
            {
                get { return new UTF8Encoding(false); }
            }
        }
        public static string BuildMovieNfo(TmdbMovie movie)
        {
            if (movie == null)
            {
                return null;
            }

            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = false
            };

            using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("movie");

                WriteElement(writer, "title", movie.title);
                WriteElement(writer, "originaltitle", movie.original_title);
                WriteElement(writer, "sorttitle", movie.title);
                WriteElement(writer, "year", movie.Year.HasValue ? movie.Year.Value.ToString(CultureInfo.InvariantCulture) : "");
                WriteElement(writer, "premiered", movie.release_date);
                WriteElement(writer, "releasedate", movie.release_date);
                WriteElement(writer, "plot", movie.overview);
                WriteElement(writer, "tagline", movie.tagline);
                WriteElement(writer, "runtime", movie.runtime.HasValue ? movie.runtime.Value.ToString(CultureInfo.InvariantCulture) : "");
                WriteElement(writer, "status", movie.status);

                if (movie.vote_average > 0)
                {
                    WriteElement(writer, "rating", movie.vote_average.ToString("0.0", CultureInfo.InvariantCulture));
                    WriteElement(writer, "votes", movie.vote_count.ToString(CultureInfo.InvariantCulture));
                }

                if (movie.genres != null)
                {
                    foreach (var genre in movie.genres.Where(g => !string.IsNullOrWhiteSpace(g.name)))
                    {
                        WriteElement(writer, "genre", genre.name);
                    }
                }

                if (movie.production_companies != null && movie.production_companies.Count > 0)
                {
                    WriteElement(writer, "studio", movie.production_companies[0].name);
                }

                if (!string.IsNullOrWhiteSpace(movie.imdb_id))
                {
                    WriteElement(writer, "imdbid", movie.imdb_id);
                    WriteUniqueId(writer, "imdb", movie.imdb_id);
                }

                if (movie.id > 0)
                {
                    WriteElement(writer, "tmdbid", movie.id.ToString(CultureInfo.InvariantCulture));
                    WriteUniqueId(writer, "tmdb", movie.id.ToString(CultureInfo.InvariantCulture));
                }

                if (movie.credits != null && movie.credits.crew != null)
                {
                    foreach (var director in movie.credits.crew.Where(c => string.Equals(c.job, "Director", StringComparison.OrdinalIgnoreCase)))
                    {
                        WriteElement(writer, "director", director.name);
                    }

                    foreach (var writerName in movie.credits.crew
                        .Where(c => string.Equals(c.department, "Writing", StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.name)
                        .Distinct()
                        .Take(3))
                    {
                        WriteElement(writer, "credits", writerName);
                    }
                }

                if (movie.credits != null && movie.credits.cast != null)
                {
                    foreach (var actor in movie.credits.cast.OrderBy(c => c.order).Take(15))
                    {
                        writer.WriteStartElement("actor");
                        WriteElement(writer, "name", actor.name);
                        WriteElement(writer, "role", actor.character);
                        WriteElement(writer, "order", actor.order.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrWhiteSpace(actor.profile_path))
                        {
                            WriteElement(writer, "thumb", TmdbClient.ImageUrl("w185", actor.profile_path));
                        }

                        writer.WriteEndElement();
                    }
                }

                WriteElement(writer, "language", movie.original_language);
                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        /// <summary>
        /// 多源聚合后的电影 NFO：写多评分、多 uniqueid、分级。
        /// Emby 认 &lt;ratings&gt; 里的子项做"多评分来源"，主 &lt;rating&gt; 只放一个（默认源）。
        /// </summary>
        /// <summary>
        /// 剧集级 tvshow.nfo（写在剧集根目录）。Emby 读它拿 tmdbid 与标题，
        /// 海报另外由 ArtworkDownloader 落成 poster.jpg，两条腿都靠插件自己走代理。
        /// </summary>
        public static string BuildTvShowNfo(TmdbTv tv)
        {
            if (tv == null)
            {
                return null;
            }

            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = false
            };

            using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("tvshow");

                WriteElement(writer, "title", tv.name);
                WriteElement(writer, "originaltitle", tv.original_name);
                WriteElement(writer, "sorttitle", tv.name);
                WriteElement(writer, "year", tv.Year.HasValue ? tv.Year.Value.ToString(CultureInfo.InvariantCulture) : "");
                WriteElement(writer, "premiered", tv.first_air_date);
                WriteElement(writer, "plot", tv.overview);
                WriteElement(writer, "tagline", tv.tagline);
                WriteElement(writer, "status", tv.status);

                if (tv.number_of_seasons.HasValue && tv.number_of_seasons.Value > 0)
                {
                    WriteElement(writer, "season", tv.number_of_seasons.Value.ToString(CultureInfo.InvariantCulture));
                }

                if (tv.number_of_episodes.HasValue && tv.number_of_episodes.Value > 0)
                {
                    WriteElement(writer, "episode", tv.number_of_episodes.Value.ToString(CultureInfo.InvariantCulture));
                }

                if (tv.vote_average > 0)
                {
                    WriteElement(writer, "rating", tv.vote_average.ToString("0.0", CultureInfo.InvariantCulture));
                    WriteElement(writer, "votes", tv.vote_count.ToString(CultureInfo.InvariantCulture));
                }

                if (tv.genres != null)
                {
                    foreach (var genre in tv.genres.Where(g => !string.IsNullOrWhiteSpace(g.name)))
                    {
                        WriteElement(writer, "genre", genre.name);
                    }
                }

                if (tv.external_ids != null && !string.IsNullOrWhiteSpace(tv.external_ids.imdb_id))
                {
                    WriteElement(writer, "imdbid", tv.external_ids.imdb_id);
                    WriteUniqueId(writer, "imdb", tv.external_ids.imdb_id);
                }

                if (tv.external_ids != null && !string.IsNullOrWhiteSpace(tv.external_ids.tvdb_id))
                {
                    WriteUniqueId(writer, "tvdb", tv.external_ids.tvdb_id);
                }

                if (tv.id > 0)
                {
                    WriteElement(writer, "tmdbid", tv.id.ToString(CultureInfo.InvariantCulture));
                    WriteUniqueId(writer, "tmdb", tv.id.ToString(CultureInfo.InvariantCulture));
                }

                if (tv.credits != null && tv.credits.cast != null)
                {
                    foreach (var actor in tv.credits.cast.OrderBy(c => c.order).Take(15))
                    {
                        writer.WriteStartElement("actor");
                        WriteElement(writer, "name", actor.name);
                        WriteElement(writer, "role", actor.character);
                        WriteElement(writer, "order", actor.order.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrWhiteSpace(actor.profile_path))
                        {
                            WriteElement(writer, "thumb", TmdbClient.ImageUrl("w185", actor.profile_path));
                        }

                        writer.WriteEndElement();
                    }
                }

                WriteElement(writer, "language", tv.original_language);
                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        public static string BuildMovieNfo(MergedMovie movie)
        {
            if (movie == null)
            {
                return null;
            }

            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = false
            };

            using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("movie");

                WriteElement(writer, "title", movie.Title);
                WriteElement(writer, "originaltitle", movie.OriginalTitle);
                WriteElement(writer, "sorttitle", movie.Title);
                WriteElement(writer, "year", movie.Year.HasValue ? movie.Year.Value.ToString(CultureInfo.InvariantCulture) : "");
                WriteElement(writer, "premiered", movie.ReleaseDate);
                WriteElement(writer, "releasedate", movie.ReleaseDate);
                WriteElement(writer, "plot", movie.Overview);
                WriteElement(writer, "tagline", movie.Tagline);
                WriteElement(writer, "runtime", movie.RuntimeMinutes.HasValue
                    ? movie.RuntimeMinutes.Value.ToString(CultureInfo.InvariantCulture)
                    : "");
                WriteElement(writer, "status", movie.Status);
                WriteElement(writer, "mpaa", movie.Rated);
                WriteElement(writer, "language", movie.OriginalLanguage);

                var primary = movie.PrimaryRating;
                if (primary != null)
                {
                    WriteElement(writer, "rating", primary.Value.ToString("0.0", CultureInfo.InvariantCulture));
                    if (primary.Votes.HasValue && primary.Votes.Value > 0)
                    {
                        WriteElement(writer, "votes", primary.Votes.Value.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (movie.Ratings.Count > 0)
                {
                    writer.WriteStartElement("ratings");
                    foreach (var rating in movie.Ratings)
                    {
                        writer.WriteStartElement("rating");
                        writer.WriteAttributeString("name", rating.Source);
                        writer.WriteAttributeString("max", rating.Max.ToString(CultureInfo.InvariantCulture));
                        if (rating.IsDefault)
                        {
                            writer.WriteAttributeString("default", "true");
                        }

                        WriteElement(writer, "value", rating.Value.ToString("0.0", CultureInfo.InvariantCulture));
                        if (rating.Votes.HasValue && rating.Votes.Value > 0)
                        {
                            WriteElement(writer, "votes", rating.Votes.Value.ToString(CultureInfo.InvariantCulture));
                        }

                        writer.WriteEndElement();
                    }

                    writer.WriteEndElement();
                }

                foreach (var genre in movie.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct())
                {
                    WriteElement(writer, "genre", genre);
                }

                WriteElement(writer, "studio", movie.Studio);

                if (!string.IsNullOrWhiteSpace(movie.ImdbId))
                {
                    WriteElement(writer, "imdbid", movie.ImdbId);
                    WriteUniqueId(writer, "imdb", movie.ImdbId);
                }

                if (!string.IsNullOrWhiteSpace(movie.TmdbId))
                {
                    WriteElement(writer, "tmdbid", movie.TmdbId);
                    WriteUniqueId(writer, "tmdb", movie.TmdbId);
                }

                if (!string.IsNullOrWhiteSpace(movie.DoubanId))
                {
                    WriteUniqueId(writer, "douban", movie.DoubanId);
                }

                foreach (var director in movie.Directors.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct())
                {
                    WriteElement(writer, "director", director);
                }

                foreach (var writerName in movie.Writers.Where(w => !string.IsNullOrWhiteSpace(w)).Distinct().Take(3))
                {
                    WriteElement(writer, "credits", writerName);
                }

                foreach (var actor in movie.Actors.Where(a => a != null && !string.IsNullOrWhiteSpace(a.Name)))
                {
                    writer.WriteStartElement("actor");
                    WriteElement(writer, "name", actor.Name);
                    WriteElement(writer, "role", actor.Role);
                    WriteElement(writer, "order", actor.Order.ToString(CultureInfo.InvariantCulture));
                    WriteElement(writer, "thumb", actor.Thumb);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        public static string BuildEpisodeNfo(string seriesTitle, int? year, TmdbEpisode episode)
        {
            return BuildEpisodeNfo(seriesTitle, year, episode, null, null);
        }

        /// <summary>
        /// 单集 NFO。<paramref name="thumb"/> 是剧照（相对同目录的文件名或 http 地址）。
        /// 0.1.30 补：以前完全不写 &lt;thumb&gt;，Emby 详情页的单集剧照永远是空的。
        /// </summary>
        public static string BuildEpisodeNfo(string seriesTitle, int? year, TmdbEpisode episode, string thumb, string episodeTitle)
        {
            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false)
            };

            using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("episodedetails");

                var title = string.IsNullOrWhiteSpace(episodeTitle)
                    ? (episode == null ? "" : episode.name)
                    : episodeTitle;
                WriteElement(writer, "title", title);
                WriteElement(writer, "showtitle", seriesTitle);
                WriteElement(writer, "season", episode == null
                    ? ""
                    : episode.season_number.ToString(CultureInfo.InvariantCulture));
                WriteElement(writer, "episode", episode == null
                    ? ""
                    : episode.episode_number.ToString(CultureInfo.InvariantCulture));
                WriteElement(writer, "plot", episode == null ? "" : episode.overview);
                WriteElement(writer, "aired", episode == null ? "" : episode.air_date);
                WriteElement(writer, "year", year.HasValue ? year.Value.ToString(CultureInfo.InvariantCulture) : "");
                WriteElement(writer, "thumb", thumb);

                if (episode != null && episode.runtime.HasValue)
                {
                    WriteElement(writer, "runtime", episode.runtime.Value.ToString(CultureInfo.InvariantCulture));
                }

                if (episode != null && episode.vote_average > 0)
                {
                    WriteElement(writer, "rating", episode.vote_average.ToString("0.0", CultureInfo.InvariantCulture));
                }

                if (episode != null && episode.credits != null)
                {
                    var cast = new List<TmdbCast>();
                    if (episode.credits.guest_stars != null)
                    {
                        cast.AddRange(episode.credits.guest_stars);
                    }

                    if (episode.credits.cast != null)
                    {
                        cast.AddRange(episode.credits.cast);
                    }

                    foreach (var actor in cast.Take(10))
                    {
                        writer.WriteStartElement("actor");
                        WriteElement(writer, "name", actor.name);
                        WriteElement(writer, "role", actor.character);
                        writer.WriteEndElement();
                    }

                    if (episode.credits.crew != null)
                    {
                        foreach (var director in episode.credits.crew.Where(c => string.Equals(c.job, "Director", StringComparison.OrdinalIgnoreCase)))
                        {
                            WriteElement(writer, "director", director.name);
                        }
                    }
                }

                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        private static void WriteUniqueId(XmlWriter writer, string type, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            writer.WriteStartElement("uniqueid");
            writer.WriteAttributeString("type", type);
            writer.WriteAttributeString("default", "true");
            writer.WriteString(value);
            writer.WriteEndElement();
        }

        private static void WriteElement(XmlWriter writer, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            writer.WriteElementString(name, value);
        }

        /// <summary>把剧集级 NFO 写进剧集根目录（tvshow.nfo）；返回实际路径。</summary>
        public static string WriteSeriesNfo(string seriesDir, string content, bool overwrite)
        {
            if (string.IsNullOrWhiteSpace(seriesDir) || string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            var path = Path.Combine(seriesDir, "tvshow.nfo");
            try
            {
                if (!overwrite && File.Exists(path))
                {
                    return path;
                }

                File.WriteAllText(path, content, new UTF8Encoding(false));
                return path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>把 NFO 写到 strm 同目录；返回实际写入的文件路径。</summary>
        public static string WriteSiblingNfo(string strmPath, string content, bool overwrite, bool alsoWriteMovieNfo)
        {
            if (string.IsNullOrWhiteSpace(strmPath) || string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            var dir = Path.GetDirectoryName(strmPath);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }

            var baseName = Path.GetFileNameWithoutExtension(strmPath);
            var primary = Path.Combine(dir, baseName + ".nfo");

            if (!overwrite && File.Exists(primary))
            {
                return primary;
            }

            File.WriteAllText(primary, content, new UTF8Encoding(false));

            if (alsoWriteMovieNfo)
            {
                var movieNfo = Path.Combine(dir, "movie.nfo");
                try
                {
                    if (overwrite || !File.Exists(movieNfo))
                    {
                        File.WriteAllText(movieNfo, content, new UTF8Encoding(false));
                    }
                }
                catch (Exception)
                {
                    // movie.nfo 只是兼容性补丁，失败不影响主流程
                }
            }

            return primary;
        }
    }
}
