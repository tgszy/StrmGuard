using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using MediaBrowser.Model.Entities;

namespace StrmGuard.Core
{
    /// <summary>
    /// strm 媒体信息旁车文件（对标 MediaInfoKeeper 的 -mediainfo.json 思路）。
    /// 用 XML 而不是 JSON，是为了不引入额外序列化依赖；文件格式与 Emby 内部结构一一对应，
    /// 恢复时可以直接喂给 IItemRepository.SaveMediaStreams，**零网络请求**。
    /// </summary>
    [XmlRoot("mediainfo")]
    public class MediaInfoFile
    {
        [XmlAttribute("version")]
        public int Version = 1;

        /// <summary>旁车文件对应的 strm 里写的目标地址（换库时用来判断是否同一部片）。</summary>
        public string Target { get; set; }

        public string Container { get; set; }

        public long Size { get; set; }

        public long RunTimeTicks { get; set; }

        /// <summary>可读摘要，方便人肉看：1080p / H264 / AAC / 5.1</summary>
        public string Summary { get; set; }

        public long CapturedUtcTicks { get; set; }

        [XmlArray("streams")]
        [XmlArrayItem("stream")]
        public List<MediaStreamDto> Streams { get; set; }

        public MediaInfoFile()
        {
            Streams = new List<MediaStreamDto>();
        }
    }

    public class MediaStreamDto
    {
        [XmlAttribute("type")]
        public string Type { get; set; }

        public int Index { get; set; }
        public string Codec { get; set; }
        public string CodecTag { get; set; }
        public string Language { get; set; }
        public string Title { get; set; }
        public string DisplayTitle { get; set; }
        public string DisplayLanguage { get; set; }

        public bool IsDefault { get; set; }
        public bool IsForced { get; set; }
        public bool IsExternal { get; set; }
        public bool IsHearingImpaired { get; set; }
        public bool IsInterlaced { get; set; }
        public bool SupportsExternalStream { get; set; }

        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? BitRate { get; set; }
        public int? BitDepth { get; set; }
        public int? Channels { get; set; }
        public int? SampleRate { get; set; }
        public string ChannelLayout { get; set; }
        public string Profile { get; set; }
        public string AspectRatio { get; set; }
        public float? AverageFrameRate { get; set; }
        public float? RealFrameRate { get; set; }

        public string ColorTransfer { get; set; }
        public string ColorPrimaries { get; set; }
        public string ColorSpace { get; set; }
        public string TimeBase { get; set; }
        public string NalLengthSize { get; set; }
        public string Path { get; set; }
        public string Comment { get; set; }
    }

    public static class MediaInfoCache
    {
        /// <summary>旁车文件名：Movie.strm -> Movie-mediainfo.xml（与 MediaInfoKeeper 的命名同位）。</summary>
        public static string SidecarPath(string strmPath)
        {
            if (string.IsNullOrEmpty(strmPath))
            {
                return null;
            }

            var dir = Path.GetDirectoryName(strmPath);
            var name = Path.GetFileNameWithoutExtension(strmPath);
            return string.IsNullOrEmpty(dir)
                ? name + "-mediainfo.xml"
                : Path.Combine(dir, name + "-mediainfo.xml");
        }

        public static MediaInfoFile FromStreams(IEnumerable<MediaStream> streams, long runTimeTicks, string target)
        {
            var file = new MediaInfoFile
            {
                Target = target,
                RunTimeTicks = runTimeTicks,
                CapturedUtcTicks = DateTime.UtcNow.Ticks
            };

            if (streams == null)
            {
                return file;
            }

            foreach (var stream in streams)
            {
                if (stream == null)
                {
                    continue;
                }

                file.Streams.Add(new MediaStreamDto
                {
                    Type = stream.Type.ToString(),
                    Index = stream.Index,
                    Codec = stream.Codec,
                    CodecTag = stream.CodecTag,
                    Language = stream.Language,
                    Title = stream.Title,
                    DisplayTitle = stream.DisplayTitle,
                    DisplayLanguage = stream.DisplayLanguage,
                    IsDefault = stream.IsDefault,
                    IsForced = stream.IsForced,
                    IsExternal = stream.IsExternal,
                    IsHearingImpaired = stream.IsHearingImpaired,
                    IsInterlaced = stream.IsInterlaced,
                    SupportsExternalStream = stream.SupportsExternalStream,
                    Width = stream.Width,
                    Height = stream.Height,
                    BitRate = stream.BitRate,
                    BitDepth = stream.BitDepth,
                    Channels = stream.Channels,
                    SampleRate = stream.SampleRate,
                    ChannelLayout = stream.ChannelLayout,
                    Profile = stream.Profile,
                    AspectRatio = stream.AspectRatio,
                    AverageFrameRate = stream.AverageFrameRate,
                    RealFrameRate = stream.RealFrameRate,
                    ColorTransfer = stream.ColorTransfer,
                    ColorPrimaries = stream.ColorPrimaries,
                    ColorSpace = stream.ColorSpace,
                    TimeBase = stream.TimeBase,
                    NalLengthSize = stream.NalLengthSize,
                    Path = stream.Path,
                    Comment = stream.Comment
                });
            }

            file.Summary = BuildSummary(file.Streams);
            return file;
        }

