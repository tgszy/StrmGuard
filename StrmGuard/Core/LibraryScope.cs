using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace StrmGuard.Core
{
    /// <summary>
    /// 媒体库范围：把插件的动作限制在用户勾选的库内。
    /// 空范围 = 不限制（老行为），这样升级上来的人不会被默默改掉处理范围。
    /// </summary>
    public static class LibraryScope
    {
        public static string[] ParseIds(PluginConfiguration cfg)
        {
            var raw = cfg == null ? null : cfg.LibraryScopeIds;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new string[0];
            }

            return raw.Split(new[] { ',', ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>
        /// 库的稳定标识：优先 ItemId（Emby 4.8+ 才有这个属性），退回 Id / Guid。
        /// 全走反射，4.9.0.x 上没有 ItemId 也不会抛 MissingMethodException。
        /// </summary>
        public static string IdOf(VirtualFolderInfo folder)
        {
            if (folder == null)
            {
                return null;
            }

            foreach (var name in new[] { "ItemId", "Id", "Guid" })
            {
                try
                {
                    var prop = folder.GetType().GetProperty(name);
                    var value = prop == null ? null : prop.GetValue(folder, null) as string;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value;
                    }
                }
                catch (Exception)
                {
                    // 这个属性在当前 Emby 版本上不存在，试下一个
                }
            }

            return null;
        }

        public static List<VirtualFolderInfo> SafeFolders(ILibraryManager libraryManager)
        {
            try
            {
                var folders = libraryManager == null ? null : libraryManager.GetVirtualFolders();
                return folders ?? new List<VirtualFolderInfo>();
            }
            catch (Exception)
            {
                return new List<VirtualFolderInfo>();
            }
        }

        public static List<VirtualFolderInfo> GetSelected(PluginConfiguration cfg, ILibraryManager libraryManager)
        {
            var all = SafeFolders(libraryManager);
            var ids = ParseIds(cfg);
            if (ids.Length == 0)
            {
                return all;
            }

            var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            return all.Where(f =>
                (IdOf(f) != null && set.Contains(IdOf(f))) ||
                (!string.IsNullOrWhiteSpace(f.Name) && set.Contains(f.Name))).ToList();
        }

        /// <summary>勾选库的物理路径；返回空数组表示「不限制」。</summary>
        public static string[] ResolveScopePaths(PluginConfiguration cfg, ILibraryManager libraryManager)
        {
            if (ParseIds(cfg).Length == 0)
            {
                return new string[0];
            }

            var paths = new List<string>();
            foreach (var folder in GetSelected(cfg, libraryManager))
            {
                if (folder.Locations == null)
                {
                    continue;
                }

                foreach (var location in folder.Locations)
                {
                    if (!string.IsNullOrWhiteSpace(location) &&
                        !paths.Contains(location, StringComparer.OrdinalIgnoreCase))
                    {
                        paths.Add(location);
                    }
                }
            }

            return paths.ToArray();
        }

        public static bool InScope(string path, string[] scopePaths)
        {
            if (scopePaths == null || scopePaths.Length == 0)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            foreach (var root in scopePaths)
            {
                if (IsUnder(path, root))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>path 是否落在 root 之下（含自身），忽略大小写与分隔符差异。</summary>
        public static bool IsUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            var a = path.Replace('\\', '/').TrimEnd('/');
            var b = root.Replace('\\', '/').TrimEnd('/');

            return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
                   a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>两个路径是否重叠（一个是另一个的父目录）。</summary>
        public static bool Overlaps(string a, string b)
        {
            return IsUnder(a, b) || IsUnder(b, a);
        }
    }
}
