using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using OpenVideoSmartShare.Library;

namespace OpenVideoSmartShare.Tests;

public class ForcedSubtitleTests
{
    [Fact]
    public void ExtractsForcedTextTracksThroughTheCues()
    {
        var info = Ebml(0x1549A966, Ebml(0x2AD7B1, Uint(1_000_000)));
        var tracks = Ebml(0x1654AE6B,
            Ebml(0xAE, Ebml(0xD7, Uint(1)), Ebml(0x83, Uint(1)), Ebml(0x86, Ascii("V_MPEG4/ISO/AVC"))),
            // Forced by name only, as in many real files.
            Ebml(0xAE, Ebml(0xD7, Uint(2)), Ebml(0x83, Uint(0x11)), Ebml(0x86, Ascii("S_TEXT/UTF8")), Ebml(0x22B59C, Ascii("ita")),
                Ebml(0x536E, Encoding.UTF8.GetBytes("Sub Italian Forced"))),
            // Forced flag, ASS, zlib-compressed blocks.
            Ebml(0xAE, Ebml(0xD7, Uint(3)), Ebml(0x83, Uint(0x11)), Ebml(0x86, Ascii("S_TEXT/ASS")), Ebml(0x55AA, Uint(1)),
                Ebml(0x6D80, Ebml(0x6240, Ebml(0x5034, Ebml(0x4254, Uint(0)))))),
            // Not forced: never extracted.
            Ebml(0xAE, Ebml(0xD7, Uint(4)), Ebml(0x83, Uint(0x11)), Ebml(0x86, Ascii("S_TEXT/UTF8")), Ebml(0x22B59C, Ascii("ita"))));

        var timestamp = Ebml(0xE7, Uint(0));
        var srtBlock = Ebml(0xA0, Ebml(0xA1, Block(2, Encoding.UTF8.GetBytes("Perché no?"))), Ebml(0x9B, Uint(1500)));
        var assBlock = Ebml(0xA0, Ebml(0xA1, Block(3, Zlib("0,0,Default,,0,0,0,,{\\i1}Hello\\Nthere{\\i0}"))), Ebml(0x9B, Uint(2000)));
        var plainBlock = Ebml(0xA0, Ebml(0xA1, Block(4, Encoding.UTF8.GetBytes("Full"))), Ebml(0x9B, Uint(1000)));
        var cluster = Ebml(0x1F43B675, timestamp, srtBlock, assBlock, plainBlock);

        // Cues hold fixed-size numbers, so their length does not depend on the cluster position.
        byte[] Cues(long clusterPosition) => Ebml(0x1C53BB6B,
            Ebml(0xBB, Ebml(0xB3, Fixed(1500)), Ebml(0xB7, Ebml(0xF7, Fixed(2)), Ebml(0xF1, Fixed(clusterPosition)), Ebml(0xF0, Fixed(timestamp.Length)))),
            Ebml(0xBB, Ebml(0xB3, Fixed(4000)), Ebml(0xB7, Ebml(0xF7, Fixed(3)), Ebml(0xF1, Fixed(clusterPosition)), Ebml(0xF0, Fixed(timestamp.Length + srtBlock.Length)))),
            Ebml(0xBB, Ebml(0xB3, Fixed(6000)), Ebml(0xB7, Ebml(0xF7, Fixed(4)), Ebml(0xF1, Fixed(clusterPosition)), Ebml(0xF0, Fixed(timestamp.Length + srtBlock.Length + assBlock.Length)))));
        var clusterPosition = info.Length + tracks.Length + Cues(0).Length;
        var segment = Ebml(0x18538067, info, tracks, Cues(clusterPosition), cluster);
        var file = Concat(Ebml(0x1A45DFA3, Ebml(0x4282, Ascii("matroska"))), segment);

        var subtitles = ContainerInfoReader.Read(new MemoryStream(file)).SubtitleTracks;

        Assert.Equal("1\n00:00:01,500 --> 00:00:03,000\nPerché no?\n\n", subtitles[0].Text);
        Assert.True(subtitles[0].IsForced);
        Assert.False(subtitles[0].Forced);
        Assert.Equal("1\n00:00:04,000 --> 00:00:06,000\nHello\nthere\n\n", subtitles[1].Text);
        Assert.Null(subtitles[2].Text);
        Assert.False(subtitles[2].IsForced);

        // Full tracks are extracted only on request, when a TV plays the video.
        Assert.Equal("1\n00:00:06,000 --> 00:00:07,000\nFull\n\n", ContainerInfoReader.ReadSubtitleText(new MemoryStream(file), 2));
        Assert.Null(ContainerInfoReader.ReadSubtitleText(new MemoryStream(file), 9));
    }

