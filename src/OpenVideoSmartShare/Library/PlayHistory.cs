using System.Text.Json;
using OpenVideoSmartShare.Infrastructure;

namespace OpenVideoSmartShare.Library;

/// <summary>When each video was last played on a TV, by file path; saved in a JSON file.</summary>
internal sealed class PlayHistory
{
    private readonly string? _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _played = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="file">Where the history is kept; null keeps it in memory only.</param>
    public PlayHistory(string? file)
    {
        _file = file;
        Load();
    }

    /// <summary>Raised on a thread-pool thread after a video was recorded as played.</summary>
    public event EventHandler? Changed;

    /// <summary>Local time the video was last played, null when never.</summary>
    public DateTime? LastPlayed(string path)
    {
        lock (_gate)
        {
            return _played.TryGetValue(path, out var utc) ? utc.ToLocalTime() : null;
        }
    }

    /// <summary>
    /// Records that playback of <paramref name="path"/> started at <paramref name="startedUtc"/>.
    /// A start within <paramref name="session"/> of the recorded one belongs to the same viewing
    /// (a seek or a resume opens a new stream) and keeps the earlier time.
    /// </summary>
    public void Record(string path, DateTime startedUtc, TimeSpan session)
    {
        lock (_gate)
        {
            if (_played.TryGetValue(path, out var previous) && previous <= startedUtc && startedUtc - previous < session)
            {
                return;
            }

            _played[path] = startedUtc;
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        if (_file == null || !File.Exists(_file))
        {
            return;
        }

        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(_file));
            foreach (var (path, when) in saved ?? [])
            {
                _played[path] = DateTime.SpecifyKind(when, DateTimeKind.Utc);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn("Unable to read the play history", ex);
        }
    }

    private void Save()
    {
        if (_file == null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_played));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Unable to save the play history", ex);
        }
    }
}
