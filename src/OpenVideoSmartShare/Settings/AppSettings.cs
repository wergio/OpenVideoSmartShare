namespace OpenVideoSmartShare.Settings;

/// <summary>A folder whose videos are shared on the network.</summary>
internal sealed class SharedFolder
{
    public string Path { get; set; } = "";

    public bool IncludeSubfolders { get; set; } = true;
}

/// <summary>Access rule for a network device, keyed by MAC address (or "ip:" + address when unknown).</summary>
internal sealed class DeviceRule
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string? MacAddress { get; set; }

    public string? LastIp { get; set; }

    public bool Allowed { get; set; } = true;

    public DateTime LastSeen { get; set; }

    /// <summary>UDN of the TV (MediaRenderer) on this device, so that it can be listed while offline.</summary>
    public string? RendererUdn { get; set; }

    public DeviceRule Clone() => (DeviceRule)MemberwiseClone();
}

/// <summary>Persisted user settings.</summary>
internal sealed class AppSettings
{
    public int Version { get; set; } = 1;

    /// <summary>Friendly name shown on TVs.</summary>
    public string ServerName { get; set; } = "";

    /// <summary>Stable UPnP device UUID, generated on first run.</summary>
    public Guid ServerUuid { get; set; }

    /// <summary>Preferred HTTP port; the next free one is used when it is busy.</summary>
    public int HttpPort { get; set; } = 52100;

    public List<SharedFolder> SharedFolders { get; set; } = [];

    /// <summary>UDN of the renderer used by double click.</summary>
    public string? DefaultRendererUdn { get; set; }

    /// <summary>Last known friendly name of the default renderer, shown while it is offline.</summary>
    public string? DefaultRendererName { get; set; }

    /// <summary>UDN of the renderer last selected in the main window.</summary>
    public string? SelectedRendererUdn { get; set; }

    /// <summary>UI language code, or "auto" for the Windows language.</summary>
    public string Language { get; set; } = "auto";

    public bool StartWithWindows { get; set; } = true;

    /// <summary>
    /// Send TVs a forced subtitle when the video has one (settings language, then English, then
    /// any), so that playback starts with it; otherwise the external subtitle file, if any.
    /// </summary>
    public bool PreferForcedSubtitles { get; set; } = true;

    /// <summary>
    /// When no subtitle is sent, send a blank one to videos with embedded tracks: TVs that
    /// remember subtitles were on would otherwise turn on an embedded track by themselves.
    /// </summary>
    public bool HideEmbeddedSubtitles { get; set; } = true;

    /// <summary>
    /// Videos with no audio track in the settings language start with full (not forced) subtitles
    /// in that language, else in English.
    /// </summary>
    public bool SubtitlesForForeignAudio { get; set; } = true;

    /// <summary>Text size of the main window, in percent of the Windows default (one of <see cref="FontScales"/>).</summary>
    public int FontScale { get; set; } = 100;

    /// <summary>The user answered "No" to the firewall prompt; it is offered again only from Settings.</summary>
    public bool FirewallPromptDeclined { get; set; }

    public List<DeviceRule> Devices { get; set; } = [];

    public WindowLayout Window { get; set; } = new();

    /// <summary>Text sizes offered in Settings, in percent.</summary>
    public static readonly int[] FontScales = [100, 115, 130, 150, 175, 200];

    public static string DefaultServerName() => $"OpenVideoSmartShare {Environment.MachineName}";

    /// <summary>Falls back to 100% for a value that is not offered (e.g. a hand-edited file).</summary>
    public static int NormalizeFontScale(int percent) => FontScales.Contains(percent) ? percent : 100;
}

/// <summary>Main window geometry and list layout.</summary>
internal sealed class WindowLayout
{
    public int Left { get; set; }

    public int Top { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    public bool Maximized { get; set; }

    /// <summary>Per column (VideoColumn order); a hidden column keeps the width it gets back when shown.</summary>
    public int[]? ColumnWidths { get; set; }

    /// <summary>Display position of each column (VideoColumn order).</summary>
    public int[]? ColumnOrder { get; set; }

    /// <summary>Hidden columns (VideoColumn values); the title is never hidden.</summary>
    public int[]? HiddenColumns { get; set; }

    public int SortColumn { get; set; }

    public bool SortDescending { get; set; }
}