    [Fact]
    public void PicksFullSubtitlesWhenNoAudioIsInTheSettingsLanguage()
    {
        var item = Video([]);
        item.Details = new MediaDetails(null, 0, 0, 0)
        {
            AudioTracks = [new AudioTrack("AAC", "eng", 2), new AudioTrack("AAC", null, 2)],
            EmbeddedSubtitles =
            [
                new SubtitleTrack("SRT", "ita", Name: "Forzati") { Text = "forced" },
                new SubtitleTrack("SRT", "ita", Name: "Sub Italian Commentary"),
                new SubtitleTrack("PGS", "ita", Name: "Full"),
                new SubtitleTrack("SRT", "eng", Name: "English SDH"),
                new SubtitleTrack("ASS", "eng"),
                new SubtitleTrack("SRT", "spa"),
            ],
        };

        // No Italian full text track (commentary and PGS do not count): English, not hearing-impaired.
        Assert.Equal(new PlaySubtitle("srt", null, null, 4), item.SubtitleFor("ita"));
        Assert.Equal(new PlaySubtitle("srt", null, null, 5), item.SubtitleFor("spa"));

        // An Italian file next to the video wins; a forced one never counts.
        var withFiles = Video([@"C:\v\Movie.ita.forced.srt", @"C:\v\Movie.ita.srt"]);
        withFiles.Details = item.Details;
        Assert.Equal(new PlaySubtitle("srt", @"C:\v\Movie.ita.srt", null), withFiles.SubtitleFor("ita"));

        // Setting off: the forced subtitle, as before.
        Assert.Equal("forced", item.SubtitleFor("ita", foreignAudio: false)!.Text);

        // Only English full subtitles are hearing-impaired ones: still better than none.
        var sdhOnly = Video([]);
        sdhOnly.Details = item.Details with { EmbeddedSubtitles = [item.Details.EmbeddedSubtitles[3]] };
        Assert.Equal(new PlaySubtitle("srt", null, null, 0), sdhOnly.SubtitleFor("ita"));

        // No full subtitles in Italian or English: the forced ones, then the blank one.
        var none = Video([]);
        none.Details = item.Details with { EmbeddedSubtitles = [item.Details.EmbeddedSubtitles[0], item.Details.EmbeddedSubtitles[5]] };
        Assert.Equal("forced", none.SubtitleFor("ita")!.Text);
        Assert.Equal(VideoItem.BlankSrt, none.SubtitleFor("ita", preferForced: false)!.Text);
    }

    [Fact]
    public void KeepsTheUsualChoiceWhenTheAudioIsInTheSettingsLanguageOrUnknown()
    {
        var subtitles = new SubtitleTrack[] { new("SRT", "ita") };
        var italian = Video([]);
        italian.Details = new MediaDetails(null, 0, 0, 0) { AudioTracks = [new AudioTrack("AC3", "ita", 6), new AudioTrack("AAC", "eng", 2)], EmbeddedSubtitles = subtitles };
        var unknown = Video([]);
        unknown.Details = new MediaDetails(null, 0, 0, 0) { AudioTracks = [new AudioTrack("AAC", null, 2)], EmbeddedSubtitles = subtitles };
        var notRead = Video([]);
        notRead.Details = new MediaDetails(null, 0, 0, 0) { EmbeddedSubtitles = subtitles };

        Assert.Equal(VideoItem.BlankSrt, italian.SubtitleFor("ita")!.Text);
        Assert.Equal(VideoItem.BlankSrt, unknown.SubtitleFor("ita")!.Text);
        Assert.Equal(VideoItem.BlankSrt, notRead.SubtitleFor("ita")!.Text);
        Assert.Equal(VideoItem.BlankSrt, italian.SubtitleFor(null)!.Text);
    }

