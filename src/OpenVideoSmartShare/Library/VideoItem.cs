using System.Security.Cryptography;
using System.Text;

namespace OpenVideoSmartShare.Library;

/// <summary>A shared video file.</summary>
internal sealed class VideoItem
{
    public required string Id { get; init; }

    public required string FullPath { get; init; }

    /// <summary>Id of the folder container holding the file.</summary>
    public required string ParentId { get; init; }

    public required string MimeType { get; init; }

    public required long Size { get; init; }

    public required DateTime Modified { get; init; }

    /// <summary>Subtitle files next to the video, best match first.</summary>
    public IReadOnlyList<string> ExternalSubtitles { get; init; } = [];

    /// <summary>The external subtitle advertised to TVs.</summary>
    public string? SubtitlePath => ExternalSubtitles.Count > 0 ? ExternalSubtitles[0] : null;

    /// <summary>Filled in asynchronously after the scan; replaced atomically.</summary>
    public MediaDetails? Details { get; set; }

    /// <summary>Formats (SRT, ASS...) of the external subtitle files.</summary>
    public IEnumerable<string> ExternalSubtitleFormats =>
        ExternalSubtitles.Select(p => Path.GetExtension(p).TrimStart('.').ToUpperInvariant());

    /// <summary>Formats of the subtitle tracks inside the file; empty until the details are read.</summary>
    public IEnumerable<string> EmbeddedSubtitleFormats => EmbeddedSubtitles.Select(s => s.Format);

    /// <summary>Subtitle tracks inside the file; empty until the details are read.</summary>
    public IReadOnlyList<SubtitleTrack> EmbeddedSubtitles => Details?.EmbeddedSubtitles ?? [];

    /// <summary>External subtitle files (language and forced flag from their names), then the embedded tracks.</summary>
    public IEnumerable<SubtitleTrack> AllSubtitles =>
        ExternalSubtitles.Select(p => ContainerInfoReader.ExternalSubtitle(p, FullPath)).Concat(EmbeddedSubtitles);

    public int SubtitleCount => ExternalSubtitles.Count + EmbeddedSubtitles.Count;

    /// <summary>
    /// The subtitle sent to TVs, which show it when playback starts. With <paramref name="foreignAudio"/>,
    /// when no audio track is in <paramref name="language"/> (ISO 639-2), full subtitles (not forced)
    /// in that language, else in English. Then, with <paramref name="preferForced"/>, a forced
    /// subtitle in that language, else English, else any language. Subtitles are files next to the
    /// video or text tracks inside it (sent as SRT). Then the best external file. Otherwise, with
    /// <paramref name="hideEmbedded"/>, a blank subtitle when the video has subtitle tracks: TVs
    /// remember that subtitles were on and turn on an embedded track by themselves, but pick the
    /// external one instead, so playback starts without any.
    /// </summary>
    public PlaySubtitle? SubtitleFor(string? language, bool preferForced = true, bool hideEmbedded = true, bool foreignAudio = true)
    {
        if (foreignAudio && LacksAudio(language) && (FullSubtitle(language) ?? FullSubtitle("eng")) is { } full)
        {
            return full;
        }

        if (preferForced && ForcedSubtitle(language) is { } forced)
        {
            return forced;
        }

        if (SubtitlePath is { } path)
        {
            return new PlaySubtitle(ExtensionOf(path), path, null);
        }

        return hideEmbedded && EmbeddedSubtitles.Count > 0 ? new PlaySubtitle("srt", null, BlankSrt) : null;
    }

    /// <summary>One cue holding a no-break space, shown for a millisecond: a valid SRT that displays nothing.</summary>
    internal const string BlankSrt = "1\n00:00:00,000 --> 00:00:00,001\n\u00A0\n\n";

    /// <summary>True when the audio tracks are known, at least one has a language and none is in <paramref name="language"/>.</summary>
    private bool LacksAudio(string? language) =>
        language != null
        && AudioTracks.Any(a => a.Language != null)
        && !AudioTracks.Any(a => ContainerInfoReader.SameLanguage(a.Language, language));

