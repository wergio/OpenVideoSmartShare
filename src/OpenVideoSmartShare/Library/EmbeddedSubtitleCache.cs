using System.Collections.Concurrent;

namespace OpenVideoSmartShare.Library;

/// <summary>
/// Text subtitle tracks extracted from videos when a TV first needs them (a full track takes
/// one small read per line), kept for the next requests of the same playback.
/// </summary>
internal sealed class EmbeddedSubtitleCache
{
    private const int MaxEntries = 32;

    private readonly ConcurrentDictionary<(string Path, DateTime Modified, int Track), Lazy<Task<string?>>> _texts = new();

    /// <summary>The track as an SRT document, null when it cannot be read; starts the extraction on the first call.</summary>
    public Task<string?> GetAsync(VideoItem item, int track)
    {
        if (_texts.Count >= MaxEntries)
        {
            _texts.Clear();
        }

        return _texts.GetOrAdd((item.FullPath, item.Modified, track), key => new Lazy<Task<string?>>(
            () => Task.Run(() => ContainerInfoReader.ReadSubtitleText(key.Path, key.Track)))).Value;
    }
}