    [Fact]
    public void PicksForcedSubtitlesBySettingsLanguageThenEnglishThenAny()
    {
        var item = Video([]);
        item.Details = new MediaDetails(null, 0, 0, 0)
        {
            EmbeddedSubtitles =
            [
                new SubtitleTrack("SRT", "ita", Name: "Full") { Text = "full" },
                new SubtitleTrack("PGS", "ita", Name: "Forced"),
                new SubtitleTrack("SRT", "fra", Forced: true) { Text = "fra" },
                new SubtitleTrack("SRT", "eng", Name: "English Forced") { Text = "eng" },
                new SubtitleTrack("SRT", "ger", Forced: true) { Text = "ger" },
            ],
        };

        Assert.Equal("eng", item.SubtitleFor("ita")!.Text);
        Assert.Equal("fra", item.SubtitleFor("fra")!.Text);
        Assert.Equal("ger", item.SubtitleFor("deu")!.Text);
        Assert.Equal(new PlaySubtitle("srt", null, "eng"), item.SubtitleFor(null));

        var withFiles = Video([@"C:\v\Movie.srt", @"C:\v\Movie.ita.forced.srt"]);
        withFiles.Details = item.Details;
        Assert.Equal(new PlaySubtitle("srt", @"C:\v\Movie.ita.forced.srt", null), withFiles.SubtitleFor("ita"));
        Assert.Equal("fra", withFiles.SubtitleFor("fra")!.Text);

        // Setting off: the best external file, forced or not, as before the setting existed.
        Assert.Equal(new PlaySubtitle("srt", @"C:\v\Movie.srt", null), withFiles.SubtitleFor("ita", preferForced: false));
        Assert.Equal(new PlaySubtitle("srt", null, VideoItem.BlankSrt), item.SubtitleFor("ita", preferForced: false));

        // No forced subtitle: the best external file, as before.
        var plain = Video([@"C:\v\Movie.smi"]);
        Assert.Equal(new PlaySubtitle("smi", @"C:\v\Movie.smi", null), plain.SubtitleFor("ita"));
        Assert.Null(Video([]).SubtitleFor("ita"));
    }

    [Fact]
    public void SendsABlankSubtitleSoTvsDoNotTurnOnEmbeddedTracks()
    {
        var item = Video([]);
        item.Details = new MediaDetails(null, 0, 0, 0)
        {
            EmbeddedSubtitles = [new SubtitleTrack("SRT", "ita", Name: "Full") { Text = "full" }],
        };

        Assert.Equal(new PlaySubtitle("srt", null, VideoItem.BlankSrt), item.SubtitleFor("ita"));
        Assert.Null(item.SubtitleFor("ita", hideEmbedded: false));

        // An external file is advertised instead of the blank one; videos without tracks get nothing.
        var withFile = Video([@"C:\v\Movie.srt"]);
        withFile.Details = item.Details;
        Assert.Equal(new PlaySubtitle("srt", @"C:\v\Movie.srt", null), withFile.SubtitleFor("ita"));
        Assert.Null(Video([]).SubtitleFor("ita", hideEmbedded: true));
    }

    [Theory]
    [InlineData("Sub Italian Forced", true)]
    [InlineData("Forzati", true)]
    [InlineData("forcés", true)]
    [InlineData("Full", false)]
    [InlineData("Enforcedment", false)]
    public void RecognizesForcedNames(string name, bool forced)
    {
        Assert.Equal(forced, new SubtitleTrack("SRT", "ita", Name: name).IsForced);
    }

    private static VideoItem Video(string[] externalSubtitles) => new()
    {
        Id = "v1",
        FullPath = @"C:\v\Movie.mkv",
        ParentId = "0",
        MimeType = "video/x-mkv",
        Size = 1,
        Modified = DateTime.Now,
        ExternalSubtitles = externalSubtitles,
    };

    /// <summary>Block payload: track number (1-byte EBML integer), relative timestamp 0, no flags.</summary>
    private static byte[] Block(int track, byte[] data) => Concat([(byte)(0x80 | track), 0, 0, 0], data);

    private static byte[] Zlib(string text)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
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

    private static byte[] Fixed(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
