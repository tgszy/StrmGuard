using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace StrmGuard.Core
{
    /// <summary>Emby 库层面的公共操作。</summary>
    public static class StrmLibraryHelper
    {
        private static readonly string[] ExcludedTypes =
        {
            "Folder", "CollectionFolder", "UserView", "Series", "Season",
            "Trailer", "Playlist", "BoxSet", "Person"
        };

        public static bool IsStrmItem(BaseItem item)
        {
            return item != null && StrmFile.IsStrmPath(item.Path);
        }

        /// <summary>拿到库里所有 strm 条目（按「媒体库范围」过滤）。</summary>
        public static List<BaseItem> GetStrmItems(ILibraryManager libraryManager)
        {
            var query = new InternalItemsQuery
            {
                HasPath = true,
                Recursive = true,
                ExcludeItemTypes = ExcludedTypes
            };

            var items = libraryManager.GetItemList(query);
            var scope = LibraryScope.ResolveScopePaths(Plugin.Settings, libraryManager);
            return items.Where(i => IsStrmItem(i) && LibraryScope.InScope(i.Path, scope)).ToList();
        }

        /// <summary>
        /// 扫描根目录：优先用配置，配置为空时退回媒体库路径；最后与「媒体库范围」求交集。
        /// </summary>
        public static List<string> ResolveRoots(PluginConfiguration cfg, ILibraryManager libraryManager)
        {
            var roots = StrmFile.SplitRoots(cfg == null ? null : cfg.StrmRoots).ToList();
            if (roots.Count == 0)
            {
                try
                {
                    var folders = libraryManager.GetVirtualFolders();
                    if (folders != null)
                    {
                        foreach (var folder in folders)
                        {
                            if (folder.Locations == null)
                            {
                                continue;
                            }

                            foreach (var location in folder.Locations)
                            {
                                if (!string.IsNullOrWhiteSpace(location) && !roots.Contains(location, StringComparer.OrdinalIgnoreCase))
                                {
                                    roots.Add(location);
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // 读不到媒体库路径就当作没有根目录
                }
            }

            // 勾了「媒体库范围」就只扫范围内的路径；范围为空 = 不限制
            var scope = LibraryScope.ResolveScopePaths(cfg, libraryManager);
            if (scope.Length == 0)
            {
                return roots;
            }

            return roots.Where(r => scope.Any(s => LibraryScope.Overlaps(r, s))).ToList();
        }

        public static bool HasMediaStreams(BaseItem item, bool onlyMissing)
        {
            if (!onlyMissing)
            {
                return true;
            }

            try
            {
                return item.GetMediaStreams().Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string DescribeMediaStreams(BaseItem item)
        {
            try
            {
                var streams = item.GetMediaStreams();
                if (streams == null || streams.Count == 0)
                {
                    return "无码流信息";
                }

                var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                if (video == null)
                {
                    return streams.Count + " 条码流";
                }

                return string.Format("{0}x{1} {2}", video.Width, video.Height, video.Codec);
            }
            catch (Exception)
            {
                return "读取码流失败";
            }
        }
    }
}