        public static List<MediaStream> ToStreams(MediaInfoFile file)
        {
            var list = new List<MediaStream>();
            if (file == null || file.Streams == null)
            {
                return list;
            }

            foreach (var dto in file.Streams)
            {
                MediaStreamType type;
                if (!Enum.TryParse(dto.Type, true, out type))
                {
                    continue;
                }

                list.Add(new MediaStream
                {
                    Type = type,
                    Index = dto.Index,
                    Codec = dto.Codec,
                    CodecTag = dto.CodecTag,
                    Language = dto.Language,
                    Title = dto.Title,
                    DisplayTitle = dto.DisplayTitle,
                    DisplayLanguage = dto.DisplayLanguage,
                    IsDefault = dto.IsDefault,
                    IsForced = dto.IsForced,
                    IsExternal = dto.IsExternal,
                    IsHearingImpaired = dto.IsHearingImpaired,
                    IsInterlaced = dto.IsInterlaced,
                    SupportsExternalStream = dto.SupportsExternalStream,
                    Width = dto.Width,
                    Height = dto.Height,
                    BitRate = dto.BitRate,
                    BitDepth = dto.BitDepth,
                    Channels = dto.Channels,
                    SampleRate = dto.SampleRate,
                    ChannelLayout = dto.ChannelLayout,
                    Profile = dto.Profile,
                    AspectRatio = dto.AspectRatio,
                    AverageFrameRate = dto.AverageFrameRate,
                    RealFrameRate = dto.RealFrameRate,
                    ColorTransfer = dto.ColorTransfer,
                    ColorPrimaries = dto.ColorPrimaries,
                    ColorSpace = dto.ColorSpace,
                    TimeBase = dto.TimeBase,
                    NalLengthSize = dto.NalLengthSize,
                    Path = dto.Path,
                    Comment = dto.Comment
                });
            }

            return list;
        }

        public static bool TryRead(string sidecarPath, out MediaInfoFile file)
        {
            file = null;
            try
            {
                if (string.IsNullOrEmpty(sidecarPath) || !File.Exists(sidecarPath))
                {
                    return false;
                }

                var serializer = new XmlSerializer(typeof(MediaInfoFile));
                using (var stream = File.OpenRead(sidecarPath))
                {
                    file = serializer.Deserialize(stream) as MediaInfoFile;
                }

                return file != null && file.Streams != null && file.Streams.Count > 0;
            }
            catch (Exception)
            {
                file = null;
                return false;
            }
        }

        public static bool Write(string sidecarPath, MediaInfoFile file, bool overwrite)
        {
            try
            {
                if (string.IsNullOrEmpty(sidecarPath) || file == null)
                {
                    return false;
                }

                if (!overwrite && File.Exists(sidecarPath))
                {
                    return false;
                }

                var dir = Path.GetDirectoryName(sidecarPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var serializer = new XmlSerializer(typeof(MediaInfoFile));
                var temp = sidecarPath + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    serializer.Serialize(stream, file);
                }

                if (File.Exists(sidecarPath))
                {
                    File.Delete(sidecarPath);
                }

                File.Move(temp, sidecarPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>一行摘要，写日志和报告用。</summary>
        public static string BuildSummary(List<MediaStreamDto> streams)
        {
            if (streams == null || streams.Count == 0)
            {
                return "";
            }

            var video = streams.FirstOrDefault(s => string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase));
            var audio = streams.FirstOrDefault(s => string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase));

            var parts = new List<string>();
            if (video != null)
            {
                if (video.Height.HasValue && video.Height.Value > 0)
                {
                    parts.Add(video.Height.Value >= 2000 ? "2160p" : video.Height.Value >= 1000 ? "1080p" : video.Height.Value >= 700 ? "720p" : video.Height + "p");
                }

                if (!string.IsNullOrWhiteSpace(video.Codec))
                {
                    parts.Add(video.Codec.ToUpperInvariant());
                }
            }

            if (audio != null)
            {
                if (!string.IsNullOrWhiteSpace(audio.Codec))
                {
                    parts.Add(audio.Codec.ToUpperInvariant());
                }

                if (audio.Channels.HasValue && audio.Channels.Value > 2)
                {
                    parts.Add((audio.Channels.Value - 1) + ".1");
                }
            }

            var subtitles = streams.Count(s => string.Equals(s.Type, "Subtitle", StringComparison.OrdinalIgnoreCase));
            if (subtitles > 0)
            {
                parts.Add(subtitles + "字幕");
            }

            return string.Join(" / ", parts);
        }
    }
}
