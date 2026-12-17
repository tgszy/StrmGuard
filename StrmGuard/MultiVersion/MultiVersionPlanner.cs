using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using StrmGuard.Scrape;

namespace StrmGuard.MultiVersion
{
    public class MergeEntry
    {
        public string Path { get; set; }
        public string CurrentName { get; set; }
        public string Label { get; set; }
        public string NewName { get; set; }

        public bool Changed
        {
            get { return !string.Equals(CurrentName, NewName, StringComparison.Ordinal); }
        }
    }

    public class MergePlan
    {
        public string Directory { get; set; }
        public string BaseName { get; set; }
        public string Note { get; set; }
        public bool Actionable { get; set; }
        public List<MergeEntry> Entries { get; set; }

        public MergePlan()
        {
            Entries = new List<MergeEntry>();
        }
    }

    /// <summary>
    /// Emby 多版本合并的硬规则（官方文档 + 论坛实测）：
    ///   1) 所有版本必须在**同一个文件夹**；
    ///   2) 文件名必须严格等于「文件夹名 + 空格 + - + 空格 + 版本描述」，否则不合并；
    ///   3) 文件夹名里带 [tmdbid=xxx] 会导致不合并（Emby 已知行为）；
    ///   4) 单个条目最多显示 8 个版本。
    /// 本类只做「把 strm 按规则重命名」，不动内容、不发任何网络请求。
    /// </summary>
    public static class MultiVersionPlanner
    {
        private static readonly string[] ResolutionTokens = { "2160p", "1080p", "720p", "480p", "4k", "8k", "uhd" };
        private static readonly string[] SourceTokens = { "remux", "bluray", "blu-ray", "web-dl", "webdl", "webrip", "hdtv", "bdrip", "dvdrip" };
        private static readonly string[] CutTokens = { "导演剪辑", "加长", "未删减", "extended", "directors cut", "director's cut", "unrated", "imax", "theatrical", "剧场版" };

        public static List<MergePlan> Build(IEnumerable<string> strmPaths)
        {
            var plans = new List<MergePlan>();
            if (strmPaths == null)
            {
                return plans;
            }

            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in strmPaths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }

                var parsed = NameParser.Parse(path);
                if (parsed.IsEpisode || string.IsNullOrWhiteSpace(parsed.Title))
                {
                    continue; // 剧集按 SxxExx 合并，不需要重命名
                }

                var key = dir.ToLowerInvariant() + "||" + parsed.Title.ToLowerInvariant() + "||" + (parsed.Year ?? 0);
                if (!groups.ContainsKey(key))
                {
                    groups[key] = new List<string>();
                }

                groups[key].Add(path);
            }

            foreach (var group in groups.Values)
            {
                if (group.Count < 2)
                {
                    continue;
                }

                plans.Add(BuildPlan(group));
            }

