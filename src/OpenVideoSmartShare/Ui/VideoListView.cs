using OpenVideoSmartShare.Library;
using OpenVideoSmartShare.Localization;

namespace OpenVideoSmartShare.Ui;

/// <summary>
/// Columns of the video list. The values index the saved layout arrays: new columns go at the
/// end, and their place on screen comes from <see cref="VideoListView.DefaultOrder"/>.
/// </summary>
internal enum VideoColumn
{
    Title,
    Duration,
    Subtitles,
    Size,
    Resolution,
    Date,
    Folder,
    Audio,
    Format,
    LastPlayed,
}

/// <summary>
/// Flicker-free details list of <see cref="VideoItem"/> rows with column sorting. Columns can be
/// dragged to another position, and hidden or shown from the header's right-click menu (all but
/// the title). A hidden column keeps its place with no width, so that rows keep one cell per column.
/// Resting the mouse on a subtitles cell for a second shows the list of subtitle tracks.
/// </summary>
internal sealed class VideoListView : ListView
{
    private const int WmContextMenu = 0x007B;
    private const int LvmGetHeader = 0x101F;

    /// <summary>Order of the columns on screen until the user moves them.</summary>
    internal static readonly VideoColumn[] DefaultOrder =
    [
        VideoColumn.Title, VideoColumn.Duration, VideoColumn.Audio, VideoColumn.Subtitles,
        VideoColumn.Size, VideoColumn.Resolution, VideoColumn.Format, VideoColumn.Date, VideoColumn.LastPlayed,
        VideoColumn.Folder,
    ];

    private readonly Dictionary<string, ListViewItem> _rows = new(StringComparer.Ordinal);
    // Hidden columns, with the width they get back when shown again.
    private readonly Dictionary<VideoColumn, int> _hiddenWidths = [];
    // Our own tooltip: the list's item tips cannot tell one cell from another.
    private readonly ToolTip _hoverTip = new() { OwnerDraw = true, UseAnimation = false, UseFading = false };
    private readonly System.Windows.Forms.Timer _hoverTimer = new() { Interval = 1000 };
    private (ListViewItem Row, bool OnSubtitles)? _hoverTarget;
    private string? _hoverText;

    public VideoListView()
    {
        View = View.Details;
        FullRowSelect = true;
        MultiSelect = false;
        HideSelection = false;
        DoubleBuffered = true;
        AllowColumnReorder = true;
        foreach (var _ in Enum.GetValues<VideoColumn>())
        {
            Columns.Add("");
        }

        ApplyOrder(DefaultOrder.Select(c => (int)c).ToList());

        ColumnClick += (_, e) => SortBy((VideoColumn)e.Column, toggle: true);
        ColumnWidthChanging += (_, e) =>
        {
            // A hidden column must not be dragged open by its divider.
            if (_hiddenWidths.ContainsKey((VideoColumn)e.ColumnIndex) && e.NewWidth != 0)
            {
                e.Cancel = true;
                e.NewWidth = 0;
            }
        };
        ColumnReordered += (_, _) =>
        {
            // The new order is applied after this event.
            var last = this.LastShownColumn();
            BeginInvoke(() => RefillAfterLastChange(last));
        };
        this.KeepLastColumnFilled();

        _hoverTimer.Tick += (_, _) => ShowHoverTip();
        _hoverTip.Popup += (_, e) =>
        {
            var padding = LogicalToDeviceUnits(4);
            var size = TextRenderer.MeasureText(_hoverText ?? "", Font, Size.Empty, TextFormatFlags.NoPrefix);
            e.ToolTipSize = new Size(size.Width + padding * 2 + 2, size.Height + padding * 2);
        };
        _hoverTip.Draw += (_, e) =>
        {
            var padding = LogicalToDeviceUnits(4);
            e.DrawBackground();
            e.DrawBorder();
            var bounds = Rectangle.Inflate(e.Bounds, -padding, -padding);
            TextRenderer.DrawText(e.Graphics, e.ToolTipText, Font, bounds, SystemColors.InfoText, TextFormatFlags.NoPrefix | TextFormatFlags.Left);
        };
    }

