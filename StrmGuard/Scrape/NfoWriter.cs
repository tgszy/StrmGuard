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

            using (var writer = XmlWriter.Create(sb, settings))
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
        public static string BuildEpisodeNfo(string seriesTitle, int? year, TmdbEpisode episode)
        {
            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false)
            };

            using (var writer = XmlWriter.Create(sb, settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("episodedetails");

                WriteElement(writer, "title", episode == null ? "" : episode.name);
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

