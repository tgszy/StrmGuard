using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using MediaBrowser.Model.Entities;

namespace StrmGuard.Core
{
    /// <summary>
    /// 自己动手用 ffprobe 解析网盘直链的媒体信息。
    ///
    /// 为什么不用 Emby 的 RefreshMetadata(EnableRemoteContentProbe)：
    /// 4.10 实测对 .strm 条目调用后日志显示"探测完成"，但 MediaStreams 依然全空、
    /// RunTimeTicks 依然 null —— Emby 的远端探测走它自己的元数据刷新管线，
    /// 对这个组合不出码流。直接 fork ffprobe 拿 JSON 再写回
    /// IItemRepository.SaveMediaStreams，链路可控、可限速、可超时。
    /// </summary>
    public class ProbeResult
    {
        public List<MediaStream> Streams = new List<MediaStream>();
        public long RunTimeTicks;
        public long Size;
        public string Container;
        public string Summary;
        public bool Ok { get { return Streams.Count > 0; } }
    }

    public static class MediaProbe
    {
        private static string _cachedTool;

        /// <summary>找 ffprobe：先看配置，再找 PATH 和 Emby 常见位置。</summary>
        public static string FindTool(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (File.Exists(configured))
                {
                    return configured;
                }

                try
                {
                    var inDir = Path.Combine(configured, "ffprobe");
                    if (File.Exists(inDir))
                    {
                        return inDir;
                    }
                }
                catch (Exception)
                {
                }
            }

            if (!string.IsNullOrEmpty(_cachedTool) && File.Exists(_cachedTool))
            {
                return _cachedTool;
            }