    /// <summary>Right-click menu of the column headers: a check box per column.</summary>
    public ContextMenuStrip HeaderMenu { get; } = new();

    /// <summary>Width of a column that has none to go back to, for the current DPI and text size.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<VideoColumn, int> DefaultColumnWidth { get; set; } = _ => 100;

    /// <summary>When a video was last played (local time), null when never.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<VideoItem, DateTime?> LastPlayed { get; set; } = _ => null;

    public VideoColumn SortColumn { get; private set; } = VideoColumn.Title;

    public bool SortDescending { get; private set; }

    public VideoItem? SelectedVideo => SelectedItems.Count > 0 ? SelectedItems[0].Tag as VideoItem : null;

    public void SetHeaders(Func<VideoColumn, string> header)
    {
        foreach (var column in Enum.GetValues<VideoColumn>())
        {
            Columns[(int)column].Text = header(column);
        }
    }

    public bool IsColumnShown(VideoColumn column) => !_hiddenWidths.ContainsKey(column);

    /// <summary>Width of a column, or the one it gets back when shown if it is hidden.</summary>
    public int ColumnWidth(VideoColumn column) =>
        _hiddenWidths.TryGetValue(column, out var width) ? width : Columns[(int)column].Width;

    /// <summary>Hides or shows a column; the title is always shown.</summary>
    public void SetColumnShown(VideoColumn column, bool shown)
    {
        if (column == VideoColumn.Title || IsColumnShown(column) == shown)
        {
            return;
        }

        var header = Columns[(int)column];
        var last = this.LastShownColumn();
        if (shown)
        {
            var width = _hiddenWidths[column];
            _hiddenWidths.Remove(column);
            header.Width = width > 0 ? width : DefaultColumnWidth(column);
        }
        else
        {
            // The last column is stretched to the list: that width is not its own.
            _hiddenWidths[column] = header == last ? DefaultColumnWidth(column) : header.Width;
            header.Width = 0;
        }

        RefillAfterLastChange(last);
    }

    /// <summary>
    /// Applies saved widths, display order (display position of each column) and hidden columns;
    /// values that do not fit the columns are ignored.
    /// </summary>
    public void RestoreColumns(int[]? widths, int[]? order, int[]? hidden)
    {
        _hiddenWidths.Clear();
        foreach (var column in Enum.GetValues<VideoColumn>())
        {
            var i = (int)column;
            Columns[i].Width = widths != null && i < widths.Length && widths[i] > 20 ? widths[i] : DefaultColumnWidth(column);
        }

        // An order saved before some columns existed is shorter: each newer column goes right after
        // the one it follows in the default order, wherever the user put that one.
        if (order != null && order.Length <= Columns.Count && order.Order().SequenceEqual(Enumerable.Range(0, order.Length)))
        {
            var sequence = Enumerable.Range(0, order.Length).OrderBy(i => order[i]).ToList();
            foreach (var added in DefaultOrder.Where(c => (int)c >= order.Length))
            {
                var at = Array.IndexOf(DefaultOrder, added);
                var after = at > 0 ? sequence.IndexOf((int)DefaultOrder[at - 1]) : -1;
                sequence.Insert(after + 1, (int)added);
            }

            ApplyOrder(sequence);
        }

        foreach (var i in hidden ?? [])
        {
            if (Enum.IsDefined((VideoColumn)i) && (VideoColumn)i != VideoColumn.Title)
            {
                _hiddenWidths[(VideoColumn)i] = Columns[i].Width;
                Columns[i].Width = 0;
            }
        }

        this.FillLastColumn();
    }

    /// <summary>Puts the columns on screen in <paramref name="sequence"/> order (column indices, left to right).</summary>
    private void ApplyOrder(IReadOnlyList<int> sequence)
    {
        // Setting a display index shifts the others: place the columns from the left.
        for (var position = 0; position < sequence.Count; position++)
        {
            Columns[sequence[position]].DisplayIndex = position;
        }
    }