            return plans.Where(p => p != null).ToList();
        }

        private static MergePlan BuildPlan(List<string> paths)
        {
            var dir = Path.GetDirectoryName(paths[0]);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }

            var dirName = new DirectoryInfo(dir).Name;
            var plan = new MergePlan { Directory = dir, BaseName = dirName };
            var blocked = false;

            if (dirName.IndexOf("[tmdbid=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dirName.IndexOf("{tmdb-", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                plan.Note = "文件夹名带 tmdbid 标签，Emby 不会自动合并；建议去掉标签再跑一次";
                blocked = true;
            }

            if (paths.Count > 8)
            {
                plan.Note = (plan.Note == null ? "" : plan.Note + "；") + "版本数 " + paths.Count + " 超过 Emby 上限 8";
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var order = 0;

            foreach (var path in paths.OrderByDescending(p => SizeOf(p)).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                order++;
                var current = Path.GetFileName(path);
                var label = ExtractLabel(current);
                if (string.IsNullOrWhiteSpace(label))
                {
                    label = "版本" + order;
                }

                if (!used.Add(label))
                {
                    label = label + " " + order;
                    used.Add(label);
                }

                var newName = dirName + " - " + label + ".strm";
                plan.Entries.Add(new MergeEntry
                {
                    Path = path,
                    CurrentName = current,
                    Label = label,
                    NewName = newName
                });
            }

            if (plan.Note == null)
            {
                plan.Note = plan.Entries.Any(e => e.Changed) ? "可合并" : "命名已符合规范";
            }

            plan.Actionable = !blocked && plan.Entries.Any(e => e.Changed);
            return plan;
        }

        /// <summary>从文件名里抽版本标签：优先分辨率，其次片源，再其次剪辑版，都没有就返回 null。</summary>
        public static string ExtractLabel(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            var name = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
            var parts = new List<string>();

            var resolution = ResolutionTokens.FirstOrDefault(t => Contains(name, t));
            if (resolution != null)
            {
                parts.Add(resolution == "4k" || resolution == "uhd" ? "2160p" : resolution);
            }

            var source = SourceTokens.FirstOrDefault(t => Contains(name, t));
            if (source != null)
            {
                parts.Add(source == "webdl" ? "WEB-DL" : source.ToUpperInvariant());
            }

            var cut = CutTokens.FirstOrDefault(t => Contains(name, t));
            if (cut != null)
            {
                parts.Add(cut);
            }

            if (parts.Count == 0)
            {
                return null;
            }

            return string.Join(" ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private static bool Contains(string haystack, string token)
        {
            var index = haystack.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            // 中文标签（导演剪辑 / 未删减 / 剧场版）后面常直接跟「版」「片」等字，
            // 做 ASCII 边界判断会永远命中不了，所以含非 ASCII 字符的 token 跳过边界检查。
            if (token.Any(c => c > 127))
            {
                return true;
            }

            // 避免 1080p 命中 1080i 之类的怪串：左右不能紧贴字母数字
            var leftOk = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            var rightIndex = index + token.Length;
            var rightOk = rightIndex >= haystack.Length || !char.IsLetterOrDigit(haystack[rightIndex]);
            return leftOk && rightOk;
        }

        private static long SizeOf(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 执行重命名。返回实际改名的文件数；冲突（目标已存在）会跳过并记日志。
        /// </summary>
        public static int Apply(MergePlan plan, bool renameCompanions, Action<string> log)
        {
            if (plan == null || plan.Entries == null)
            {
                return 0;
            }

            var changed = 0;
            var dir = plan.Directory;

            foreach (var entry in plan.Entries)
            {
                if (!entry.Changed)
                {
                    continue;
                }

                var target = Path.Combine(dir, entry.NewName);
                if (File.Exists(target))
                {
                    if (log != null)
                    {
                        log("目标已存在，跳过：" + entry.NewName);
                    }

                    continue;
                }

                try
                {
                    File.Move(entry.Path, target);
                    changed++;

                    if (renameCompanions)
                    {
                        RenameCompanions(dir, entry.CurrentName, entry.NewName, log);
                    }

                    if (log != null)
                    {
                        log("重命名：" + entry.CurrentName + " -> " + entry.NewName);
                    }
                }
                catch (Exception ex)
                {
                    if (log != null)
                    {
                        log("重命名失败 " + entry.CurrentName + "：" + ex.Message);
                    }
                }
            }

            return changed;
        }

        private static void RenameCompanions(string dir, string oldName, string newName, Action<string> log)
        {
            try
            {
                var oldBase = Path.GetFileNameWithoutExtension(oldName);
                var newBase = Path.GetFileNameWithoutExtension(newName);
                if (string.IsNullOrEmpty(oldBase) || string.IsNullOrEmpty(newBase) || oldBase == newBase)
                {
                    return;
                }

                foreach (var file in Directory.GetFiles(dir))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // 只改「以旧基名开头」的旁车文件：nfo / 字幕 / 图片 / mediainfo
                    if (!name.StartsWith(oldBase, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var rest = name.Substring(oldBase.Length);
                    if (rest.Length == 0 || (rest[0] != '.' && rest[0] != '-' && rest[0] != '_'))
                    {
                        continue;
                    }

                    var newPath = Path.Combine(dir, newBase + rest);
                    if (File.Exists(newPath))
                    {
                        continue;
                    }

                    File.Move(file, newPath);
                    if (log != null)
                    {
                        log("  旁车改名：" + name + " -> " + newBase + rest);
                    }
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log("  旁车改名失败：" + ex.Message);
                }
            }
        }

        public static string BuildReportCsv(List<MergePlan> plans)
        {
            var sb = new StringBuilder();
            sb.AppendLine("目录,目标基名,当前文件,版本标签,新文件名,状态/备注");

            foreach (var plan in plans)
            {
                foreach (var entry in plan.Entries)
                {
                    sb.Append(Csv(plan.Directory)).Append(',')
                      .Append(Csv(plan.BaseName)).Append(',')
                      .Append(Csv(entry.CurrentName)).Append(',')
                      .Append(Csv(entry.Label)).Append(',')
                      .Append(Csv(entry.NewName)).Append(',')
                      .Append(Csv(plan.Note)).AppendLine();
                }
            }

            return sb.ToString();
        }

        private static string Csv(string value)
        {
            if (value == null)
            {
                return "";
            }

            if (value.IndexOfAny(new[] { ',', '"', '\n' }) >= 0)
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }

            return value;
        }
    }
}
