using System.Buffers.Binary;
using System.Text;
using OpenVideoSmartShare.Library;

namespace OpenVideoSmartShare.Tests;

public class ContainerInfoReaderTests
{
    [Fact]
    public void ReadsMatroskaFrameSizeAndSubtitleTracks()
    {
        var tracks = Ebml(0x1654AE6B,
            Ebml(0xAE, Ebml(0x83, Uint(1)), Ebml(0x86, Ascii("V_MPEGH/ISO/HEVC")), Ebml(0x23E383, Uint(41_708_333)),
                Ebml(0xE0, Ebml(0xB0, Uint(3840)), Ebml(0xBA, Uint(1600)), Ebml(0x55B0, Ebml(0x55BA, Uint(16))))),
            Ebml(0xAE, Ebml(0x83, Uint(2)), Ebml(0x86, Ascii("A_EAC3")), Ebml(0x22B59C, Ascii("ita")), Ebml(0xE1, Ebml(0x9F, Uint(6)))),
            Ebml(0xAE, Ebml(0x83, Uint(2)), Ebml(0x86, Ascii("A_AAC/MPEG4/LC")), Ebml(0x22B59C, Ascii("ita")),
                Ebml(0x22B59D, Ascii("en-US")), Ebml(0xE1, Ebml(0x9F, Uint(2)))),
            Ebml(0xAE, Ebml(0x83, Uint(2)), Ebml(0x86, Ascii("A_DTS")), Ebml(0xE1)),
            Ebml(0xAE, Ebml(0x83, Uint(2)), Ebml(0x86, Ascii("A_OPUS")), Ebml(0x22B59C, Ascii("und"))),
            Ebml(0xAE, Ebml(0x83, Uint(0x11)), Ebml(0x86, Ascii("S_TEXT/UTF8")), Ebml(0x22B59C, Ascii("ita")), Ebml(0x55AA, Uint(1))),
            Ebml(0xAE, Ebml(0x83, Uint(0x11)), Ebml(0x86, Ascii("S_HDMV/PGS")), Ebml(0x536E, Encoding.UTF8.GetBytes("SDH"))));
        var file = Concat(Ebml(0x1A45DFA3, Ebml(0x4282, Ascii("matroska"))), Ebml(0x18538067, tracks));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        Assert.Equal(3840, info.Width);
        Assert.Equal(1600, info.Height);
        Assert.Equal(["SRT", "PGS"], info.Subtitles);
        Assert.Equal([new SubtitleTrack("SRT", "ita", Forced: true), new SubtitleTrack("PGS", "eng", Name: "SDH")], info.SubtitleTracks);
        Assert.Equal("HEVC", info.VideoCodec);
        Assert.Equal("HDR10", info.Hdr);
        Assert.Equal(23.976, info.FrameRate);
        // No Language element means English; LanguageBCP47 wins over Language; an empty Audio element means 1 channel.
        Assert.Equal(
            [new AudioTrack("E-AC3", "ita", 6), new AudioTrack("AAC", "eng", 2), new AudioTrack("DTS", "eng", 1), new AudioTrack("OPUS", null, 0)],
            info.Audio);
    }

    [Fact]
    public void ReadsMatroskaDolbyVisionMapping()
    {
        var tracks = Ebml(0x1654AE6B,
            Ebml(0xAE, Ebml(0x83, Uint(1)), Ebml(0x86, Ascii("V_MPEGH/ISO/HEVC")), Ebml(0x41E4, Ebml(0x41E7, Uint(0x64767643))),
                Ebml(0xE0, Ebml(0xB0, Uint(3840)), Ebml(0xBA, Uint(2160)), Ebml(0x55B0, Ebml(0x55BA, Uint(16))))));
        var file = Concat(Ebml(0x1A45DFA3, Ebml(0x4282, Ascii("matroska"))), Ebml(0x18538067, tracks));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        Assert.Equal("DV", info.Hdr);
        Assert.Equal(0, info.FrameRate);
    }

