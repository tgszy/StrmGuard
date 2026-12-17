using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using StrmGuard.Core;

namespace StrmGuard.Tuning
{
    /// <summary>一次批量修改要动哪些项；null = 不动这一项。</summary>
    public class LibraryPatch
    {
        public bool? RealtimeMonitor { get; set; }
        public bool? EnableTmdb { get; set; }
        public bool? MultiVersionByMetadata { get; set; }
        public bool? SaveLocalMetadata { get; set; }
        public string SubtitleLanguages { get; set; }
        public string PreferredMetadataLanguage { get; set; }
    }

    /// <summary>
    /// 批量读写 Emby 媒体库设置。
    ///
    /// 全部走反射：Emby 4.8 / 4.9.0.x / 4.9.1.x / 4.10 的 <c>LibraryOptions</c> 字段并不完全一致
    /// （例如 <c>EnableMultiVersionByMetadata</c> 是 4.9 之后才有的），编译期引用 4.9.1.90，
    /// 运行期缺哪个属性就跳过哪个，而不是整个接口 500。
    ///
    /// 写回用 <c>CollectionFolder.UpdateLibraryOptions(LibraryOptions)</c> —— 这是 Emby 自己的落盘路径，
    /// 会顺带刷 CollectionFolder 缓存，**不要**自己去改 options.xml。
    /// </summary>
    public static class LibraryOptionsService
    {
        private const string TmdbName = "TheMovieDb";
        private static readonly string[] TmdbTypes = { "Movie", "Series" };

