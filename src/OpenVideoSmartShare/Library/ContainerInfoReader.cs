using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using OpenVideoSmartShare.Infrastructure;

namespace OpenVideoSmartShare.Library;

/// <summary>What the container headers say about a video.</summary>
/// <param name="SubtitleTracks">Subtitle tracks in file order.</param>
/// <param name="Width">Pixel width of the first video track, 0 when unknown.</param>
/// <param name="Height">Pixel height of the first video track, 0 when unknown.</param>
internal sealed record ContainerInfo(IReadOnlyList<SubtitleTrack> SubtitleTracks, int Width, int Height)
{
    public static readonly ContainerInfo Empty = new([], 0, 0);

    /// <summary>One format name (SRT, PGS...) per subtitle track.</summary>
    public IReadOnlyList<string> Subtitles => SubtitleTracks.Select(t => t.Format).ToList();

    /// <summary>Audio tracks in file order.</summary>
    public IReadOnlyList<AudioTrack> Audio { get; init; } = [];

    /// <summary>Codec of the first video track (HEVC, H.264, AV1...), null when unknown.</summary>
    public string? VideoCodec { get; init; }

    /// <summary>High dynamic range format of the first video track (DV, HDR10, HLG), null for SDR or unknown.</summary>
    public string? Hdr { get; init; }

    /// <summary>Frames per second of the first video track, 0 when unknown.</summary>
    public double FrameRate { get; init; }
}

/// <summary>An audio track.</summary>
/// <param name="Codec">Format name: AAC, AC3, E-AC3, DTS, TRUEHD...</param>
/// <param name="Language">ISO 639-2 code in lower case ("ita"), null when untagged or undetermined.</param>
/// <param name="Channels">Channel count, 0 when unknown.</param>
internal sealed record AudioTrack(string Codec, string? Language, int Channels);

/// <summary>A subtitle track inside the video or a subtitle file next to it.</summary>
/// <param name="Format">Format name: SRT, ASS, PGS...</param>
/// <param name="Language">ISO 639-2 code in lower case ("ita"), null when untagged or undetermined.</param>
/// <param name="Forced">Only for foreign dialogue (forced flag, or "forced" in the file name).</param>
/// <param name="Name">Track name given by the author ("SDH", "Commento"...), null when absent.</param>
internal sealed record SubtitleTrack(string Format, string? Language, bool Forced = false, string? Name = null)
{
    /// <summary>True for a subtitle file next to the video.</summary>
    public bool External { get; init; }

    /// <summary>
    /// The track as an SRT document, for forced text tracks inside the file (which can be sent to
    /// TVs as an external subtitle); null for other tracks or when it could not be extracted.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>Forced by its flag or by its name ("Sub Italian Forced", "Forzati"), as many files only say it there.</summary>
    public bool IsForced => Forced || (Name != null && ContainerInfoReader.ForcedName.IsMatch(Name));
}

/// <summary>
/// Reads subtitle and audio tracks and the video frame size from container headers only (about
/// 1 MB, plus the index when it sits elsewhere). Supports Matroska/WebM, ISO BMFF (MP4/MOV/M4V)
/// and MPEG transport streams (TS/M2TS, no frame size). Fills the gaps of the Windows property
/// system, which reports no frame size for many MKV files and no tracks at all.
/// </summary>
internal static class ContainerInfoReader
{
    private const int HeadBytes = 1024 * 1024;
    private const int MaxIndexBytes = 64 * 1024 * 1024;