    [Fact]
    public void ReadsMp4VideoCodecHdrAndFrameRate()
    {
        var video = Box("trak", Box("tkhd", TrackHeader(3840, 2160)), Box("mdia", Box("mdhd", MediaHeader("und", timescale: 24000)), Box("hdlr", Handler("vide")),
            Box("minf", Box("stbl", Box("stsd", VideoSampleDescription("hvc1", Box("colr", Ascii("nclx"), [0, 9, 0, 16, 0, 9, 0]))), Box("stts", TimeToSample((1, 500), (240, 1001)))))));
        var subtitle = Box("trak", Box("tkhd", TrackHeader(0, 0)), Box("mdia", Box("mdhd", MediaHeader("ita")), Box("hdlr", Handler("sbtl")),
            Box("minf", Box("stbl", Box("stsd", SampleDescription("tx3g"))))));
        var file = Concat(Box("ftyp", Ascii("isom"), new byte[4]), Box("moov", video, subtitle));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        Assert.Equal("HEVC", info.VideoCodec);
        Assert.Equal("HDR10", info.Hdr);
        Assert.Equal(23.976, info.FrameRate);
        Assert.Equal(3840, info.Width);
        Assert.Equal([new SubtitleTrack("TX3G", "ita")], info.SubtitleTracks);

        var dolby = Box("trak", Box("tkhd", TrackHeader(3840, 2160)), Box("mdia", Box("hdlr", Handler("vide")),
            Box("minf", Box("stbl", Box("stsd", VideoSampleDescription("dvh1"))))));
        var dolbyInfo = ContainerInfoReader.Read(new MemoryStream(Concat(Box("ftyp", Ascii("isom"), new byte[4]), Box("moov", dolby))));
        Assert.Equal("DV", dolbyInfo.Hdr);
        Assert.Equal("HEVC", dolbyInfo.VideoCodec);
    }

    [Theory]
    [InlineData(1001.0 / 24000, 23.976)]
    [InlineData(1.0 / 25, 25)]
    [InlineData(0.041666666, 24)]
    [InlineData(1001.0 / 60000, 59.94)]
    [InlineData(0, 0)]
    public void ComputesFrameRates(double frameSeconds, double expected)
    {
        Assert.Equal(expected, ContainerInfoReader.FrameRateFromDuration(frameSeconds));
    }

    [Theory]
    [InlineData(@"C:\v\Movie.srt", null, false)]
    [InlineData(@"C:\v\Movie.ita.srt", "ita", false)]
    [InlineData(@"C:\v\Movie.it.forced.srt", "ita", true)]
    [InlineData(@"C:\v\Movie.English.SDH.srt", "eng", false)]
    [InlineData(@"C:\v\Movie.italiano.srt", "ita", false)]
    [InlineData(@"C:\v\Movie.ger.srt", "ger", false)]
    [InlineData(@"C:\v\Movie.cd1.srt", null, false)]
    public void ReadsExternalSubtitleTags(string subtitle, string? language, bool forced)
    {
        var track = ContainerInfoReader.ExternalSubtitle(subtitle, @"C:\v\Movie.mkv");
        Assert.Equal(new SubtitleTrack("SRT", language, forced) { External = true }, track);
    }

    [Theory]
    [InlineData("{34363248-0000-0010-8000-00AA00389B71}", "H.264")]
    [InlineData("{44495658-0000-0010-8000-00AA00389B71}", "XVID")]
    [InlineData("{12345678-1234-1234-1234-123456789012}", null)]
    [InlineData("", null)]
    public void NamesMediaFoundationSubtypes(string subtype, string? expected)
    {
        Assert.Equal(expected, MediaInfoReader.SubtypeCodec(subtype));
    }

    [Fact]
    public void ReadsMp4AudioTracks()
    {
        var aac = Box("trak", Box("tkhd", TrackHeader(0, 0)), Box("mdia", Box("mdhd", MediaHeader("ita")), Box("hdlr", Handler("soun")),
            Box("minf", Box("stbl", Box("stsd", AudioSampleDescription("mp4a", 6))))));
        var ac3 = Box("trak", Box("tkhd", TrackHeader(0, 0)), Box("mdia", Box("mdhd", MediaHeader("und")), Box("hdlr", Handler("soun")),
            Box("minf", Box("stbl", Box("stsd", AudioSampleDescription("ac-3", 2))))));
        var file = Concat(Box("ftyp", Ascii("isom"), new byte[4]), Box("moov", aac, ac3));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        // The channel count of an AC-3 entry is always 2 and is not trusted.
        Assert.Equal([new AudioTrack("AAC", "ita", 6), new AudioTrack("AC3", null, 0)], info.Audio);
    }

