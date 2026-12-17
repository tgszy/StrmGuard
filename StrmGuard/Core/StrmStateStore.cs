using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;

namespace StrmGuard.Core
{
    /// <summary>单个 strm 文件的处置状态，落盘成 XML，重启不丢。</summary>
    public class StrmRecord
    {
        [XmlAttribute("path")]
        public string Path { get; set; }

        public long Length { get; set; }

        public long LastWriteUtcTicks { get; set; }

        /// <summary>strm 里写的目标地址（快照，便于离线排查）。</summary>
        public string Target { get; set; }

        /// <summary>ok / dead / unknown</summary>
        public string Status { get; set; }

        public long LastScanUtcTicks { get; set; }

        public long LastValidateUtcTicks { get; set; }

        public long LastProbeUtcTicks { get; set; }

        public long LastScrapeUtcTicks { get; set; }

        public long LastSubtitleUtcTicks { get; set; }

        /// <summary>最近一次通过局域网代理播放的时间（用来判断哪些条目真的在被看）。</summary>
        public long LastProxyUtcTicks { get; set; }

        public string TmdbId { get; set; }

        /// <summary>IMDb id（tt 开头），来自 TMDB 或 OMDb。</summary>
        public string ImdbId { get; set; }

        /// <summary>豆瓣条目 id，多源刮削时记下来，方便人工核对。</summary>
        public string DoubanId { get; set; }

        public string LastError { get; set; }

        /// <summary>这条记录最终用了哪种语言（ScrapeLanguages 顺序里第一个有简介的那个）。</summary>
        public string Language { get; set; }

        public static long Now
        {
            get { return DateTime.UtcNow.Ticks; }
        }
    }

    [XmlRoot("strmguard-state")]
    public class StrmStateFile
    {
        [XmlAttribute("version")]
        public int Version { get; set; }

        [XmlElement("item")]
        public List<StrmRecord> Items { get; set; }

        public StrmStateFile()
        {
            Version = 1;
            Items = new List<StrmRecord>();
        }
    }

    /// <summary>
    /// strm 状态库。用 XML 而不是 JSON，是为了不额外引入序列化依赖。
    /// 所有字典访问都加锁，写入用临时文件 + 覆盖，避免半截文件。
    /// </summary>
    public sealed class StrmStateStore
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, StrmRecord> _map =
            new Dictionary<string, StrmRecord>(StringComparer.OrdinalIgnoreCase);

        private readonly string _filePath;

        public StrmStateStore(string filePath)
        {
            _filePath = filePath;
            Load();
        }

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _map.Count;
                }
            }
        }

        public StrmRecord Get(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            lock (_sync)
            {
                StrmRecord record;
                return _map.TryGetValue(path, out record) ? record : null;
            }
        }

        public StrmRecord GetOrAdd(string path)
        {
            lock (_sync)
            {
                StrmRecord record;
                if (_map.TryGetValue(path, out record))
                {
                    return record;
                }

                record = new StrmRecord { Path = path, Status = "unknown" };
                _map[path] = record;
                return record;
            }
        }

        public List<StrmRecord> GetAll()
        {
            lock (_sync)
            {
                return _map.Values.ToList();
            }
        }

        public void Remove(string path)
        {
            lock (_sync)
            {
                if (_map.Remove(path))
                {
                }
            }
        }

        /// <summary>删除记录里已经不存在的文件条目，返回清理数量。</summary>
        public int Prune(Func<string, bool> stillExists)
        {
            var removed = 0;
            lock (_sync)
            {
                var dead = _map.Values.Where(r => !stillExists(r.Path)).Select(r => r.Path).ToList();
                foreach (var path in dead)
                {
                    _map.Remove(path);
                    removed++;
                }
            }

            return removed;
        }

        public void Load()
        {
            try
            {
                if (_filePath == null || !File.Exists(_filePath))
                {
                    return;
                }

                var serializer = new XmlSerializer(typeof(StrmStateFile));
                using (var stream = File.OpenRead(_filePath))
                {
                    var file = serializer.Deserialize(stream) as StrmStateFile;
                    if (file == null || file.Items == null)
                    {
                        return;
                    }

                    lock (_sync)
                    {
                        _map.Clear();
                        foreach (var item in file.Items)
                        {
                            if (!string.IsNullOrEmpty(item.Path))
                            {
                                _map[item.Path] = item;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 状态文件坏了不影响主流程，下一次保存会重建
            }
        }

        public void Save()
        {
            lock (_sync)
            {
                // 0.1.19 修正：过去只有「新增/删除记录」才会把内核标脏，
                // 于是命中已存在记录再改字段（LastScrapeUtcTicks / LastError）后调 Save() 会静默不落盘，
                // 表现为刮削完的条目下轮还在待刮削列表里、一直重复消耗 TMDB 配额。
                // 这里改成调用即落盘：Save() 只在真正要持久化时被调用，多写一次远好过丢状态。
                if (string.IsNullOrEmpty(_filePath))
                {
                    return;
                }

                try
                {
                    var dir = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var file = new StrmStateFile { Items = _map.Values.ToList() };
                    var serializer = new XmlSerializer(typeof(StrmStateFile));
                    var temp = _filePath + ".tmp";

                    using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        serializer.Serialize(stream, file);
                    }

                    if (File.Exists(_filePath))
                    {
                        File.Delete(_filePath);
                    }

                    File.Move(temp, _filePath);
                }
                catch (Exception)
                {
                    // 保存失败下一轮再试
                }
            }
        }
    }
}