    /// <summary>Multiplies the column widths, hidden ones included, by <paramref name="ratio"/>.</summary>
    public void ScaleColumnWidths(float ratio)
    {
        foreach (var column in _hiddenWidths.Keys.ToList())
        {
            _hiddenWidths[column] = (int)Math.Round(_hiddenWidths[column] * ratio);
        }

        foreach (ColumnHeader header in Columns)
        {
            if (header.Width > 0)
            {
                header.Width = (int)Math.Round(header.Width * ratio);
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        // The header shows its own menu; the rows keep the list's ContextMenuStrip.
        if (m.Msg == WmContextMenu && m.WParam != IntPtr.Zero && m.WParam == SendMessage(Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero))
        {
            var lParam = m.LParam.ToInt64();
            ShowHeaderMenu(new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)));
            return;
        }

        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            HeaderMenu.Dispose();
            _hoverTimer.Dispose();
            _hoverTip.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTest(e.Location);
        (ListViewItem, bool)? target = hit.Item == null
            ? null
            : (hit.Item, hit.SubItem != null && hit.Item.SubItems.IndexOf(hit.SubItem) == (int)VideoColumn.Subtitles);
        if (Nullable.Equals(target, _hoverTarget))
        {
            return;
        }

        HideHoverTip();
        _hoverTarget = target;
        if (target is not var (row, onSubtitles) || row.Tag is not VideoItem item)
        {
            return;
        }

        _hoverText = onSubtitles ? SubtitleDetails(item) : "";
        if (_hoverText.Length > 0)
        {
            _hoverTimer.Start();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        HideHoverTip();
        _hoverTarget = null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        HideHoverTip();
        base.OnMouseDown(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        // The rows move under the mouse: wait for the next move to pick the new one.
        HideHoverTip();
        _hoverTarget = null;
        base.OnMouseWheel(e);
    }

    private void ShowHoverTip()
    {
        _hoverTimer.Stop();
        if (string.IsNullOrEmpty(_hoverText) || !IsHandleCreated)
        {
            return;
        }

        var at = PointToClient(Cursor.Position);
        _hoverTip.Show(_hoverText, this, at.X, at.Y + Cursor.Size.Height * 2 / 3, 30_000);
    }

    private void HideHoverTip()
    {
        _hoverTimer.Stop();
        if (IsHandleCreated)
        {
            _hoverTip.Hide(this);
        }
    }

    /// <summary>One line per subtitle (files first): "ITA SRT (esterno)", "ENG PGS – SDH (forzato)".</summary>
    internal static string SubtitleDetails(VideoItem item) => string.Join("\n", item.AllSubtitles.Select(track =>
    {
        var text = JoinWords(track.Language?.ToUpperInvariant(), track.Format);
        if (!string.IsNullOrEmpty(track.Name))
        {
            text += " – " + track.Name;
        }

        var flags = new[] { track.External ? L.T("subtitle.external") : null, track.Forced ? L.T("subtitle.forced") : null }
            .Where(f => f != null).ToList();
        return flags.Count > 0 ? $"{text} ({string.Join(", ", flags)})" : text;
    }));

    private void ShowHeaderMenu(Point screen)
    {
        HeaderMenu.Items.Clear();
        // In the order they are on screen; the title is always shown, so it is not listed.
        foreach (var header in Columns.Cast<ColumnHeader>().OrderBy(c => c.DisplayIndex))
        {
            var column = (VideoColumn)header.Index;
            if (column != VideoColumn.Title)
            {
                HeaderMenu.Items.Add(new ToolStripMenuItem(header.Text, null, (_, _) => SetColumnShown(column, !IsColumnShown(column)))
                {
                    Checked = IsColumnShown(column),
                });
            }
        }

        HeaderMenu.Show(screen);
    }

    /// <summary>
    /// After a change of the columns on screen: a column that is no longer the last one loses the
    /// width it was stretched to, and the new last column fills the list.
    /// </summary>
    private void RefillAfterLastChange(ColumnHeader? previousLast)
    {
        if (previousLast != null && previousLast != this.LastShownColumn() && previousLast.Width > 0)
        {
            previousLast.Width = DefaultColumnWidth((VideoColumn)previousLast.Index);
        }

        this.FillLastColumn();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Replaces the rows, keeping the selection when the same video is still present.</summary>
    public void SetItems(IEnumerable<VideoItem> items)
    {
        var selectedId = SelectedVideo?.Id;
        HideHoverTip();
        _hoverTarget = null;
        BeginUpdate();
        try
        {
            ListViewItemSorter = null;
            Items.Clear();
            _rows.Clear();
            var rows = items.Select(CreateRow).ToArray();
            Items.AddRange(rows);
            ApplySort();
            if (selectedId != null && _rows.TryGetValue(selectedId, out var row))
            {
                row.Selected = true;
                row.Focused = true;
                row.EnsureVisible();
            }
        }
        finally
        {
            EndUpdate();
        }

        // The vertical scrollbar may have appeared or disappeared.
        this.FillLastColumn();
    }

    /// <summary>Refreshes duration/resolution cells after the metadata reader filled them in.</summary>
    public void RefreshDetails()
    {
        BeginUpdate();
        try
        {
            foreach (var row in _rows.Values)
            {
                var item = (VideoItem)row.Tag!;
                row.SubItems[(int)VideoColumn.Duration].Text = FormatDuration(item.Details?.Duration);
                row.SubItems[(int)VideoColumn.Resolution].Text = ResolutionText(item);
                row.SubItems[(int)VideoColumn.Subtitles].Text = SubtitleText(item);
                row.SubItems[(int)VideoColumn.Audio].Text = AudioText(item);
                row.SubItems[(int)VideoColumn.Format].Text = FormatText(item);
            }

            if (SortColumn is VideoColumn.Duration or VideoColumn.Resolution or VideoColumn.Subtitles or VideoColumn.Audio or VideoColumn.Format)
            {
                ApplySort();
            }
        }
        finally
        {
            EndUpdate();
        }
    }

    /// <summary>Refreshes the last played cells after a video was played.</summary>
    public void RefreshLastPlayed()
    {
        BeginUpdate();
        try
        {
            foreach (var row in _rows.Values)
            {
                row.SubItems[(int)VideoColumn.LastPlayed].Text = FormatTime(LastPlayed((VideoItem)row.Tag!));
            }

            if (SortColumn == VideoColumn.LastPlayed)
            {
                ApplySort();
            }
        }
        finally
        {
            EndUpdate();
        }
    }

    public void SortBy(VideoColumn column, bool toggle, bool? descending = null)
    {
        if (toggle)
        {
            SortDescending = SortColumn == column && !SortDescending;
        }
        else if (descending.HasValue)
        {
            SortDescending = descending.Value;
        }

        SortColumn = column;
        ApplySort();
    }

    private void ApplySort()
    {
        ListViewItemSorter = new RowComparer(SortColumn, SortDescending, LastPlayed);
        Sort();
    }

    private ListViewItem CreateRow(VideoItem item)
    {
        var row = new ListViewItem(item.Title) { Tag = item };
        row.SubItems.Add(FormatDuration(item.Details?.Duration));
        row.SubItems.Add(SubtitleText(item));
        row.SubItems.Add(FormatSize(item.Size));
        row.SubItems.Add(ResolutionText(item));
        row.SubItems.Add(FormatTime(item.Modified));
        row.SubItems.Add(item.FolderPath);
        row.SubItems.Add(AudioText(item));
        row.SubItems.Add(FormatText(item));
        row.SubItems.Add(FormatTime(LastPlayed(item)));
        _rows[item.Id] = row;
        return row;
    }

    /// <summary>One entry per audio track, language first when tagged: "ITA AC3 5.1, ENG AAC 2.0".</summary>
    internal static string AudioText(VideoItem item) => string.Join(", ", item.AudioTracks.Select(track =>
        string.Join(" ", new[] { track.Language?.ToUpperInvariant(), track.Codec, ChannelText(track.Channels) }.Where(s => !string.IsNullOrEmpty(s)))));

    /// <summary>Usual layout names: 6 channels are 5.1, 8 are 7.1.</summary>
    internal static string? ChannelText(int channels) => channels switch
    {
        <= 0 => null,
        6 => "5.1",
        7 => "6.1",
        8 => "7.1",
        <= 5 => $"{channels}.0",
        _ => $"{channels}ch",
    };

    /// <summary>Formats of external files and embedded tracks, with the total count when above one: "SRT (42)".</summary>
    internal static string SubtitleText(VideoItem item)
    {
        var formats = item.ExternalSubtitleFormats.Concat(item.EmbeddedSubtitleFormats).ToList();
        if (formats.Count == 0)
        {
            return "";
        }

        var names = string.Join(", ", formats.Distinct(StringComparer.OrdinalIgnoreCase));
        return formats.Count > 1 ? $"{names} ({formats.Count})" : names;
    }

    /// <summary>Resolution, HDR format and frame rate: "2160p HDR10 23,976 fps".</summary>
    internal static string ResolutionText(VideoItem item)
    {
        var details = item.Details;
        if (details == null)
        {
            return "";
        }

        var fps = details.FrameRate > 0 ? details.FrameRate.ToString("0.###", L.Culture) + " fps" : null;
        return JoinWords(ResolutionLabel.Format(details.Width, details.Height), details.Hdr, fps);
    }

    /// <summary>Container, video codec and overall bitrate: "MKV HEVC 8,5 Mbit/s".</summary>
    internal static string FormatText(VideoItem item) =>
        JoinWords(item.Extension.ToUpperInvariant(), item.Details?.VideoCodec, FormatBitrate(Bitrate(item)));

    /// <summary>Overall bits per second: file size over duration, or what Windows reports.</summary>
    internal static long Bitrate(VideoItem item) => item.Details switch
    {
        { Duration.TotalSeconds: >= 1 } d => (long)(item.Size * 8 / d.Duration.Value.TotalSeconds),
        { } d => d.BitsPerSecond,
        null => 0,
    };

    internal static string? FormatBitrate(long bitsPerSecond) => bitsPerSecond switch
    {
        <= 0 => null,
        < 1_000_000 => (bitsPerSecond / 1000.0).ToString("0", L.Culture) + " kbit/s",
        _ => (bitsPerSecond / 1_000_000.0).ToString(bitsPerSecond < 100_000_000 ? "0.0" : "0", L.Culture) + " Mbit/s",
    };

    /// <summary>Short date and time in the interface language.</summary>
    internal static string FormatTime(DateTime? time) => time?.ToString("g", L.Culture) ?? "";

    private static string JoinWords(params string?[] words) => string.Join(" ", words.Where(w => !string.IsNullOrEmpty(w)));

    internal static string FormatDuration(TimeSpan? duration) =>
        duration is { } d ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : "";

    internal static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : value.ToString(value < 10 ? "0.00" : value < 100 ? "0.0" : "0", L.Culture) + " " + units[unit];
    }

    private sealed class RowComparer(VideoColumn column, bool descending, Func<VideoItem, DateTime?> lastPlayed) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (VideoItem)((ListViewItem)x!).Tag!;
            var b = (VideoItem)((ListViewItem)y!).Tag!;
            var result = column switch
            {
                VideoColumn.Duration => Nullable.Compare(a.Details?.Duration, b.Details?.Duration),
                VideoColumn.Subtitles => a.SubtitleCount.CompareTo(b.SubtitleCount),
                VideoColumn.Size => a.Size.CompareTo(b.Size),
                VideoColumn.Resolution => ((long)(a.Details?.Width ?? 0) * (a.Details?.Height ?? 0))
                    .CompareTo((long)(b.Details?.Width ?? 0) * (b.Details?.Height ?? 0)),
                VideoColumn.Date => a.Modified.CompareTo(b.Modified),
                VideoColumn.Folder => StringComparer.CurrentCultureIgnoreCase.Compare(a.FolderPath, b.FolderPath),
                VideoColumn.Audio => a.AudioTracks.Count != b.AudioTracks.Count
                    ? a.AudioTracks.Count.CompareTo(b.AudioTracks.Count)
                    : StringComparer.CurrentCultureIgnoreCase.Compare(AudioText(a), AudioText(b)),
                VideoColumn.Format => Bitrate(a).CompareTo(Bitrate(b)),
                VideoColumn.LastPlayed => Nullable.Compare(lastPlayed(a), lastPlayed(b)),
                _ => 0,
            };
            if (result == 0)
            {
                result = StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
            }

            return descending ? -result : result;
        }
    }
}