    [Theory]
    [InlineData("ita", "ita")]
    [InlineData("ENG", "eng")]
    [InlineData("it", "ita")]
    [InlineData("pt-BR", "por")]
    [InlineData("und", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("12x", null)]
    public void NormalizesLanguages(string? code, string? expected)
    {
        Assert.Equal(expected, ContainerInfoReader.NormalizeLanguage(code));
    }

    [Fact]
    public void ReadsMp4FrameSizeAndSubtitleTracks()
    {
        var video = Box("trak", Box("tkhd", TrackHeader(1920, 800)), Box("mdia", Box("hdlr", Handler("vide"))));
        var subtitle = Box("trak", Box("tkhd", TrackHeader(0, 0)), Box("mdia", Box("hdlr", Handler("sbtl")),
            Box("minf", Box("stbl", Box("stsd", SampleDescription("tx3g"))))));
        var file = Concat(Box("ftyp", Ascii("isom"), new byte[4]), Box("moov", video, subtitle));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        Assert.Equal(1920, info.Width);
        Assert.Equal(800, info.Height);
        Assert.Equal(["TX3G"], info.Subtitles);
    }

    [Fact]
    public void ReadsTransportStreamSubtitleStreams()
    {
        var pat = Section(0x00, [0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xF0, 0x00]);
        var pmt = Section(0x02,
        [
            0x00, 0x01, 0xC1, 0x00, 0x00, 0xE1, 0x00, 0xF0, 0x00,
            0x24, 0xE1, 0x00, 0xF0, 0x02, 0xB0, 0x00, // HEVC video, Dolby Vision descriptor
            0x90, 0xE1, 0x01, 0xF0, 0x00,             // PGS
            0x06, 0xE1, 0x02, 0xF0, 0x05, 0x59, 0x03, (byte)'i', (byte)'t', (byte)'a', // DVB subtitles
            0x81, 0xE1, 0x03, 0xF0, 0x06, 0x0A, 0x04, (byte)'i', (byte)'t', (byte)'a', 0x00, // AC-3, Italian
            0x06, 0xE1, 0x04, 0xF0, 0x02, 0x7A, 0x00, // E-AC-3 (DVB descriptor), no language
        ]);
        var file = Concat(Packet(0x0000, pat), Packet(0x1000, pmt), Packet(0x1FFF, []), Packet(0x1FFF, []));

        var info = ContainerInfoReader.Read(new MemoryStream(file));

        Assert.Equal([new SubtitleTrack("PGS", null), new SubtitleTrack("DVB", "ita")], info.SubtitleTracks);
        Assert.Equal("HEVC", info.VideoCodec);
        Assert.Equal("DV", info.Hdr);
        Assert.Equal([new AudioTrack("AC3", "ita", 0), new AudioTrack("E-AC3", null, 0)], info.Audio);
    }

    [Fact]
    public void UnknownContainerGivesEmptyInfo()
    {
        Assert.Same(ContainerInfo.Empty, ContainerInfoReader.Read(new MemoryStream(Encoding.ASCII.GetBytes("RIFF....AVI LIST"))));
    }

    /// <summary>Reads a real video when OVSS_SAMPLE_VIDEO points to one (skipped otherwise).</summary>
    [Fact]
    public void ReadsFrameSizeOfSampleVideo()
    {
        var sample = Environment.GetEnvironmentVariable("OVSS_SAMPLE_VIDEO");
        if (string.IsNullOrEmpty(sample) || !File.Exists(sample))
        {
            return;
        }

        var details = MediaLibrary.ReadDetails(sample);
        Assert.True(details.Width > 0 && details.Height > 0);
        Assert.NotEqual("", ResolutionLabel.Format(details.Width, details.Height));
    }

    [Theory]
    [InlineData(3840, 2160, "2160p")]
    [InlineData(3840, 1600, "2160p")]
    [InlineData(4096, 2160, "2160p")]
    [InlineData(1920, 1080, "1080p")]
    [InlineData(1920, 800, "1080p")]
    [InlineData(1440, 1080, "1080p")]
    [InlineData(2560, 1080, "1080p")]
    [InlineData(2560, 1440, "1440p")]
    [InlineData(1280, 720, "720p")]
    [InlineData(1280, 534, "720p")]
    [InlineData(720, 576, "576p")]
    [InlineData(704, 480, "480p")]
    [InlineData(1000, 562, "1000x562")]
    [InlineData(0, 0, "")]
    public void LabelsStandardResolutions(int width, int height, string expected)
    {
        Assert.Equal(expected, ResolutionLabel.Format(width, height));
    }

    private static byte[] Ebml(uint id, params byte[][] children)
    {
        var payload = Concat(children);
        var idBytes = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
        var header = new byte[idBytes + 8];
        for (var i = 0; i < idBytes; i++)
        {
            header[i] = (byte)(id >> (8 * (idBytes - 1 - i)));
        }

        // 8-byte size: marker 0x01 followed by 7 bytes.
        header[idBytes] = 0x01;
        for (var i = 0; i < 7; i++)
        {
            header[idBytes + 1 + i] = (byte)((long)payload.Length >> (8 * (6 - i)));
        }

        return Concat(header, payload);
    }

    private static byte[] Uint(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes.SkipWhile((b, i) => b == 0 && i < 7).ToArray();
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Box(string type, params byte[][] children)
    {
        var payload = Concat(children);
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(payload.Length + 8));
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        return Concat(header, payload);
    }

    private static byte[] TrackHeader(int width, int height)
    {
        var tkhd = new byte[84]; // version 0
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(76), (uint)width << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(80), (uint)height << 16);
        return tkhd;
    }