    /// <summary>Container facts; <see cref="ContainerInfo.Empty"/> when the container is unknown or unreadable.</summary>
    public static ContainerInfo Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024, FileOptions.RandomAccess);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidDataException or IndexOutOfRangeException or OverflowException)
        {
            Log.Warn($"Cannot read the container headers of {path}", ex);
            return ContainerInfo.Empty;
        }
    }

    internal static ContainerInfo Read(Stream stream)
    {
        var head = ReadAt(stream, 0, HeadBytes);
        if (head.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(head) == Matroska.EbmlId)
        {
            return Matroska.Read(stream, head);
        }

        if (head.Length >= 8 && Encoding.ASCII.GetString(head, 4, 4) is "ftyp" or "moov" or "mdat" or "free" or "wide" or "skip")
        {
            return IsoBmff.Read(stream);
        }

        if (TransportStream.DetectPacketLayout(head) is { } layout)
        {
            return TransportStream.Read(head, layout.Size, layout.Offset);
        }

        return ContainerInfo.Empty;
    }

    /// <summary>
    /// A text subtitle track inside a Matroska file (index in <see cref="ContainerInfo.SubtitleTracks"/>)
    /// as an SRT document; null when the file is not Matroska or the track cannot be read.
    /// </summary>
    public static string? ReadSubtitleText(string path, int index)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024, FileOptions.RandomAccess);
            return ReadSubtitleText(stream, index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidDataException or IndexOutOfRangeException or OverflowException)
        {
            Log.Warn($"Cannot read subtitle track {index} of {path}", ex);
            return null;
        }
    }

    internal static string? ReadSubtitleText(Stream stream, int index)
    {
        var head = ReadAt(stream, 0, HeadBytes);
        if (head.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(head) != Matroska.EbmlId)
        {
            return null;
        }

        var tracks = Matroska.Read(stream, head, (i, _) => i == index).SubtitleTracks;
        return index < tracks.Count ? tracks[index].Text : null;
    }

    /// <summary>Formats of the subtitle tracks inside Matroska files that <see cref="ReadSubtitleText(string, int)"/> can extract.</summary>
    internal static bool IsTextFormat(string format) => format is "SRT" or "ASS" or "SSA";

    /// <summary>Frames per second from a frame duration; common NTSC rates are snapped (23.976, 29.97...).</summary>
    internal static double FrameRateFromDuration(double frameSeconds)
    {
        if (frameSeconds <= 0 || double.IsNaN(frameSeconds))
        {
            return 0;
        }

        var rate = 1 / frameSeconds;
        if (rate is < 1 or > 1000)
        {
            return 0;
        }

        foreach (var common in (ReadOnlySpan<double>)[24000 / 1001.0, 30000 / 1001.0, 60000 / 1001.0, 120000 / 1001.0])
        {
            if (Math.Abs(rate - common) < 0.002)
            {
                return Math.Round(common, 3);
            }
        }

        return Math.Round(rate, 3);
    }

    /// <summary>
    /// Language and forced flag from the tags of a subtitle file name ("movie.it.forced.srt");
    /// the tags are the dot-separated parts after the video's base name.
    /// </summary>
    internal static SubtitleTrack ExternalSubtitle(string subtitlePath, string videoPath)
    {
        var format = Path.GetExtension(subtitlePath).TrimStart('.').ToUpperInvariant();
        var baseName = Path.GetFileNameWithoutExtension(videoPath);
        var stem = Path.GetFileNameWithoutExtension(subtitlePath);
        var tags = stem.Length > baseName.Length && stem.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
            ? stem[(baseName.Length + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)
            : [];
        string? language = null;
        var forced = false;
        foreach (var tag in tags)
        {
            if (ForcedName.IsMatch(tag))
            {
                forced = true;
            }
            else
            {
                language ??= LanguageFromTag(tag);
            }
        }

        return new SubtitleTrack(format, language, forced) { External = true };
    }

    /// <summary>ISO 639-2 code of a file name tag: a 2/3-letter code or a language name in English or in that language.</summary>
    private static string? LanguageFromTag(string tag)
    {
        if (tag.Length is 2 or 3)
        {
            var code = NormalizeLanguage(tag);
            return code != null && (LanguageNames.Value.ContainsKey(code) || BibliographicCodes.ContainsKey(code)) ? code : null;
        }

        return LanguageNames.Value.TryGetValue(tag, out var named) ? named : null;
    }

    /// <summary>HDR name of an ITU-T H.273 transfer characteristic: 16 is PQ (SMPTE ST 2084), 18 is HLG.</summary>
    internal static string? HdrName(int transfer) => transfer switch
    {
        16 => "HDR10",
        18 => "HLG",
        _ => null,
    };

    /// <summary>Codec name of a video four-character code (MP4 sample entries, AVI/VFW compression).</summary>
    internal static string FourCcName(string fourcc) => fourcc.Trim('\0', ' ').ToLowerInvariant() switch
    {
        "avc1" or "avc2" or "avc3" or "avc4" or "h264" or "x264" or "davc" or "dva1" or "dvav" => "H.264",
        "hvc1" or "hev1" or "hevc" or "h265" or "x265" or "dvh1" or "dvhe" => "HEVC",
        "av01" or "dav1" => "AV1",
        "vvc1" or "vvi1" => "VVC",
        "vp09" => "VP9",
        "vp08" => "VP8",
        "mp4v" or "fmp4" => "MPEG-4",
        "xvid" => "XVID",
        "divx" or "dx50" or "div3" or "div4" => "DIVX",
        "mp2v" or "mpg2" or "m2v1" => "MPEG-2",
        "mp1v" or "mpg1" => "MPEG-1",
        "wvc1" or "vc-1" or "wmv3" => "VC-1",
        "apch" or "apcn" or "apcs" or "apco" or "ap4h" or "ap4x" => "PRORES",
        "jpeg" or "mjpg" or "mjpa" or "mjpb" => "MJPEG",
        "" => "?",
        var other => other.ToUpperInvariant(),
    };

    /// <summary>ISO 639-2/B codes, which .NET does not list (it uses the /T forms: deu, fra...).</summary>
    private static readonly Dictionary<string, string> BibliographicCodes = new()
    {
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["chi"] = "zho", ["cze"] = "ces", ["dut"] = "nld",
        ["fre"] = "fra", ["geo"] = "kat", ["ger"] = "deu", ["gre"] = "ell", ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri",
        ["may"] = "msa", ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["tib"] = "bod", ["wel"] = "cym",
    };

    /// <summary>Words that mark a subtitle as forced in a track name or a file name tag.</summary>
    internal static readonly System.Text.RegularExpressions.Regex ForcedName = new(
        @"\b(forced|forzat[io]|forzados?|forc[ée]s?|erzwungen)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>True when two ISO 639-2 codes name the same language ("ger" and "deu").</summary>
    internal static bool SameLanguage(string? a, string? b) =>
        a != null && b != null && string.Equals(BibliographicCodes.GetValueOrDefault(a, a), BibliographicCodes.GetValueOrDefault(b, b), StringComparison.Ordinal);

    /// <summary>Neutral language names (English and native, first word) and codes to their ISO 639-2 code.</summary>
    private static readonly Lazy<Dictionary<string, string>> LanguageNames = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            var code = culture.ThreeLetterISOLanguageName;
            if (code.Length != 3 || culture.TwoLetterISOLanguageName.Length != 2)
            {
                continue;
            }

            names.TryAdd(culture.EnglishName.Split(' ')[0], code);
            names.TryAdd(culture.NativeName.Split(' ')[0], code);
            names.TryAdd(code, code);
        }

        return names;
    });

    /// <summary>
    /// Lower-case ISO 639-2 code from a 3-letter code or a BCP 47 tag ("it", "pt-BR"); null for
    /// undetermined or unusable values.
    /// </summary>
    internal static string? NormalizeLanguage(string? code)
    {
        var primary = code?.Trim('\0', ' ').Split('-')[0].ToLowerInvariant();
        if (string.IsNullOrEmpty(primary) || primary is "und" or "zxx" or "mis" || !primary.All(char.IsAsciiLetterLower))
        {
            return null;
        }

        if (primary.Length == 2)
        {
            try
            {
                var three = CultureInfo.GetCultureInfo(primary).ThreeLetterISOLanguageName;
                return three.Length == 3 ? three : primary;
            }
            catch (CultureNotFoundException)
            {
                return primary;
            }
        }

        return primary.Length == 3 ? primary : null;
    }

    private static byte[] ReadAt(Stream stream, long position, int count)
    {
        if (position >= stream.Length)
        {
            return [];
        }

        count = (int)Math.Min(count, stream.Length - position);
        var buffer = new byte[count];
        stream.Position = position;
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return read == count ? buffer : buffer[..read];
    }

    /// <summary>Matroska / WebM (EBML): Segment → Tracks → TrackEntry (type 0x11 subtitles, type 1 video).</summary>
    private static class Matroska
    {
        public const uint EbmlId = 0x1A45DFA3;
        private const uint SegmentId = 0x18538067;
        private const uint SeekHeadId = 0x114D9B74;
        private const uint SeekId = 0x4DBB;
        private const uint SeekIdId = 0x53AB;
        private const uint SeekPositionId = 0x53AC;
        private const uint TracksId = 0x1654AE6B;
        private const uint TrackEntryId = 0xAE;
        private const uint TrackTypeId = 0x83;
        private const uint CodecIdId = 0x86;
        private const uint VideoId = 0xE0;
        private const uint PixelWidthId = 0xB0;
        private const uint PixelHeightId = 0xBA;
        private const uint PixelCropBottomId = 0x54AA;
        private const uint PixelCropTopId = 0x54BB;
        private const uint PixelCropLeftId = 0x54CC;
        private const uint PixelCropRightId = 0x54DD;
        private const uint LanguageId = 0x22B59C;
        private const uint LanguageBcp47Id = 0x22B59D;
        private const uint AudioId = 0xE1;
        private const uint ChannelsId = 0x9F;
        private const uint CodecPrivateId = 0x63A2;
        private const uint DefaultDurationId = 0x23E383;
        private const uint FlagForcedId = 0x55AA;
        private const uint NameId = 0x536E;
        private const uint ColourId = 0x55B0;
        private const uint TransferCharacteristicsId = 0x55BA;
        private const uint BlockAdditionMappingId = 0x41E4;
        private const uint BlockAddIdTypeId = 0x41E7;
        private const ulong VideoTrackType = 0x01;
        private const ulong AudioTrackType = 0x02;
        private const uint ClusterId = 0x1F43B675;
        private const uint InfoId = 0x1549A966;
        private const uint TimestampScaleId = 0x2AD7B1;
        private const uint CuesId = 0x1C53BB6B;
        private const uint CuePointId = 0xBB;
        private const uint CueTimeId = 0xB3;
        private const uint CueTrackPositionsId = 0xB7;
        private const uint CueTrackId = 0xF7;
        private const uint CueClusterPositionId = 0xF1;
        private const uint CueRelativePositionId = 0xF0;
        private const uint CueDurationId = 0xB2;
        private const uint SimpleBlockId = 0xA3;
        private const uint BlockGroupId = 0xA0;
        private const uint BlockId = 0xA1;
        private const uint BlockDurationId = 0x9B;
        private const uint TrackNumberId = 0xD7;
        private const uint ContentEncodingsId = 0x6D80;
        private const uint ContentEncodingId = 0x6240;
        private const uint ContentEncodingTypeId = 0x5033;
        private const uint ContentCompressionId = 0x5034;
        private const uint ContentCompAlgoId = 0x4254;
        private const uint ContentCompSettingsId = 0x4255;
        private const ulong SubtitleTrackType = 0x11;

        public static ContainerInfo Read(Stream stream, byte[] head) => Read(stream, head, (_, track) => track.IsForced);

        /// <summary>
        /// Reads the tracks; the text subtitle tracks <paramref name="extract"/> selects (by index in
        /// the subtitle list) get their <see cref="SubtitleTrack.Text"/>.
        /// </summary>
        public static ContainerInfo Read(Stream stream, byte[] head, Func<int, SubtitleTrack, bool> extract)
        {
            var position = 0L;
            if (!TryHeader(head, position, out var id, out var size, out var headerLength) || id != EbmlId)
            {
                return ContainerInfo.Empty;
            }

            position += headerLength + size;
            if (!TryHeader(head, position, out id, out size, out headerLength) || id != SegmentId)
            {
                return ContainerInfo.Empty;
            }

            var segmentData = position + headerLength;
            byte[]? tracks = null;
            long? tracksPosition = null;
            long? cuesPosition = null;
            long timestampScale = 1_000_000;
            position = segmentData;
            while (TryHeader(head, position, out id, out size, out headerLength))
            {
                var data = position + headerLength;
                if (id == TracksId && tracks == null)
                {
                    tracks = data + size <= head.Length
                        ? head[(int)data..(int)(data + size)]
                        : ReadAt(stream, data, (int)Math.Min(size, MaxIndexBytes));
                }
                else if (id == InfoId && data + size <= head.Length)
                {
                    timestampScale = ParseTimestampScale(head, data, data + size);
                }
                else if (id == SeekHeadId && data + size <= head.Length)
                {
                    tracksPosition ??= FindSeek(head, data, data + size, TracksId) is { } tracksRelative ? segmentData + tracksRelative : null;
                    cuesPosition ??= FindSeek(head, data, data + size, CuesId) is { } cuesRelative ? segmentData + cuesRelative : null;
                }
                else if (id == CuesId)
                {
                    cuesPosition ??= position;
                }

                if (id == ClusterId || size == long.MaxValue)
                {
                    break;
                }

                position = data + size;
            }

            // Tracks stored after the clusters: follow the SeekHead pointer.
            if (tracks == null && tracksPosition is { } at)
            {
                var header = ReadAt(stream, at, 12);
                if (TryHeader(header, 0, out id, out size, out headerLength) && id == TracksId)
                {
                    tracks = ReadAt(stream, at + headerLength, (int)Math.Min(size, MaxIndexBytes));
                }
            }

            if (tracks == null)
            {
                return ContainerInfo.Empty;
            }

            var textTracks = new List<TextTrack>();
            var info = ParseTracks(tracks, textTracks);
            var wanted = textTracks.Where(t => extract(t.Index, info.SubtitleTracks[t.Index])).ToList();
            if (wanted.Count > 0 && cuesPosition is { } cues)
            {
                info = info with { SubtitleTracks = WithText(stream, segmentData, cues, timestampScale, info.SubtitleTracks, wanted) };
            }

            return info;
        }

        private static long ParseTimestampScale(byte[] data, long start, long end)
        {
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                if (id == TimestampScaleId)
                {
                    var length = (int)Math.Min(size, Math.Max(0, data.Length - position - headerLength));
                    var scale = (long)ReadUnsigned(data.AsSpan((int)(position + headerLength), length));
                    return scale > 0 ? scale : 1_000_000;
                }

                position += headerLength + size;
            }

            return 1_000_000;
        }

        /// <summary>A text subtitle track that can be extracted: its place in the subtitle list and how its blocks are stored.</summary>
        private sealed record TextTrack(int Index, ulong Number, bool Ass, int Compression, byte[] StrippedHeader);

        private const int NoCompression = -1;
        private const int ZlibCompression = 0;
        private const int HeaderStripping = 3;
        private const int MaxSubtitleBlocks = 5000;

        /// <summary>
        /// Reads the blocks of text tracks through the Cues (mkvmerge indexes every subtitle block
        /// with its position in the cluster, so small reads are enough) and stores each track as an
        /// SRT document. Tracks without such cues are left without text.
        /// </summary>
        private static IReadOnlyList<SubtitleTrack> WithText(Stream stream, long segmentData, long cuesPosition, long timestampScale,
            IReadOnlyList<SubtitleTrack> subtitles, List<TextTrack> textTracks)
        {
            var header = ReadAt(stream, cuesPosition, 12);
            if (!TryHeader(header, 0, out var id, out var size, out var headerLength) || id != CuesId || size > MaxIndexBytes)
            {
                return subtitles;
            }

            var cues = ReadAt(stream, cuesPosition + headerLength, (int)size);
            var wanted = textTracks.ToDictionary(t => t.Number);
            var entries = new Dictionary<ulong, List<(long Time, long Cluster, long Relative, long Duration)>>();
            var position = 0L;
            while (TryHeader(cues, position, out id, out size, out headerLength))
            {
                var body = position + headerLength;
                if (id == CuePointId)
                {
                    long time = 0;
                    var inner = body;
                    while (inner < body + size && TryHeader(cues, inner, out var childId, out var childSize, out var childHeader))
                    {
                        var start = inner + childHeader;
                        if (childId == CueTimeId)
                        {
                            time = (long)ReadUnsigned(Slice(cues, start, childSize));
                        }
                        else if (childId == CueTrackPositionsId)
                        {
                            ulong track = 0;
                            long cluster = -1, relative = -1, duration = 0;
                            var field = start;
                            while (field < start + childSize && TryHeader(cues, field, out var fieldId, out var fieldSize, out var fieldHeader))
                            {
                                var value = (long)ReadUnsigned(Slice(cues, field + fieldHeader, fieldSize));
                                switch (fieldId)
                                {
                                    case CueTrackId: track = (ulong)value; break;
                                    case CueClusterPositionId: cluster = value; break;
                                    case CueRelativePositionId: relative = value; break;
                                    case CueDurationId: duration = value; break;
                                }

                                field += fieldHeader + fieldSize;
                            }

                            if (wanted.ContainsKey(track) && cluster >= 0 && relative >= 0)
                            {
                                if (!entries.TryGetValue(track, out var list))
                                {
                                    entries[track] = list = [];
                                }

                                list.Add((time, cluster, relative, duration));
                            }
                        }

                        inner += childHeader + childSize;
                    }
                }

                position = body + size;
            }

            var result = subtitles.ToList();
            foreach (var (number, list) in entries)
            {
                var track = wanted[number];
                if (list.Count > MaxSubtitleBlocks)
                {
                    continue;
                }

                var cuesText = new List<(long Start, long End, string Text)>();
                var clusterHeaders = new Dictionary<long, int>();
                foreach (var (time, cluster, relative, cueDuration) in list.DistinctBy(e => (e.Cluster, e.Relative)))
                {
                    var clusterStart = segmentData + cluster;
                    if (!clusterHeaders.TryGetValue(cluster, out var clusterHeader))
                    {
                        var bytes = ReadAt(stream, clusterStart, 12);
                        clusterHeader = TryHeader(bytes, 0, out var clusterId, out _, out var length) && clusterId == ClusterId ? length : 0;
                        clusterHeaders[cluster] = clusterHeader;
                    }

                    if (clusterHeader == 0 || ReadBlock(stream, clusterStart + clusterHeader + relative, track) is not { } block)
                    {
                        continue;
                    }

                    var duration = block.Duration > 0 ? block.Duration : cueDuration > 0 ? cueDuration : 0;
                    var startMs = time * timestampScale / 1_000_000;
                    var endMs = duration > 0 ? (time + duration) * timestampScale / 1_000_000 : startMs + 2000;
                    if (block.Text.Length > 0)
                    {
                        cuesText.Add((startMs, endMs, block.Text));
                    }
                }

                if (cuesText.Count > 0)
                {
                    result[track.Index] = result[track.Index] with { Text = ToSrt(cuesText) };
                }
            }

            return result;
        }

        private static ReadOnlySpan<byte> Slice(byte[] data, long start, long size) =>
            data.AsSpan((int)Math.Min(start, data.Length), (int)Math.Max(0, Math.Min(size, data.Length - start)));

        /// <summary>Text and duration of the SimpleBlock or BlockGroup at <paramref name="position"/>, when it belongs to the track.</summary>
        private static (string Text, long Duration)? ReadBlock(Stream stream, long position, TextTrack track)
        {
            var header = ReadAt(stream, position, 12);
            if (!TryHeader(header, 0, out var id, out var size, out var headerLength) || id is not (SimpleBlockId or BlockGroupId) || size > 1024 * 1024)
            {
                return null;
            }

            var element = ReadAt(stream, position + headerLength, (int)size);
            byte[]? block = null;
            long duration = 0;
            if (id == SimpleBlockId)
            {
                block = element;
            }
            else
            {
                var inner = 0L;
                while (TryHeader(element, inner, out var childId, out var childSize, out var childHeader))
                {
                    var start = inner + childHeader;
                    if (childId == BlockId)
                    {
                        block = Slice(element, start, childSize).ToArray();
                    }
                    else if (childId == BlockDurationId)
                    {
                        duration = (long)ReadUnsigned(Slice(element, start, childSize));
                    }

                    inner = start + childSize;
                }
            }

            // Block: track number (EBML variable-size integer), relative timestamp (2), flags (1), data.
            if (block == null || block.Length < 4)
            {
                return null;
            }

            var numberLength = VintLength(block[0]);
            if (numberLength == 0 || block.Length < numberLength + 3)
            {
                return null;
            }

            ulong number = (ulong)(block[0] & (0xFF >> numberLength));
            for (var i = 1; i < numberLength; i++)
            {
                number = (number << 8) | block[i];
            }

            if (number != track.Number || (block[numberLength + 2] & 0x06) != 0)
            {
                // Another track, or laced frames (never used for text subtitles).
                return null;
            }

            var data = block.AsSpan(numberLength + 3).ToArray();
            if (track.Compression == HeaderStripping)
            {
                data = [.. track.StrippedHeader, .. data];
            }
            else if (track.Compression == ZlibCompression)
            {
                using var input = new System.IO.Compression.ZLibStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                input.CopyTo(output);
                data = output.ToArray();
            }

            var text = Encoding.UTF8.GetString(data).TrimEnd('\0').Trim();
            return (track.Ass ? AssDialogueText(text) : text.Replace("\r\n", "\n"), duration);
        }

        /// <summary>
        /// Text of a Matroska ASS/SSA block ("ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text")
        /// without override tags.
        /// </summary>
        internal static string AssDialogueText(string block)
        {
            var fields = block.Split(',', 9);
            var text = fields.Length == 9 ? fields[8] : block;
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\{[^}]*\}", "");
            return text.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ").Trim();
        }

        internal static string ToSrt(IEnumerable<(long Start, long End, string Text)> cues)
        {
            var sb = new StringBuilder();
            var index = 1;
            foreach (var (start, end, text) in cues.OrderBy(c => c.Start))
            {
                sb.Append(index++).Append('\n')
                  .Append(SrtTime(start)).Append(" --> ").Append(SrtTime(Math.Max(end, start))).Append('\n')
                  .Append(text).Append("\n\n");
            }

            return sb.ToString();
        }

        private static string SrtTime(long ms) => string.Create(CultureInfo.InvariantCulture,
            $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");

        private static long? FindSeek(byte[] data, long start, long end, uint wanted)
        {
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                var body = position + headerLength;
                if (id == SeekId)
                {
                    uint seekId = 0;
                    long? seekPosition = null;
                    var inner = body;
                    while (inner < body + size && TryHeader(data, inner, out var childId, out var childSize, out var childHeader))
                    {
                        var value = data.AsSpan((int)(inner + childHeader), (int)childSize);
                        if (childId == SeekIdId)
                        {
                            seekId = (uint)ReadUnsigned(value);
                        }
                        else if (childId == SeekPositionId)
                        {
                            seekPosition = (long)ReadUnsigned(value);
                        }

                        inner += childHeader + childSize;
                    }

                    if (seekId == wanted && seekPosition.HasValue)
                    {
                        return seekPosition;
                    }
                }

                position = body + size;
            }

            return null;
        }

        private static ContainerInfo ParseTracks(byte[] data, List<TextTrack> textTracks)
        {
            var subtitles = new List<SubtitleTrack>();
            var audio = new List<AudioTrack>();
            int width = 0, height = 0;
            string? videoCodec = null;
            string? hdr = null;
            double frameRate = 0;
            var position = 0L;
            while (TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                var body = position + headerLength;
                if (id == TrackEntryId && body + size <= data.Length)
                {
                    ulong type = 0;
                    var codec = "";
                    string? language = null;
                    string? languageBcp47 = null;
                    string? name = null;
                    var forced = false;
                    var channels = 0;
                    ulong defaultDuration = 0;
                    ulong number = 0;
                    var compression = NoCompression;
                    byte[] strippedHeader = [];
                    var dolbyVision = false;
                    byte[] codecPrivate = [];
                    VideoElement video = default;
                    var inner = body;
                    while (inner < body + size && TryHeader(data, inner, out var childId, out var childSize, out var childHeader))
                    {
                        var start = inner + childHeader;
                        var value = data.AsSpan((int)start, (int)Math.Min(childSize, data.Length - start));
                        switch (childId)
                        {
                            case TrackTypeId: type = ReadUnsigned(value); break;
                            case CodecIdId: codec = Encoding.ASCII.GetString(value).TrimEnd('\0'); break;
                            case LanguageId: language = Encoding.ASCII.GetString(value); break;
                            case LanguageBcp47Id: languageBcp47 = Encoding.ASCII.GetString(value); break;
                            case NameId: name = Encoding.UTF8.GetString(value).TrimEnd('\0').Trim(); break;
                            case FlagForcedId: forced = ReadUnsigned(value) != 0; break;
                            case DefaultDurationId: defaultDuration = ReadUnsigned(value); break;
                            case CodecPrivateId: codecPrivate = value.ToArray(); break;
                            case VideoId: video = ParseVideo(data, start, start + childSize); break;
                            case AudioId: channels = ParseChannels(data, start, start + childSize); break;
                            case BlockAdditionMappingId: dolbyVision |= IsDolbyVisionMapping(data, start, start + childSize); break;
                            case TrackNumberId: number = ReadUnsigned(value); break;
                            case ContentEncodingsId: (compression, strippedHeader) = ParseCompression(data, start, start + childSize); break;
                        }

                        inner += childHeader + childSize;
                    }

                    // The Matroska default language is English; LanguageBCP47 wins when present.
                    var trackLanguage = NormalizeLanguage(languageBcp47 ?? language ?? "eng");
                    if (type == SubtitleTrackType)
                    {
                        var track = new SubtitleTrack(CodecName(codec), trackLanguage, forced, string.IsNullOrEmpty(name) ? null : name);
                        var textCodec = codec.ToUpperInvariant() switch
                        {
                            "S_TEXT/UTF8" or "S_TEXT/ASCII" => (bool?)false,
                            "S_TEXT/ASS" or "S_TEXT/SSA" or "S_ASS" or "S_SSA" => true,
                            _ => null,
                        };
                        if (textCodec is { } ass && number > 0 && compression is NoCompression or ZlibCompression or HeaderStripping)
                        {
                            textTracks.Add(new TextTrack(subtitles.Count, number, ass, compression, strippedHeader));
                        }

                        subtitles.Add(track);
                    }
                    else if (type == AudioTrackType)
                    {
                        audio.Add(new AudioTrack(AudioCodecName(codec), trackLanguage, channels));
                    }
                    else if (type == VideoTrackType && videoCodec == null)
                    {
                        videoCodec = VideoCodecName(codec, codecPrivate);
                        (width, height) = (video.Width, video.Height);
                        hdr = dolbyVision ? "DV" : HdrName(video.Transfer);
                        frameRate = defaultDuration > 0 ? FrameRateFromDuration(defaultDuration / 1e9) : 0;
                    }
                }

                position = body + size;
            }

            return new ContainerInfo(subtitles, width, height)
            {
                Audio = audio,
                VideoCodec = videoCodec,
                Hdr = hdr,
                FrameRate = frameRate,
            };
        }

        /// <summary>
        /// Compression of a track's blocks from ContentEncodings: <see cref="NoCompression"/>, zlib,
        /// header stripping (with the stripped bytes) or another value that cannot be read here
        /// (encryption, bzlib, lzo).
        /// </summary>
        private static (int Algorithm, byte[] Settings) ParseCompression(byte[] data, long start, long end)
        {
            var result = (NoCompression, Array.Empty<byte>());
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                if (id == ContentEncodingId)
                {
                    var inner = position + headerLength;
                    while (inner < position + headerLength + size && TryHeader(data, inner, out var childId, out var childSize, out var childHeader))
                    {
                        var body = inner + childHeader;
                        if (childId == ContentEncodingTypeId && ReadUnsigned(Slice(data, body, childSize)) != 0)
                        {
                            return (int.MaxValue, []);
                        }

                        if (childId == ContentCompressionId)
                        {
                            // ContentCompAlgo defaults to zlib.
                            var algorithm = ZlibCompression;
                            byte[] settings = [];
                            var field = body;
                            while (field < body + childSize && TryHeader(data, field, out var fieldId, out var fieldSize, out var fieldHeader))
                            {
                                if (fieldId == ContentCompAlgoId)
                                {
                                    algorithm = (int)Math.Min(ReadUnsigned(Slice(data, field + fieldHeader, fieldSize)), int.MaxValue);
                                }
                                else if (fieldId == ContentCompSettingsId)
                                {
                                    settings = Slice(data, field + fieldHeader, fieldSize).ToArray();
                                }

                                field += fieldHeader + fieldSize;
                            }

                            result = (algorithm, settings);
                        }

                        inner = body + childSize;
                    }
                }

                position += headerLength + size;
            }

            return result;
        }

        /// <summary>A BlockAdditionMapping of type dvcC/dvvC/dvwC carries a Dolby Vision configuration.</summary>
        private static bool IsDolbyVisionMapping(byte[] data, long start, long end)
        {
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                if (id == BlockAddIdTypeId)
                {
                    var length = (int)Math.Min(size, Math.Max(0, data.Length - position - headerLength));
                    return ReadUnsigned(data.AsSpan((int)(position + headerLength), length)) is 0x64766343 or 0x64767643 or 0x64767743;
                }

                position += headerLength + size;
            }

            return false;
        }

        internal static string? VideoCodecName(string codecId, ReadOnlySpan<byte> codecPrivate)
        {
            var id = codecId.ToUpperInvariant();
            return id switch
            {
                "" => null,
                "V_MPEGH/ISO/HEVC" => "HEVC",
                "V_MPEG4/ISO/AVC" => "H.264",
                "V_MPEGI/ISO/VVC" => "VVC",
                "V_AV1" => "AV1",
                "V_VP9" => "VP9",
                "V_VP8" => "VP8",
                "V_MPEG2" => "MPEG-2",
                "V_MPEG1" => "MPEG-1",
                "V_THEORA" => "THEORA",
                "V_PRORES" => "PRORES",
                "V_MS/VFW/FOURCC" => codecPrivate.Length >= 20 ? FourCcName(Encoding.ASCII.GetString(codecPrivate.Slice(16, 4))) : "VFW",
                _ when id.StartsWith("V_MPEG4/", StringComparison.Ordinal) => "MPEG-4",
                _ when id.StartsWith("V_REAL/", StringComparison.Ordinal) => "REALVIDEO",
                _ => id.StartsWith("V_", StringComparison.Ordinal) ? id[2..] : id,
            };
        }

        /// <summary>Channels of an Audio element (1 when absent, as the specification says).</summary>
        private static int ParseChannels(byte[] data, long start, long end)
        {
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                if (id == ChannelsId)
                {
                    var length = (int)Math.Min(size, Math.Max(0, data.Length - position - headerLength));
                    var channels = ReadUnsigned(data.AsSpan((int)(position + headerLength), length));
                    return channels is > 0 and < 64 ? (int)channels : 0;
                }

                position += headerLength + size;
            }

            return 1;
        }

        internal static string AudioCodecName(string codecId)
        {
            var id = codecId.ToUpperInvariant();
            return id switch
            {
                "A_AC3" or "A_AC3/BSID9" or "A_AC3/BSID10" => "AC3",
                "A_EAC3" => "E-AC3",
                "A_DTS" => "DTS",
                "A_DTS/EXPRESS" or "A_DTS/LOSSLESS" => "DTS-HD",
                "A_TRUEHD" or "A_MLP" => "TRUEHD",
                "A_MPEG/L3" => "MP3",
                "A_MPEG/L2" or "A_MPEG/L1" => "MP2",
                "A_FLAC" => "FLAC",
                "A_OPUS" => "OPUS",
                "A_VORBIS" => "VORBIS",
                "A_ALAC" => "ALAC",
                _ when id.StartsWith("A_AAC", StringComparison.Ordinal) => "AAC",
                _ when id.StartsWith("A_PCM", StringComparison.Ordinal) => "PCM",
                _ => id.StartsWith("A_", StringComparison.Ordinal) ? id[2..] : id,
            };
        }

        private readonly record struct VideoElement(int Width, int Height, int Transfer);

        /// <summary>
        /// Visible frame size of a Video element (pixel size minus the crop margins) and the
        /// transfer characteristics of its Colour element (0 when absent).
        /// </summary>
        private static VideoElement ParseVideo(byte[] data, long start, long end)
        {
            long width = 0, height = 0, cropTop = 0, cropBottom = 0, cropLeft = 0, cropRight = 0;
            var transfer = 0;
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                var length = (int)Math.Min(size, Math.Max(0, data.Length - position - headerLength));
                var value = (long)ReadUnsigned(data.AsSpan((int)(position + headerLength), length));
                switch (id)
                {
                    case PixelWidthId: width = value; break;
                    case PixelHeightId: height = value; break;
                    case PixelCropTopId: cropTop = value; break;
                    case PixelCropBottomId: cropBottom = value; break;
                    case PixelCropLeftId: cropLeft = value; break;
                    case PixelCropRightId: cropRight = value; break;
                    case ColourId: transfer = ParseTransfer(data, position + headerLength, position + headerLength + size); break;
                }

                position += headerLength + size;
            }

            width -= cropLeft + cropRight;
            height -= cropTop + cropBottom;
            return width is > 0 and < 100_000 && height is > 0 and < 100_000
                ? new VideoElement((int)width, (int)height, transfer)
                : new VideoElement(0, 0, transfer);
        }

        private static int ParseTransfer(byte[] data, long start, long end)
        {
            var position = start;
            while (position < end && TryHeader(data, position, out var id, out var size, out var headerLength))
            {
                if (id == TransferCharacteristicsId)
                {
                    var length = (int)Math.Min(size, Math.Max(0, data.Length - position - headerLength));
                    return (int)Math.Min(ReadUnsigned(data.AsSpan((int)(position + headerLength), length)), 255);
                }

                position += headerLength + size;
            }

            return 0;
        }

        internal static string CodecName(string codecId) => codecId.ToUpperInvariant() switch
        {
            "S_TEXT/UTF8" or "S_TEXT/ASCII" => "SRT",
            "S_TEXT/ASS" or "S_ASS" => "ASS",
            "S_TEXT/SSA" or "S_SSA" => "SSA",
            "S_TEXT/WEBVTT" or "D_WEBVTT/SUBTITLES" or "D_WEBVTT/CAPTIONS" => "VTT",
            "S_HDMV/PGS" => "PGS",
            "S_HDMV/TEXTST" => "TEXTST",
            "S_VOBSUB" => "VOBSUB",
            "S_DVBSUB" => "DVB",
            "S_TEXT/USF" => "USF",
            "S_KATE" => "KATE",
            var other => other.StartsWith("S_", StringComparison.Ordinal) ? other[2..] : other,
        };

        /// <summary>Reads an element header; unknown sizes are reported as <see cref="long.MaxValue"/>.</summary>
        private static bool TryHeader(byte[] data, long position, out uint id, out long size, out int headerLength)
        {
            id = 0;
            size = 0;
            headerLength = 0;
            if (position < 0 || position >= data.Length)
            {
                return false;
            }

            var idLength = VintLength(data[position]);
            if (idLength is 0 or > 4 || position + idLength >= data.Length)
            {
                return false;
            }

            for (var i = 0; i < idLength; i++)
            {
                id = (id << 8) | data[position + i];
            }

            var sizeLength = VintLength(data[position + idLength]);
            if (sizeLength == 0 || position + idLength + sizeLength > data.Length)
            {
                return false;
            }

            var first = data[position + idLength] & (0xFF >> sizeLength);
            ulong value = (ulong)first;
            var allOnes = first == (0xFF >> sizeLength);
            for (var i = 1; i < sizeLength; i++)
            {
                var b = data[position + idLength + i];
                allOnes &= b == 0xFF;
                value = (value << 8) | b;
            }

            size = allOnes ? long.MaxValue : (long)Math.Min(value, long.MaxValue / 2);
            headerLength = idLength + sizeLength;
            return true;
        }

        private static int VintLength(byte first)
        {
            for (var length = 1; length <= 8; length++)
            {
                if ((first & (0x80 >> (length - 1))) != 0)
                {
                    return length;
                }
            }

            return 0;
        }

        private static ulong ReadUnsigned(ReadOnlySpan<byte> value)
        {
            ulong result = 0;
            foreach (var b in value[..Math.Min(value.Length, 8)])
            {
                result = (result << 8) | b;
            }

            return result;
        }
    }

    /// <summary>ISO BMFF (MP4, MOV, M4V, 3GP): moov → trak → mdia → hdlr (subtitle handlers, "vide" + tkhd size).</summary>
    private static class IsoBmff
    {
        private static readonly string[] SubtitleHandlers = ["sbtl", "subt", "clcp"];

        public static ContainerInfo Read(Stream stream)
        {
            var position = 0L;
            var length = stream.Length;
            while (position + 8 <= length)
            {
                var header = ReadAt(stream, position, 16);
                if (header.Length < 8)
                {
                    break;
                }

                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var type = Encoding.ASCII.GetString(header, 4, 4);
                var headerLength = 8;
                if (size == 1 && header.Length >= 16)
                {
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                    headerLength = 16;
                }
                else if (size == 0)
                {
                    size = length - position;
                }

                if (size < headerLength)
                {
                    break;
                }

                if (type == "moov")
                {
                    return size - headerLength > MaxIndexBytes
                        ? ContainerInfo.Empty
                        : ParseMoov(ReadAt(stream, position + headerLength, (int)(size - headerLength)));
                }

                position += size;
            }

            return ContainerInfo.Empty;
        }

        private static ContainerInfo ParseMoov(byte[] moov)
        {
            var subtitles = new List<SubtitleTrack>();
            var audio = new List<AudioTrack>();
            int width = 0, height = 0;
            string? videoCodec = null;
            string? hdr = null;
            double frameRate = 0;
            foreach (var (type, start, end) in Boxes(moov, 0, moov.Length))
            {
                if (type != "trak")
                {
                    continue;
                }

                string? handler = null;
                string? format = null;
                string? language = null;
                uint timescale = 0;
                uint frameDelta = 0;
                var channels = 0;
                (int Start, int End) entryBox = default;
                var size = Boxes(moov, start, end).Where(b => b.Type == "tkhd").Select(b => TrackSize(moov, b.Start, b.End)).FirstOrDefault();
                foreach (var mdia in Boxes(moov, start, end).Where(b => b.Type == "mdia"))
                {
                    foreach (var child in Boxes(moov, mdia.Start, mdia.End))
                    {
                        if (child.Type == "hdlr" && child.End - child.Start >= 12)
                        {
                            handler = Encoding.ASCII.GetString(moov, child.Start + 8, 4);
                        }
                        else if (child.Type == "mdhd")
                        {
                            (timescale, language) = MediaHeader(moov, child.Start, child.End);
                        }
                        else if (child.Type == "minf" && Boxes(moov, child.Start, child.End).FirstOrDefault(b => b.Type == "stbl") is { Type: not null } stbl)
                        {
                            frameDelta = TypicalSampleDelta(moov, stbl.Start, stbl.End);
                            if (FirstSampleEntry(moov, stbl.Start, stbl.End) is { } entry)
                            {
                                entryBox = (entry, Math.Min(stbl.End, entry + (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(entry)), int.MaxValue / 2)));
                                format = Encoding.ASCII.GetString(moov, entry + 4, 4);
                                // AudioSampleEntry: size, format, 6 reserved, data reference (2), version (2),
                                // 6 reserved, channel count. QuickTime version 2 keeps the count elsewhere.
                                if (entry + 26 <= stbl.End && BinaryPrimitives.ReadUInt16BigEndian(moov.AsSpan(entry + 16)) != 2)
                                {
                                    channels = BinaryPrimitives.ReadUInt16BigEndian(moov.AsSpan(entry + 24));
                                }
                            }
                        }
                    }
                }

                if (handler != null && SubtitleHandlers.Contains(handler))
                {
                    subtitles.Add(new SubtitleTrack(FormatName(format), language));
                }
                else if (handler == "soun")
                {
                    // AC-3 and E-AC-3 entries always say 2 channels: the real layout is in their dac3/dec3 box.
                    var known = format is not ("ac-3" or "ec-3") && channels is > 0 and < 64;
                    audio.Add(new AudioTrack(AudioFormatName(format), language, known ? channels : 0));
                }
                else if (handler == "vide" && videoCodec == null && format != null)
                {
                    videoCodec = FourCcName(format);
                    (width, height) = size;
                    hdr = VideoEntryHdr(moov, format, entryBox.Start, entryBox.End);
                    frameRate = timescale > 0 && frameDelta > 0 ? FrameRateFromDuration((double)frameDelta / timescale) : 0;
                }
                else if (handler == "vide" && width == 0 && size.Width > 0)
                {
                    (width, height) = size;
                }
            }

            return new ContainerInfo(subtitles, width, height)
            {
                Audio = audio,
                VideoCodec = videoCodec,
                Hdr = hdr,
                FrameRate = frameRate,
            };
        }

        /// <summary>
        /// Dolby Vision from the sample entry type or its dvcC/dvvC box, otherwise PQ or HLG from
        /// its colr (nclx) box. VisualSampleEntry fields take 78 bytes after the 8-byte header.
        /// </summary>
        private static string? VideoEntryHdr(byte[] data, string format, int entry, int end)
        {
            if (format is "dvh1" or "dvhe" or "dva1" or "dvav" or "dav1")
            {
                return "DV";
            }

            string? hdr = null;
            foreach (var box in Boxes(data, entry + 86, end))
            {
                if (box.Type is "dvcC" or "dvvC" or "dvwC")
                {
                    return "DV";
                }

                if (box.Type == "colr" && box.End - box.Start >= 10 && Encoding.ASCII.GetString(data, box.Start, 4) is "nclx" or "nclc")
                {
                    hdr ??= HdrName(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(box.Start + 6)));
                }
            }

            return hdr;
        }

        /// <summary>The most frequent sample duration in stts (the frame duration of a video track).</summary>
        private static uint TypicalSampleDelta(byte[] data, int start, int end)
        {
            foreach (var stts in Boxes(data, start, end).Where(b => b.Type == "stts"))
            {
                var count = stts.End - stts.Start >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Start + 4)) : 0;
                uint best = 0, bestCount = 0;
                for (var i = 0; i < count && stts.Start + 16 + i * 8 <= stts.End; i++)
                {
                    var samples = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Start + 8 + i * 8));
                    if (samples > bestCount)
                    {
                        (best, bestCount) = (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Start + 12 + i * 8)), samples);
                    }
                }

                return best;
            }

            return 0;
        }

        /// <summary>Timescale and language of mdhd (three 5-bit letters + 0x60 after the times).</summary>
        private static (uint Timescale, string? Language) MediaHeader(byte[] data, int start, int end)
        {
            var version1 = data[start] == 1;
            var timescaleOffset = start + (version1 ? 20 : 12);
            var timescale = timescaleOffset + 4 <= end ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(timescaleOffset)) : 0;
            var offset = start + (version1 ? 32 : 20);
            if (offset + 2 > end)
            {
                return (timescale, null);
            }

            var packed = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            var letters = new string([(char)(((packed >> 10) & 0x1F) + 0x60), (char)(((packed >> 5) & 0x1F) + 0x60), (char)((packed & 0x1F) + 0x60)]);
            return (timescale, NormalizeLanguage(letters));
        }

        internal static string AudioFormatName(string? fourcc) => fourcc switch
        {
            "mp4a" => "AAC",
            "ac-3" => "AC3",
            "ec-3" => "E-AC3",
            "dtsc" or "dtsh" or "dtsl" or "dtse" => "DTS",
            "mlpa" => "TRUEHD",
            ".mp3" => "MP3",
            "Opus" => "OPUS",
            "fLaC" => "FLAC",
            "alac" => "ALAC",
            "lpcm" or "sowt" or "twos" or "ipcm" => "PCM",
            null or "" => "?",
            _ => fourcc.Trim().ToUpperInvariant(),
        };

        /// <summary>Presentation size from tkhd (16.16 fixed point, after the 3x3 matrix).</summary>
        private static (int Width, int Height) TrackSize(byte[] data, int start, int end)
        {
            var version = data[start];
            var offset = start + (version == 1 ? 88 : 76);
            if (offset + 8 > end)
            {
                return default;
            }

            var width = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset)) >> 16);
            var height = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4)) >> 16);
            return width > 0 && height > 0 ? (width, height) : default;
        }

        /// <summary>Position of the first sample entry (its size field) in stbl → stsd.</summary>
        private static int? FirstSampleEntry(byte[] data, int stblStart, int stblEnd)
        {
            foreach (var stsd in Boxes(data, stblStart, stblEnd).Where(b => b.Type == "stsd"))
            {
                // version/flags (4) + entry count (4) + first entry: size (4) + format (4)
                if (stsd.End - stsd.Start >= 16)
                {
                    return stsd.Start + 8;
                }
            }

            return null;
        }

        internal static string FormatName(string? fourcc) => fourcc switch
        {
            "tx3g" or "text" => "TX3G",
            "wvtt" => "VTT",
            "stpp" => "TTML",
            "c608" => "CEA-608",
            "c708" => "CEA-708",
            null or "" => "TEXT",
            _ => fourcc.Trim().ToUpperInvariant(),
        };

        private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] data, int start, int end)
        {
            var position = start;
            while (position + 8 <= end)
            {
                long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
                var headerLength = 8;
                if (size == 1 && position + 16 <= end)
                {
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position + 8));
                    headerLength = 16;
                }
                else if (size == 0)
                {
                    size = end - position;
                }

                if (size < headerLength || position + size > end)
                {
                    yield break;
                }

                yield return (Encoding.ASCII.GetString(data, position + 4, 4), position + headerLength, (int)(position + size));
                position += (int)size;
            }
        }
    }

    /// <summary>MPEG-TS / M2TS: subtitle and audio streams declared in the PMT.</summary>
    private static class TransportStream
    {
        private const byte SyncByte = 0x47;

        public static (int Size, int Offset)? DetectPacketLayout(byte[] head)
        {
            foreach (var (size, offset) in new[] { (188, 0), (192, 4) })
            {
                if (head.Length > offset + size * 3
                    && head[offset] == SyncByte && head[offset + size] == SyncByte && head[offset + size * 2] == SyncByte)
                {
                    return (size, offset);
                }
            }

            return null;
        }

        public static ContainerInfo Read(byte[] data, int packetSize, int syncOffset)
        {
            var sections = new Dictionary<int, List<byte>>();
            var pmtPids = new HashSet<int>();
            var parsedPmts = new HashSet<int>();
            var patSeen = false;
            var subtitles = new List<SubtitleTrack>();
            var audio = new List<AudioTrack>();
            var video = new List<(string Codec, bool DolbyVision)>();

            for (var p = syncOffset; p + 188 <= data.Length; p += packetSize)
            {
                if (data[p] != SyncByte)
                {
                    continue;
                }

                var pid = ((data[p + 1] & 0x1F) << 8) | data[p + 2];
                var isTable = pid == 0 || pmtPids.Contains(pid);
                if (!isTable || parsedPmts.Contains(pid) || (pid == 0 && patSeen))
                {
                    continue;
                }

                var unitStart = (data[p + 1] & 0x40) != 0;
                var adaptation = (data[p + 3] >> 4) & 0x3;
                var payload = p + 4;
                if (adaptation is 2 or 0)
                {
                    continue;
                }

                if (adaptation == 3)
                {
                    payload += 1 + data[payload];
                }

                if (payload >= p + 188)
                {
                    continue;
                }

                if (unitStart)
                {
                    var pointer = data[payload];
                    var sectionStart = payload + 1 + pointer;
                    if (sectionStart >= p + 188)
                    {
                        continue;
                    }

                    sections[pid] = new List<byte>(data.AsSpan(sectionStart, p + 188 - sectionStart).ToArray());
                }
                else if (sections.TryGetValue(pid, out var pending))
                {
                    pending.AddRange(data.AsSpan(payload, p + 188 - payload).ToArray());
                }
                else
                {
                    continue;
                }

                var section = sections[pid];
                if (section.Count < 3)
                {
                    continue;
                }

                var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
                if (section.Count < sectionLength + 3)
                {
                    continue;
                }

                var table = section.GetRange(0, sectionLength + 3).ToArray();
                sections.Remove(pid);
                if (pid == 0 && table[0] == 0x00)
                {
                    patSeen = true;
                    for (var i = 8; i + 4 <= table.Length - 4; i += 4)
                    {
                        var program = (table[i] << 8) | table[i + 1];
                        if (program != 0)
                        {
                            pmtPids.Add(((table[i + 2] & 0x1F) << 8) | table[i + 3]);
                        }
                    }
                }
                else if (table[0] == 0x02)
                {
                    parsedPmts.Add(pid);
                    ParsePmt(table, subtitles, audio, video);
                    if (patSeen && pmtPids.IsSubsetOf(parsedPmts))
                    {
                        break;
                    }
                }
            }

            return new ContainerInfo(subtitles, 0, 0)
            {
                Audio = audio,
                VideoCodec = video.Count > 0 ? video[0].Codec : null,
                Hdr = video.Any(v => v.DolbyVision) ? "DV" : null,
            };
        }

        private static void ParsePmt(byte[] table, List<SubtitleTrack> subtitles, List<AudioTrack> audio, List<(string Codec, bool DolbyVision)> video)
        {
            var end = table.Length - 4; // CRC32
            var programInfoLength = ((table[10] & 0x0F) << 8) | table[11];
            for (var i = 12 + programInfoLength; i + 5 <= end;)
            {
                var streamType = table[i];
                var infoLength = ((table[i + 3] & 0x0F) << 8) | table[i + 4];
                var descriptors = table.AsSpan(i + 5, Math.Max(0, Math.Min(infoLength, end - i - 5)));
                var subtitle = streamType switch
                {
                    0x90 => "PGS",
                    0x92 => "TEXTST",
                    0x06 => DescriptorSubtitle(descriptors),
                    _ => null,
                };
                var videoCodec = streamType switch
                {
                    0x01 => "MPEG-1",
                    0x02 => "MPEG-2",
                    0x10 => "MPEG-4",
                    0x1B => "H.264",
                    0x24 => "HEVC",
                    0x33 => "VVC",
                    0xEA => "VC-1",
                    _ => null,
                };
                if (subtitle != null)
                {
                    subtitles.Add(new SubtitleTrack(subtitle, DescriptorLanguage(descriptors)));
                }
                else if (videoCodec != null)
                {
                    // Tag 0xB0 is the Dolby Vision video stream descriptor.
                    video.Add((videoCodec, FindDescriptor(descriptors, 0xB0)));
                }
                else if (AudioStreamName(streamType, descriptors) is { } codec)
                {
                    audio.Add(new AudioTrack(codec, DescriptorLanguage(descriptors), 0));
                }

                i += 5 + infoLength;
            }
        }

        /// <summary>Audio codec of a PMT stream (MPEG, ATSC and Blu-ray stream types, DVB descriptors).</summary>
        private static string? AudioStreamName(byte streamType, ReadOnlySpan<byte> descriptors) => streamType switch
        {
            0x03 or 0x04 => "MP2",
            0x0F or 0x11 => "AAC",
            0x81 => "AC3",
            0x82 => "DTS",
            0x83 => "TRUEHD",
            0x84 or 0x87 or 0xA1 => "E-AC3",
            0x85 or 0x86 or 0xA2 => "DTS-HD",
            0x06 => FindDescriptor(descriptors, 0x6A) ? "AC3"
                : FindDescriptor(descriptors, 0x7A) ? "E-AC3"
                : FindDescriptor(descriptors, 0x7B) ? "DTS"
                : FindDescriptor(descriptors, 0x7C) ? "AAC"
                : null,
            _ => null,
        };

        private static bool FindDescriptor(ReadOnlySpan<byte> descriptors, byte wanted)
        {
            for (var d = 0; d + 2 <= descriptors.Length; d += 2 + descriptors[d + 1])
            {
                if (descriptors[d] == wanted)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Language of an ISO 639 language descriptor (tag 0x0A), or of the first entry of a DVB
        /// subtitling (0x59) or teletext (0x56) descriptor.
        /// </summary>
        private static string? DescriptorLanguage(ReadOnlySpan<byte> descriptors)
        {
            for (var d = 0; d + 2 <= descriptors.Length; d += 2 + descriptors[d + 1])
            {
                if (descriptors[d] is 0x0A or 0x59 or 0x56 && descriptors[d + 1] >= 3 && d + 5 <= descriptors.Length)
                {
                    return NormalizeLanguage(Encoding.ASCII.GetString(descriptors.Slice(d + 2, 3)));
                }
            }

            return null;
        }

        /// <summary>Private PES streams carry subtitles when they have a DVB subtitling or teletext subtitle descriptor.</summary>
        private static string? DescriptorSubtitle(ReadOnlySpan<byte> descriptors)
        {
            for (var d = 0; d + 2 <= descriptors.Length;)
            {
                var tag = descriptors[d];
                var length = descriptors[d + 1];
                var body = descriptors.Slice(d + 2, Math.Min(length, descriptors.Length - d - 2));
                if (tag == 0x59)
                {
                    return "DVB";
                }

                if (tag == 0x56)
                {
                    // Teletext entries: language (3) + type (5 bits) + magazine/page; 2 and 5 are subtitle pages.
                    for (var e = 0; e + 5 <= body.Length; e += 5)
                    {
                        if ((body[e + 3] >> 3) is 2 or 5)
                        {
                            return "TELETEXT";
                        }
                    }
                }

                d += 2 + length;
            }

            return null;
        }
    }
}