        private static readonly Dictionary<string, string> LanguageAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "zh", "chi" }, { "zh-cn", "chi" }, { "zh-hans", "chi" }, { "chs", "chi" },
                { "zh-tw", "chi" }, { "zh-hant", "chi" }, { "cht", "chi" },
                { "zho", "chi" }, { "cn", "chi" },
                { "en", "eng" }, { "eng", "eng" }, { "en-us", "eng" },
                { "ja", "jpn" }, { "jp", "jpn" }, { "jpn", "jpn" },
                { "ko", "kor" }, { "kor", "kor" }
            };

        // ────────────────────────────── 读取 ──────────────────────────────

        public static List<object> List(ILibraryManager libraryManager, PluginConfiguration cfg)
        {
            var result = new List<object>();
            var scope = new HashSet<string>(LibraryScope.ParseIds(cfg), StringComparer.OrdinalIgnoreCase);

            foreach (var folder in LibraryScope.SafeFolders(libraryManager))
            {
                var id = LibraryScope.IdOf(folder);
                var options = GetOptions(libraryManager, folder);
                var writable = FindFolder(libraryManager, id) != null;

                result.Add(new
                {
                    id,
                    name = folder.Name,
                    type = folder.CollectionType ?? "",
                    paths = folder.Locations == null ? new string[0] : folder.Locations,
                    selected = scope.Count == 0 || (id != null && scope.Contains(id)),
                    writable,
                    realtime = ReadBool(options, "EnableRealtimeMonitor"),
                    saveLocalMetadata = ReadBool(options, "SaveLocalMetadata"),
                    // 4.10 有 EnableMultiVersionByMetadata / ByFiles；
                    // 4.9.0.38 只有反向的 DisableMultiVersionItems（false = 允许合并）
                    multiVersionByMetadata = ReadMultiVersion(options),
                    multiVersionByFiles = ReadBool(options, "EnableMultiVersionByFiles"),
                    subtitleLanguages = string.Join(",", ReadStrings(options, "SubtitleDownloadLanguages") ?? new string[0]),
                    preferredMetadataLanguage = ReadString(options, "PreferredMetadataLanguage"),
                    tmdb = HasFetcher(options, TmdbName),
                    refreshIntervalDays = ReadInt(options, "AutomaticRefreshIntervalDays")
                });
            }

            return result;
        }

        public static object GetOptions(ILibraryManager libraryManager, VirtualFolderInfo folder)
        {
            var id = LibraryScope.IdOf(folder);

            var collection = FindFolder(libraryManager, id);
            if (collection != null)
            {
                try
                {
                    var method = collection.GetType().GetMethod("GetLibraryOptions", Type.EmptyTypes);
                    if (method != null)
                    {
                        return method.Invoke(collection, null);
                    }
                }
                catch (Exception)
                {
                    // 落到下面的 VirtualFolderInfo 上
                }
            }

            // 老版本没有 ItemId，退回 VirtualFolderInfo.LibraryOptions —— 同样走反射
            try
            {
                var prop = folder == null ? null : folder.GetType().GetProperty("LibraryOptions");
                return prop == null ? null : prop.GetValue(folder, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static CollectionFolder FindFolder(ILibraryManager libraryManager, string id)
        {
            if (libraryManager == null || string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            long numeric;
            if (!long.TryParse(id, out numeric))
            {
                return null;
            }

            try
            {
                return libraryManager.GetItemById(numeric) as CollectionFolder;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ────────────────────────────── 写入 ──────────────────────────────

        /// <summary>对指定库应用补丁，返回人类可读的改动列表。</summary>
        public static List<string> Apply(ILibraryManager libraryManager, IEnumerable<string> ids, LibraryPatch patch,
            List<string> errors)
        {
            var changes = new List<string>();
            if (libraryManager == null || patch == null)
            {
                return changes;
            }

            var wanted = ids == null ? new List<string>() : ids.Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
            var folders = LibraryScope.SafeFolders(libraryManager)
                .Where(f => wanted.Count == 0 ||
                            wanted.Contains(LibraryScope.IdOf(f) ?? "", StringComparer.OrdinalIgnoreCase) ||
                            wanted.Contains(f.Name ?? "", StringComparer.OrdinalIgnoreCase))
                .ToList();

            foreach (var folder in folders)
            {
                var label = folder.Name ?? LibraryScope.IdOf(folder);

                var collection = FindFolder(libraryManager, LibraryScope.IdOf(folder));
                if (collection == null)
                {
                    errors.Add(label + "：找不到库条目（该 Emby 版本上不支持下写，或用的是旧式媒体路径）");
                    continue;
                }

                var options = GetOptions(libraryManager, folder);
                if (options == null)
                {
                    errors.Add(label + "：读不到 LibraryOptions");
                    continue;
                }

                var touched = new List<string>();

                if (patch.RealtimeMonitor.HasValue)
                {
                    if (SetBool(options, "EnableRealtimeMonitor", patch.RealtimeMonitor.Value))
                    {
                        touched.Add("实时监控=" + (patch.RealtimeMonitor.Value ? "开" : "关"));
                    }
                    else
                    {
                        errors.Add(label + "：该版本没有 EnableRealtimeMonitor，实时监控未改");
                    }
                }

                if (patch.SaveLocalMetadata.HasValue)
                {
                    if (SetBool(options, "SaveLocalMetadata", patch.SaveLocalMetadata.Value))
                    {
                        touched.Add("保存本地元数据=" + (patch.SaveLocalMetadata.Value ? "开" : "关"));
                    }
                    else
                    {
                        errors.Add(label + "：该版本没有 SaveLocalMetadata，未改");
                    }
                }

                if (patch.MultiVersionByMetadata.HasValue)
                {
                    string how;
                    if (SetMultiVersion(options, patch.MultiVersionByMetadata.Value, out how))
                    {
                        touched.Add("按元数据合并多版本=" + (patch.MultiVersionByMetadata.Value ? "开" : "关") + how);
                    }
                    else
                    {
                        errors.Add(label + "：该版本两个多版本开关都写不进去（缺 EnableMultiVersionByMetadata / DisableMultiVersionItems）");
                    }
                }

                if (!string.IsNullOrWhiteSpace(patch.PreferredMetadataLanguage))
                {
                    if (SetString(options, "PreferredMetadataLanguage", patch.PreferredMetadataLanguage.Trim()))
                    {
                        touched.Add("元数据语言=" + patch.PreferredMetadataLanguage.Trim());
                    }
                    else
                    {
                        errors.Add(label + "：该版本没有 PreferredMetadataLanguage，未改");
                    }
                }

                if (!string.IsNullOrWhiteSpace(patch.SubtitleLanguages))
                {
                    var langs = NormalizeLanguages(patch.SubtitleLanguages);
                    if (langs.Length > 0)
                    {
                        if (SetStrings(options, "SubtitleDownloadLanguages", langs))
                        {
                            touched.Add("字幕下载语言=" + string.Join(",", langs));
                        }
                        else
                        {
                            errors.Add(label + "：该版本没有 SubtitleDownloadLanguages，字幕语言未改");
                        }
                    }
                }

                if (patch.EnableTmdb.HasValue)
                {
                    var picked = SetFetchers(options, TmdbName, patch.EnableTmdb.Value);
                    if (picked)
                    {
                        touched.Add(patch.EnableTmdb.Value ? "元数据/图片抓取=TMDb 优先" : "已移除 TMDb 抓取");
                    }
                    else
                    {
                        errors.Add(label + "：TypeOptions 读不到或不可写，TMDb 抓取器未改");
                    }
                }

                if (touched.Count == 0)
                {
                    continue;
                }

                try
                {
                    var method = collection.GetType().GetMethod("UpdateLibraryOptions", new[] { options.GetType() });
                    if (method == null)
                    {
                        errors.Add(label + "：当前 Emby 没有 UpdateLibraryOptions，无法写回（需 4.8+）");
                        continue;
                    }

                    method.Invoke(collection, new[] { options });
                    changes.Add(label + "：" + string.Join("；", touched));
                }
                catch (Exception ex)
                {
                    errors.Add(label + "：写回失败 " + Unwrap(ex).Message);
                }
            }

            return changes;
        }

        public static string[] NormalizeLanguages(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new string[0];
            }

            var parts = raw.Split(new[] { ',', ';', ' ', '|' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<string>();
            foreach (var part in parts)
            {
                var key = part.Trim();
                if (key.Length == 0)
                {
                    continue;
                }

                string mapped;
                var value = LanguageAliases.TryGetValue(key, out mapped) ? mapped : key.ToLowerInvariant();
                if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(value);
                }
            }

            return result.ToArray();
        }

        /// <summary>把某个抓取器放到 TypeOptions[].MetadataFetchers / ImageFetchers 的首位或移除。</summary>
        private static bool SetFetchers(object options, string fetcher, bool enable)
        {
            var prop = options.GetType().GetProperty("TypeOptions");
            if (prop == null)
            {
                return false;
            }

            var array = prop.GetValue(options, null) as Array;
            var elementType = prop.PropertyType.IsArray ? prop.PropertyType.GetElementType() : null;
            if (elementType == null)
            {
                return false;
            }

            var list = new List<object>();
            var existing = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            if (array != null)
            {
                foreach (var item in array)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    var type = ReadString(item, "Type");
                    if (!string.IsNullOrEmpty(type))
                    {
                        existing[type] = item;
                    }

                    list.Add(item);
                }
            }

            foreach (var type in TmdbTypes)
            {
                object entry;
                if (!existing.TryGetValue(type, out entry))
                {
                    if (!enable)
                    {
                        continue;
                    }

                    entry = Activator.CreateInstance(elementType);
                    SetString(entry, "Type", type);
                    list.Add(entry);
                }

                SetOne(entry, "MetadataFetchers", "MetadataFetcherOrder", fetcher, enable);
                SetOne(entry, "ImageFetchers", "ImageFetcherOrder", fetcher, enable);
            }

            var result = Array.CreateInstance(elementType, list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                result.SetValue(list[i], i);
            }

            try
            {
                prop.SetValue(options, result, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SetOne(object entry, string fetchersProp, string orderProp, string fetcher, bool enable)
        {
            var current = ReadStrings(entry, fetchersProp) ?? new string[0];
            var list = current.Where(v => !string.Equals(v, fetcher, StringComparison.OrdinalIgnoreCase)).ToList();

            if (enable)
            {
                list.Insert(0, fetcher);
            }
            else if (list.Count == current.Length)
            {
                return;
            }

            SetStrings(entry, fetchersProp, list.ToArray());
            SetStrings(entry, orderProp, list.ToArray());
        }

        private static bool HasFetcher(object options, string fetcher)
        {
            var prop = options == null ? null : options.GetType().GetProperty("TypeOptions");
            var array = prop == null ? null : prop.GetValue(options, null) as IEnumerable;
            if (array == null)
            {
                return false;
            }

            foreach (var entry in array)
            {
                var fetchers = ReadStrings(entry, "MetadataFetchers");
                if (fetchers != null && fetchers.Any(f => string.Equals(f, fetcher, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        // ─────────────────────── 反射读写小工具 ───────────────────────

        private static bool HasProp(object target, string name)
        {
            return target != null && !string.IsNullOrEmpty(name) && target.GetType().GetProperty(name) != null;
        }

        /// <summary>读「按元数据合并多版本」：新版本看 EnableMultiVersionByMetadata，老版本看反向的 DisableMultiVersionItems。</summary>
        private static bool ReadMultiVersion(object options)
        {
            if (HasProp(options, "EnableMultiVersionByMetadata"))
            {
                return ReadBool(options, "EnableMultiVersionByMetadata");
            }

            if (HasProp(options, "DisableMultiVersionItems"))
            {
                return !ReadBool(options, "DisableMultiVersionItems");
            }

            return false;
        }

        /// <summary>写「按元数据合并多版本」，老版本自动换算成 DisableMultiVersionItems 的反向值。</summary>
        private static bool SetMultiVersion(object options, bool value, out string how)
        {
            how = "";
            if (SetBool(options, "EnableMultiVersionByMetadata", value))
            {
                return true;
            }

            if (SetBool(options, "DisableMultiVersionItems", !value))
            {
                how = "（老版本：写 DisableMultiVersionItems=" + (!value ? "true" : "false") + "）";
                return true;
            }

            return false;
        }

        private static Exception Unwrap(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null)
            {
                ex = ex.InnerException;
            }

            return ex;
        }

        private static object GetProp(object target, string name)
        {
            if (target == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            try
            {
                var prop = target.GetType().GetProperty(name);
                return prop == null ? null : prop.GetValue(target, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool ReadBool(object target, string name)
        {
            var value = GetProp(target, name);
            return value is bool && (bool)value;
        }

        private static string ReadString(object target, string name)
        {
            return GetProp(target, name) as string;
        }

        private static int ReadInt(object target, string name)
        {
            var value = GetProp(target, name);
            return value is int ? (int)value : 0;
        }

        private static string[] ReadStrings(object target, string name)
        {
            return GetProp(target, name) as string[];
        }

        private static bool SetBool(object target, string name, bool value)
        {
            var prop = target == null ? null : target.GetType().GetProperty(name);
            if (prop == null || !prop.CanWrite)
            {
                return false;
            }

            try
            {
                prop.SetValue(target, value, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SetString(object target, string name, string value)
        {
            var prop = target == null ? null : target.GetType().GetProperty(name);
            if (prop == null || !prop.CanWrite || value == null)
            {
                return false;
            }

            try
            {
                prop.SetValue(target, value, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SetStrings(object target, string name, string[] value)
        {
            var prop = target == null ? null : target.GetType().GetProperty(name);
            if (prop == null || !prop.CanWrite || value == null)
            {
                return false;
            }

            try
            {
                prop.SetValue(target, value, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