    /// <summary>mdhd version 0 with a timescale and a packed ISO 639-2 language.</summary>
    private static byte[] MediaHeader(string language, uint timescale = 1000)
    {
        var mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12), timescale);
        var packed = (ushort)(((language[0] - 0x60) << 10) | ((language[1] - 0x60) << 5) | (language[2] - 0x60));
        BinaryPrimitives.WriteUInt16BigEndian(mdhd.AsSpan(20), packed);
        return mdhd;
    }

    /// <summary>stsd with one AudioSampleEntry (version 0).</summary>
    private static byte[] AudioSampleDescription(string format, int channels)
    {
        var stsd = new byte[8 + 36];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(8), 36);
        Encoding.ASCII.GetBytes(format).CopyTo(stsd, 12);
        BinaryPrimitives.WriteUInt16BigEndian(stsd.AsSpan(8 + 24), (ushort)channels);
        return stsd;
    }

    /// <summary>stsd with one VisualSampleEntry (78 bytes of fields) followed by child boxes.</summary>
    private static byte[] VideoSampleDescription(string format, params byte[][] children)
    {
        var body = Concat(children);
        var entry = new byte[8 + 78];
        BinaryPrimitives.WriteUInt32BigEndian(entry, (uint)(entry.Length + body.Length));
        Encoding.ASCII.GetBytes(format).CopyTo(entry, 4);
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1);
        return Concat(header, entry, body);
    }

    /// <summary>stts: (sample count, sample duration) entries.</summary>
    private static byte[] TimeToSample(params (uint Count, uint Delta)[] entries)
    {
        var stts = new byte[8 + entries.Length * 8];
        BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(4), (uint)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(8 + i * 8), entries[i].Count);
            BinaryPrimitives.WriteUInt32BigEndian(stts.AsSpan(12 + i * 8), entries[i].Delta);
        }

        return stts;
    }

    private static byte[] Handler(string type) => Concat(new byte[8], Ascii(type), new byte[13]);

    private static byte[] SampleDescription(string format)
    {
        var stsd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(8), 16);
        Encoding.ASCII.GetBytes(format).CopyTo(stsd, 12);
        return stsd;
    }

    /// <summary>PSI section: table id, length, body and a (dummy) CRC32.</summary>
    private static byte[] Section(byte tableId, byte[] body)
    {
        var length = body.Length + 4;
        return Concat([tableId, (byte)(0xB0 | (length >> 8)), (byte)length], body, new byte[4]);
    }

    private static byte[] Packet(int pid, byte[] section)
    {
        var packet = Enumerable.Repeat((byte)0xFF, 188).ToArray();
        packet[0] = 0x47;
        packet[1] = (byte)((section.Length > 0 ? 0x40 : 0) | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = 0x10;
        if (section.Length > 0)
        {
            packet[4] = 0x00; // pointer field
            section.CopyTo(packet, 5);
        }

        return packet;
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