            var candidates = new List<string>
            {
                "/bin/ffprobe",
                "/usr/bin/ffprobe",
                "/usr/local/bin/ffprobe",
                "/config/ffmpeg/ffprobe",
                "/config/bin/ffprobe"
            };

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(new[] { ':', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim();
                candidates.Add(Path.Combine(trimmed, "ffprobe"));
                candidates.Add(Path.Combine(trimmed, "ffprobe.exe"));
            }

            foreach (var candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate))
                    {
                        _cachedTool = candidate;
                        return candidate;
                    }
                }
                catch (Exception)
                {
                }
            }

            return null;
        }

        /// <summary>对直链跑一次 ffprobe；解析失败返回空 Streams，不抛异常（找不到工具/超时才抛）。</summary>
        public static ProbeResult Probe(string url, string toolPath, int timeoutMs)
        {
            var result = new ProbeResult();
            if (string.IsNullOrWhiteSpace(url))
            {
                return result;
            }

            var tool = FindTool(toolPath);
            if (tool == null)
            {
                throw new InvalidOperationException("找不到 ffprobe，可在「风控探测」页手工填写 ffprobe 路径（如 /bin/ffprobe）");
            }

            // -analyzeduration / -probesize 收小：只要头信息，别为了探测把整个网盘文件读下来（风控关键）
            var args = string.Format(
                CultureInfo.InvariantCulture,
                "-v quiet -print_format json -show_format -show_streams -analyzeduration 6000000 -probesize 6000000 -rw_timeout 15000000 -protocol_whitelist file,http,https,tcp,tls,crypto,hls,httpproxy,pipe,data \"{0}\"",
                url.Replace("\"", "\\\""));

            var output = RunProcess(tool, args, timeoutMs);
            if (string.IsNullOrWhiteSpace(output))
            {
                return result;
            }

            var root = JsonLite.Parse(output);

            var format = JsonLite.GetObject(root, "format");
            if (format != null)
            {
                result.Container = JsonLite.GetString(format, "format_name");
                result.Size = JsonLite.GetLong(format, "size") ?? 0;

                var duration = JsonLite.GetDouble(format, "duration");
                if (duration.HasValue && duration.Value > 0)
                {
                    result.RunTimeTicks = (long)(duration.Value * 10000000.0);
                }
            }

            var streams = JsonLite.GetArray(root, "streams");
            if (streams == null)
            {
                return result;
            }

            foreach (var token in streams)
            {
                var kind = JsonLite.GetString(token, "codec_type");
                MediaStreamType type;
                if (!TryMapType(kind, out type))
                {
                    continue;
                }

                var disposition = JsonLite.GetObject(token, "disposition");

                // 内嵌封面图不算视频轨道，否则条目会被当成"多版本"
                if (type == MediaStreamType.Video && (JsonLite.GetInt(disposition, "attached_pic") ?? 0) == 1)
                {
                    continue;
                }

                var ms = new MediaStream
                {
                    Type = type,
                    Index = JsonLite.GetInt(token, "index") ?? 0,
                    Codec = JsonLite.GetString(token, "codec_name"),
                    CodecTag = JsonLite.GetString(token, "codec_tag_string"),
                    Profile = JsonLite.GetString(token, "profile"),
                    Width = JsonLite.GetInt(token, "width"),
                    Height = JsonLite.GetInt(token, "height"),
                    Channels = JsonLite.GetInt(token, "channels"),
                    ChannelLayout = JsonLite.GetString(token, "channel_layout"),
                    SampleRate = JsonLite.GetInt(token, "sample_rate"),
                    BitDepth = JsonLite.GetInt(token, "bits_per_raw_sample") ?? JsonLite.GetInt(token, "bits_per_sample"),
                    AspectRatio = JsonLite.GetString(token, "display_aspect_ratio"),
                    AverageFrameRate = ParseRate(JsonLite.GetString(token, "avg_frame_rate")),
                    RealFrameRate = ParseRate(JsonLite.GetString(token, "r_frame_rate")),
                    ColorSpace = JsonLite.GetString(token, "color_space"),
                    ColorTransfer = JsonLite.GetString(token, "color_transfer"),
                    ColorPrimaries = JsonLite.GetString(token, "color_primaries"),
                    TimeBase = JsonLite.GetString(token, "time_base"),
                    NalLengthSize = JsonLite.GetString(token, "nal_length_size"),
                    IsDefault = (JsonLite.GetInt(disposition, "default") ?? 0) == 1,
                    IsForced = (JsonLite.GetInt(disposition, "forced") ?? 0) == 1,
                    IsHearingImpaired = (JsonLite.GetInt(disposition, "hearing_impaired") ?? 0) == 1,
                    IsExternal = false
                };

                var bitRate = JsonLite.GetLong(token, "bit_rate");
                if (bitRate.HasValue && bitRate.Value > 0)
                {
                    ms.BitRate = (int)Math.Min(bitRate.Value, int.MaxValue);
                }

                var tags = JsonLite.GetObject(token, "tags");
                if (tags != null)
                {
                    ms.Language = JsonLite.GetString(tags, "language");
                    ms.Title = JsonLite.GetString(tags, "title");
                    ms.Comment = JsonLite.GetString(tags, "comment");
                }

                if (type == MediaStreamType.Subtitle)
                {
                    // 文本字幕必须置 true，客户端才能让服务端抽流做外挂
                    var codec = (ms.Codec ?? string.Empty).ToLowerInvariant();
                    ms.SupportsExternalStream = codec == "subrip" || codec == "ass" || codec == "ssa"
                        || codec == "mov_text" || codec == "webvtt" || codec == "text";
                }

                ms.DisplayTitle = BuildDisplayTitle(ms, type);
                result.Streams.Add(ms);
            }

            result.Summary = MediaInfoCache.BuildSummary(MediaInfoCache.FromStreams(result.Streams, result.RunTimeTicks, null).Streams);
            return result;
        }

        private static bool TryMapType(string kind, out MediaStreamType type)
        {
            switch ((kind ?? string.Empty).ToLowerInvariant())
            {
                case "video":
                    type = MediaStreamType.Video;
                    return true;
                case "audio":
                    type = MediaStreamType.Audio;
                    return true;
                case "subtitle":
                    type = MediaStreamType.Subtitle;
                    return true;
                default:
                    type = MediaStreamType.Unknown;
                    return false;
            }
        }

        private static string BuildDisplayTitle(MediaStream ms, MediaStreamType type)
        {
            var parts = new List<string>();

            if (type == MediaStreamType.Video && ms.Height.HasValue && ms.Height.Value > 0)
            {
                parts.Add(ms.Height.Value >= 2000 ? "4K" : ms.Height.Value + "p");
            }

            if (!string.IsNullOrWhiteSpace(ms.Codec))
            {
                parts.Add(ms.Codec.ToUpperInvariant());
            }

            if (ms.Channels.HasValue && ms.Channels.Value > 0)
            {
                parts.Add(ms.Channels.Value + "ch");
            }

            if (!string.IsNullOrWhiteSpace(ms.Language))
            {
                parts.Add(ms.Language);
            }

            return string.Join(" ", parts);
        }

        private static float? ParseRate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                var slash = raw.IndexOf('/');
                if (slash > 0)
                {
                    var num = double.Parse(raw.Substring(0, slash), CultureInfo.InvariantCulture);
                    var den = double.Parse(raw.Substring(slash + 1), CultureInfo.InvariantCulture);
                    if (den <= 0 || num <= 0)
                    {
                        return null;
                    }

                    var fps = num / den;
                    return fps > 0 && fps < 1000 ? (float)fps : null;
                }

                double value;
                if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out value) && value > 0 && value < 1000)
                {
                    return (float)value;
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static string RunProcess(string exe, string args, int timeoutMs)
        {
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using (var process = new Process())
            {
                process.StartInfo = info;

                var buffer = new StringBuilder();
                process.OutputDataReceived += (sender, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        buffer.Append(e.Data);
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var limit = timeoutMs < 1000 ? 1000 : timeoutMs;
                if (!process.WaitForExit(limit))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }

                    throw new TimeoutException("ffprobe 超时（" + limit + "ms）");
                }

                // 等异步输出收尾
                process.WaitForExit(2000);
                return buffer.ToString();
            }
        }
    }
}
