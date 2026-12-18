using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using MediaBrowser.Model.Logging;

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

        /// <summary>写盘互斥：两个 Save 并发时会抢同一个 .tmp，先挪走的那个让后一个 Replace 找不到源文件。</summary>
        private readonly object _saveSync = new object();

        private readonly ILogger _logger;
        private readonly Dictionary<string, StrmRecord> _map =
            new Dictionary<string, StrmRecord>(StringComparer.OrdinalIgnoreCase);

        private readonly string _filePath;

        /// <summary>有未落盘的改动。</summary>
        private bool _dirty;

        /// <summary>上次成功写盘的时间（UTC ticks），用于节流。</summary>
        private long _lastSaveTicks;

        public StrmStateStore(string filePath, ILogger logger = null)
        {
            _filePath = filePath;
            _logger = logger;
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
            catch (Exception ex)
            {
                // 状态文件坏了不影响主流程，下一次保存会重建；但必须留痕，
                // 否则「重启后记录全丢」在日志里查不到任何线索。
                if (_logger != null)
                {
                    _logger.Warn("STRM Guard: 状态库读取失败，从空库重建：{0}", ex.Message);
                }
            }
        }

        /// <summary>只标脏，不落盘。0.1.28：刮削循环里不再逐条全量写盘。</summary>
        public void MarkDirty()
        {
            lock (_sync)
            {
                _dirty = true;
            }
        }

        /// <summary>
        /// 按最小间隔落盘：有脏标记且距上次写盘超过 minIntervalMs 才真正写。
        /// 循环里每处理一条调一次，把「N 次全量序列化」压成「每 N 秒一次」。
        /// </summary>
        public void SaveIfDue(int minIntervalMs)
        {
            var now = DateTime.UtcNow.Ticks;
            lock (_sync)
            {
                if (!_dirty || string.IsNullOrEmpty(_filePath))
                {
                    return;
                }

                if (_lastSaveTicks > 0 &&
                    (now - _lastSaveTicks) / TimeSpan.TicksPerMillisecond < Math.Max(1000, minIntervalMs))
                {
                    return;
                }
            }

            Save();
        }

        /// <summary>
        /// 落盘。0.1.28 改了两件事：
        ///   1) 先在锁内拍快照，序列化和写文件都在锁外做 —— 以前持锁做磁盘 IO，
        ///      状态库上万条时 /StrmGuard/Status 会被卡住；
        ///   2) 写临时文件后走 File.Replace 原子替换，不再「先删后改名」（那两个动作之间掉电就丢库）。
        /// </summary>
        public void Save()
        {
            if (string.IsNullOrEmpty(_filePath))
            {
                return;
            }

            // 0.1.31：写盘整段串行化。以前两个线程同时进来会抢同一个 .tmp，
            // 一个挪走临时文件后另一个的 File.Replace 就抛「找不到源文件」，
            // 而且这个异常只会把 _dirty 置回 true，表面看不出问题、实际一直写不进去。
            lock (_saveSync)
            {
                List<StrmRecord> snapshot;
                lock (_sync)
                {
                    snapshot = _map.Values.ToList();
                }

                string temp = null;
                try
                {
                    var dir = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var file = new StrmStateFile { Items = snapshot };
                    var serializer = new XmlSerializer(typeof(StrmStateFile));
                    // 唯一临时名：即使真有漏网的并发写，也不会互相覆盖
                    temp = _filePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";

                    using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        serializer.Serialize(stream, file);
                        stream.Flush(true);
                    }

                    if (File.Exists(_filePath))
                    {
                        try
                        {
                            File.Replace(temp, _filePath, null, true);
                            temp = null;
                        }
                        catch (Exception)
                        {
                            // 某些网络文件系统不支持 Replace，退回删+改名
                            File.Delete(_filePath);
                            File.Move(temp, _filePath);
                            temp = null;
                        }
                    }
                    else
                    {
                        File.Move(temp, _filePath);
                        temp = null;
                    }

                    lock (_sync)
                    {
                        _dirty = false;
                        _lastSaveTicks = DateTime.UtcNow.Ticks;
                    }
                }
                catch (Exception ex)
                {
                    // 保存失败保持脏标记，下一轮再试（SaveIfDue 会重试）
                    lock (_sync)
                    {
                        _dirty = true;
                    }

                    if (_logger != null)
                    {
                        _logger.Warn("STRM Guard: 状态库写盘失败（{0} 条），下一轮重试：{1}",
                            snapshot.Count, ex.Message);
                    }
                }
                finally
                {
                    if (temp != null)
                    {
                        try
                        {
                            if (File.Exists(temp))
                            {
                                File.Delete(temp);
                            }
                        }
                        catch (Exception)
                        {
                            // 临时文件清不掉不影响正确性
                        }
                    }
                }
            }
        }
    }
}