    /// <summary>
    /// Full subtitles in <paramref name="language"/>: a file next to the video, else a text track
    /// inside it; never forced or commentary ones, and hearing-impaired ones only when nothing else.
    /// </summary>
    private PlaySubtitle? FullSubtitle(string language)
    {
        var file = ExternalSubtitles
            .Select(path => (Track: ContainerInfoReader.ExternalSubtitle(path, FullPath), Path: path))
            .Where(s => IsFull(s.Track, language))
            .OrderBy(s => HearingImpairedName.IsMatch(Path.GetFileName(s.Path)))
            .Select(s => s.Path)
            .FirstOrDefault();
        if (file != null)
        {
            return new PlaySubtitle(ExtensionOf(file), file, null);
        }

        var track = EmbeddedSubtitles
            .Select((Track, Index) => (Track, Index))
            .Where(s => IsFull(s.Track, language) && ContainerInfoReader.IsTextFormat(s.Track.Format))
            .OrderBy(s => IsHearingImpaired(s.Track))
            .Select(s => (int?)s.Index)
            .FirstOrDefault();
        return track is { } index ? new PlaySubtitle("srt", null, null, index) : null;
    }

    private static bool IsFull(SubtitleTrack track, string language) =>
        !track.IsForced
        && ContainerInfoReader.SameLanguage(track.Language, language)
        && !(track.Name != null && CommentaryName.IsMatch(track.Name));

    private static bool IsHearingImpaired(SubtitleTrack track) => track.Name != null && HearingImpairedName.IsMatch(track.Name);

    private static readonly System.Text.RegularExpressions.Regex CommentaryName = new(
        @"comment|coment|kommentar", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex HearingImpairedName = new(
        @"\b(sdh|cc|hi)\b|non udenti", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private PlaySubtitle? ForcedSubtitle(string? language)
    {
        var forced = ExternalSubtitles
            .Select(path => (Track: ContainerInfoReader.ExternalSubtitle(path, FullPath), Path: (string?)path))
            .Where(s => s.Track.IsForced)
            .Concat(EmbeddedSubtitles.Where(t => t.IsForced && t.Text != null).Select(t => (Track: t, Path: (string?)null)))
            .ToList();
        var chosen = forced.FirstOrDefault(s => ContainerInfoReader.SameLanguage(s.Track.Language, language));
        if (chosen.Track == null)
        {
            chosen = forced.FirstOrDefault(s => ContainerInfoReader.SameLanguage(s.Track.Language, "eng"));
        }

        if (chosen.Track == null && forced.Count > 0)
        {
            chosen = forced[0];
        }

        return chosen.Path != null ? new PlaySubtitle(ExtensionOf(chosen.Path), chosen.Path, null)
            : chosen.Track?.Text != null ? new PlaySubtitle("srt", null, chosen.Track.Text)
            : null;
    }
    private static string ExtensionOf(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    /// <summary>Audio tracks inside the file; empty until the details are read.</summary>
    public IReadOnlyList<AudioTrack> AudioTracks => Details?.AudioTracks ?? [];

    public string FileName => Path.GetFileName(FullPath);

    public string Title => Path.GetFileNameWithoutExtension(FullPath);

    public string Extension => Path.GetExtension(FullPath).TrimStart('.').ToLowerInvariant();

    public string FolderPath => Path.GetDirectoryName(FullPath) ?? "";

    /// <summary>Stable identifier derived from a path ("v" for files, "d" for folders).</summary>
    public static string MakeId(char prefix, string path)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        return prefix + Convert.ToHexString(bytes, 0, 10).ToLowerInvariant();
    }
}

/// <summary>
/// A subtitle to send to a TV: a file (<see cref="Path"/>), a document extracted from the video
/// (<see cref="Text"/>) or a text track of the video to extract when the TV asks for it (<see cref="Track"/>).
/// </summary>
/// <param name="Extension">Lower-case format extension (srt, smi...), which decides the MIME type.</param>
/// <param name="Track">Index of the track in <see cref="VideoItem.EmbeddedSubtitles"/>.</param>
internal sealed record PlaySubtitle(string Extension, string? Path, string? Text, int? Track = null);
