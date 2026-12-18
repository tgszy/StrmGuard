using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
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
                        errors.Add(label + "：TypeOptions 读不到或不可写，TMDb 元数据获取器未改");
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

        // ────────────────────────── 元数据获取器排序 ──────────────────────────

        /// <summary>把 collectionType（movies/tvshows）换算成 Emby 的 TypeOptions.Type（Movie/Series）。</summary>
        public static string EmbyTypeOf(string collectionType)
        {
            var v = (collectionType ?? "").Trim().ToLowerInvariant();
            if (v == "movies" || v == "movie") { return "Movie"; }
            if (v == "tvshows" || v == "tvshow" || v == "series") { return "Series"; }
            return null;
        }

        /// <summary>
        /// 枚举这台 Emby 上「所有」可用的元数据/图片元数据获取器名字（含还没启用的）。
        ///
        /// 之前的坑：列表只从库选项 MetadataFetchers 里读「已启用」的名字，
        /// 所以新装完豆瓣插件点「重新获取」永远看不到 Douban —— 它当然不在已启用列表里。
        /// 这里直接从容器导出（GetExports）里拿 provider 的 Name，才是「这台机器上有什么」。
        /// </summary>
        public static List<string> AllFetcherNames(IApplicationHost host)
        {
            return ProviderNames<IMetadataProvider>(host);
        }

        /// <summary>图片类元数据获取器（ImageFetchers 用），与元数据元数据获取器分开，避免互相写脏。</summary>
        public static List<string> AllImageFetcherNames(IApplicationHost host)
        {
            return ProviderNames<IImageProvider>(host);
        }

        private static List<string> ProviderNames<T>(IApplicationHost host) where T : class
        {
            var names = new List<string>();
            if (host == null)
            {
                return names;
            }

            try
            {
                foreach (var provider in host.GetExports<T>())
                {
                    var nameProp = provider == null ? null : provider.GetType().GetProperty("Name");
                    AddName(names, nameProp == null ? null : nameProp.GetValue(provider, null) as string);
                }
            }
            catch (Exception)
            {
                // 枚举失败就当没有；读已启用的那条路仍然可用
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static void AddName(List<string> names, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            names.Add(name.Trim());
        }

        /// <summary>
        /// 读某一类（Movie / Series）的元数据获取器顺序。取范围内第一个配了元数据获取器的库做样本——
        /// 元数据获取器顺序是「库级」设置，同一台机器的同类库通常一致。
        /// </summary>
        public static string[] ReadFetchers(ILibraryManager libraryManager, string embyType, out string sampleLibrary)
        {
            sampleLibrary = "";

            foreach (var folder in LibraryScope.SafeFolders(libraryManager))
            {
                if (!string.Equals(EmbyTypeOf(folder.CollectionType), embyType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var options = GetOptions(libraryManager, folder);
                var entry = FindTypeEntry(options, embyType);
                var fetchers = ReadStrings(entry, "MetadataFetchers");
                if (fetchers != null && fetchers.Length > 0)
                {
                    sampleLibrary = folder.Name ?? "";
                    return fetchers;
                }
            }

            return new string[0];
        }

        /// <summary>
        /// 把元数据获取器顺序写到范围内所有同类库。列在 order 里但该库没有的元数据获取器忽略；
        /// 该库有、order 里没列到的追加在末尾（不丢配置）。
        /// </summary>
        public static List<string> ApplyFetcherOrder(ILibraryManager libraryManager, IEnumerable<string> ids,
            string embyType, string[] order, List<string> known, List<string> errors, IList<string> imageNames = null)
        {
            var changes = new List<string>();
            if (libraryManager == null || order == null || order.Length == 0)
            {
                return changes;
            }

            var wanted = ids == null ? new List<string>() : ids.Where(i => !string.IsNullOrWhiteSpace(i)).ToList();

            foreach (var folder in LibraryScope.SafeFolders(libraryManager))
            {
                if (!string.Equals(EmbyTypeOf(folder.CollectionType), embyType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = LibraryScope.IdOf(folder);
                if (wanted.Count > 0 && !wanted.Contains(id ?? "", StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var label = folder.Name ?? id;
                var collection = FindFolder(libraryManager, id);
                var options = GetOptions(libraryManager, folder);

                if (collection == null || options == null)
                {
                    errors.Add(label + "：读不到库条目或 LibraryOptions，元数据获取器顺序未改");
                    continue;
                }

                var entry = FindTypeEntry(options, embyType);
                var synthesized = false;

                if (entry == null)
                {
                    // 0.1.31：4.9 上用 API 新建的库 LibraryOptions.TypeOptions 是空数组，
                    // 以前这里直接跳过，用户点完保存什么也没发生（日志只有「该库没有 TypeOptions」）。
                    // 现在按勾选顺序合成一条再挂回去，后面的统一写回逻辑照常走。
                    entry = EnsureTypeEntry(options, embyType, order, imageNames);
                    synthesized = entry != null;
                }

                if (entry == null)
                {
                    errors.Add(label + "：该库没有 " + embyType + " 的 TypeOptions，且当前 Emby 不允许新建这项配置；请先到 Emby 库设置里保存一次，再回来重试");
                    continue;
                }

                var touched = new List<string>();

                foreach (var pair in new[] { new[] { "MetadataFetchers", "MetadataFetcherOrder" },
                                             new[] { "ImageFetchers", "ImageFetcherOrder" } })
                {
                    var current = ReadStrings(entry, pair[0]);
                    if (current == null || current.Length == 0)
                    {
                        continue;
                    }

                    // 0.1.29：order 现在是「用户勾选的完整列表」，不再只认库里已有的名字，
                    // 否则新装的元数据获取器（比如豆瓣 Douban）永远进不来。
                    // 为了不误删枚举不到的元数据获取器：
                    //   known 里有、order 里没有 = 用户主动取消勾选 → 删掉；
                    //   known 里没有（枚举不到，可能是别的插件私有注册）= 保守保留，追加到末尾。
                    // 注意：只有 MetadataFetchers 走这套；ImageFetchers 仍然只重排已有项，
                    // 否则把「豆瓣 / OMDb」这类元数据 provider 名字塞进图片元数据获取器会写脏库配置。
                    var isMetadata = string.Equals(pair[0], "MetadataFetchers", StringComparison.OrdinalIgnoreCase);
                    var reordered = isMetadata
                        ? new List<string>(order)
                        : order.Where(o => current.Contains(o, StringComparer.OrdinalIgnoreCase)).ToList();

                    foreach (var name in current)
                    {
                        if (reordered.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (isMetadata && known != null && known.Count > 0 &&
                            known.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        reordered.Add(name);
                    }

                    if (SetStrings(entry, pair[0], reordered.ToArray()))
                    {
                        SetStrings(entry, pair[1], reordered.ToArray());
                        touched.Add(pair[0] == "MetadataFetchers" ? "元数据获取器" : "图片获取器");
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
                        errors.Add(label + "：当前 Emby 没有 UpdateLibraryOptions，无法写回");
                        continue;
                    }

                    method.Invoke(collection, new[] { options });
                    changes.Add(label + (synthesized
                        ? "：原来没有元数据获取器配置，已按勾选新建并写入 "
                        : "：已重排 ") + string.Join(" / ", touched));
                }
                catch (Exception ex)
                {
                    errors.Add(label + "：写回失败 " + Unwrap(ex).Message);
                }
            }

            return changes;
        }

        /// <summary>在 LibraryOptions.TypeOptions 数组里找指定 Type 的那一项。</summary>
        private static object FindTypeEntry(object options, string embyType)
        {
            var prop = options == null ? null : options.GetType().GetProperty("TypeOptions");
            var array = prop == null ? null : prop.GetValue(options, null) as IEnumerable;
            if (array == null)
            {
                return null;
            }

            foreach (var entry in array)
            {
                if (string.Equals(ReadString(entry, "Type"), embyType, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }

            return null;
        }

        /// <summary>
        /// 库没有该类型的 TypeOptions 时，按本次勾选顺序合成一条并挂回 LibraryOptions。
        /// 只补缺的类型：已有 Movie 条目、缺 Series 时只追加 Series，不动原有条目。
        /// 返回 null 表示这台 Emby 的 LibraryOptions 结构不允许新建（TypeOptions 只读或不是对象数组）。
        /// </summary>
        private static object EnsureTypeEntry(object options, string embyType, string[] metadataOrder, IList<string> imageNames)
        {
            var prop = options == null ? null : options.GetType().GetProperty("TypeOptions");
            if (prop == null || !prop.CanRead || !prop.CanWrite)
            {
                return null;
            }

            var elementType = prop.PropertyType.IsArray ? prop.PropertyType.GetElementType() : null;
            if (elementType == null || elementType == typeof(string))
            {
                return null;
            }

            object entry;
            try
            {
                entry = Activator.CreateInstance(elementType);
            }
            catch (Exception)
            {
                return null;
            }

            if (entry == null || !SetString(entry, "Type", embyType))
            {
                return null;
            }

            var usable = (metadataOrder ?? new string[0])
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .ToArray();

            if (usable.Length > 0)
            {
                SetStrings(entry, "MetadataFetchers", usable);
                SetStrings(entry, "MetadataFetcherOrder", usable);

                // 图片获取器只放「这台机器上确实实现 IImageProvider」的那几个：
                // 把豆瓣 / OMDb 这类纯元数据 provider 写进 ImageFetchers，Emby 拉图时会找不到实现。
                if (imageNames != null && imageNames.Count > 0)
                {
                    var images = usable.Where(n => imageNames.Contains(n, StringComparer.OrdinalIgnoreCase)).ToArray();
                    if (images.Length > 0)
                    {
                        SetStrings(entry, "ImageFetchers", images);
                        SetStrings(entry, "ImageFetcherOrder", images);
                    }
                }
            }

            var list = new List<object>();
            var current = prop.GetValue(options, null) as IEnumerable;
            if (current != null)
            {
                foreach (var item in current)
                {
                    if (item != null)
                    {
                        list.Add(item);
                    }
                }
            }

            list.Add(entry);

            var result = Array.CreateInstance(elementType, list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                result.SetValue(list[i], i);
            }

            try
            {
                prop.SetValue(options, result, null);
                return entry;
            }
            catch (Exception)
            {
                return null;
            }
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

        /// <summary>把某个元数据获取器放到 TypeOptions[].MetadataFetchers / ImageFetchers 的首位或移除。</summary>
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
