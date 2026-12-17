using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace StrmGuard.Core
{
    /// <summary>
    /// .strm 文件读取。Emby 只认第一行有效内容，这里保持一致，并容忍 BOM、注释行和引号。
    /// </summary>
    public static class StrmFile
    {
        public static bool IsStrmPath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 文件名是否带 SxxExx 剧集标记。只用来给「放错库类型」提个醒，
        /// 不参与任何解析——真正的命名解析交给 Emby 自己。
        /// </summary>
        public static bool LooksLikeEpisode(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return Regex.IsMatch(name, @"(^|[^A-Za-z0-9])S\d{1,2}\s*E\d{1,3}([^0-9]|$)", RegexOptions.IgnoreCase);
        }

        /// <summary>读取 strm 指向的目标地址；读不到返回 null。</summary>
        public static string ReadTarget(string strmPath)
        {
            try
            {
                if (!File.Exists(strmPath))
                {
                    return null;
                }

                using (var stream = new FileStream(strmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        var value = Clean(line);
                        if (value.Length == 0)
                        {
                            continue;
                        }

                        // 兼容 #EXTINF / #KODIPROP 之类的播放列表指令
                        if (value.StartsWith("#", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        return value;
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }

            return null;
        }

        private static string Clean(string raw)
        {
            if (raw == null)
            {
                return string.Empty;
            }

            var value = raw.Trim().Trim('\uFEFF').Trim();

            if (value.Length >= 2)
            {
                var first = value[0];
                var last = value[value.Length - 1];
                if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
                {
                    value = value.Substring(1, value.Length - 2).Trim();
                }
            }

            return value;
        }

        /// <summary>
        /// 从根目录里枚举 strm 文件，跳过排除目录。
        /// </summary>
        public static IEnumerable<string> EnumerateStrmFiles(string root, string[] excludeFolderNames)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return results;
            }

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (excludeFolderNames != null)
            {
                foreach (var name in excludeFolderNames)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        skip.Add(name.Trim());
                    }
                }
            }

            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var current = stack.Pop();

                string[] files;
                try
                {
                    files = Directory.GetFiles(current, "*.strm", SearchOption.TopDirectoryOnly);
                }
                catch (Exception)
                {
                    files = new string[0];
                }

                foreach (var file in files)
                {
                    results.Add(file);
                }

                string[] dirs;
                try
                {
                    dirs = Directory.GetDirectories(current);
                }
                catch (Exception)
                {
                    dirs = new string[0];
                }

                foreach (var dir in dirs)
                {
                    var name = Path.GetFileName(dir);
                    if (skip.Contains(name))
                    {
                        continue;
                    }

                    // 跳过隐藏目录和 http 服务端生成的元数据目录
                    if (name.StartsWith(".", StringComparison.Ordinal) || name.StartsWith("@", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    stack.Push(dir);
                }
            }

            return results;
        }

        public static string[] SplitRoots(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new string[0];
            }

            var list = new List<string>();
            foreach (var piece in raw.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var value = piece.Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                value = Environment.ExpandEnvironmentVariables(value);
                list.Add(value);
            }

            return list.ToArray();
        }
    }
}
