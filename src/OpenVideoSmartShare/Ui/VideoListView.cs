using OpenVideoSmartShare.Library;
using OpenVideoSmartShare.Localization;

namespace OpenVideoSmartShare.Ui;

/// <summary>Columns of the video list, in display order.</summary>
internal enum VideoColumn
{
    Title,
    Duration,
    Subtitles,
    Size,
    Resolution,
    Date,
    Folder,
}

/// <summary>
/// Flicker-free details list of <see cref="VideoItem"/> rows with column sorting. Columns can be
/// dragged to another position, and hidden or shown from the header's right-click menu (all but
/// the title). A hidden column keeps its place with no width, so that rows keep one cell per column.
/// </summary>
internal sealed class VideoListView : ListView
{
    private const int WmContextMenu = 0x007B;
    private const int LvmGetHeader = 0x101F;

    private readonly Dictionary<string, ListViewItem> _rows = new(StringComparer.Ordinal);
    // Hidden columns, with the width they get back when shown again.
    private readonly Dictionary<VideoColumn, int> _hiddenWidths = [];

    public VideoListView()
    {
        View = View.Details;
        FullRowSelect = true;
        MultiSelect = false;
        HideSelection = false;
        DoubleBuffered = true;
        ShowItemToolTips = true;
        AllowColumnReorder = true;
        foreach (var _ in Enum.GetValues<VideoColumn>())
        {
            Columns.Add("");
        }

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
    }

    /// <summary>Right-click menu of the column headers: a check box per column.</summary>
    public ContextMenuStrip HeaderMenu { get; } = new();

    /// <summary>Width of a column that has none to go back to, for the current DPI and text size.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<VideoColumn, int> DefaultColumnWidth { get; set; } = _ => 100;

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

        if (order != null && order.Length == Columns.Count && order.Order().SequenceEqual(Enumerable.Range(0, Columns.Count)))
        {
            // Setting a display index shifts the others: place the columns from the left.
            foreach (var i in Enumerable.Range(0, Columns.Count).OrderBy(i => order[i]))
            {
                Columns[i].DisplayIndex = order[i];
            }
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
        }

        base.Dispose(disposing);
    }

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
            }

            if (SortColumn is VideoColumn.Duration or VideoColumn.Resolution)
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
        ListViewItemSorter = new RowComparer(SortColumn, SortDescending);
        Sort();
    }

    private ListViewItem CreateRow(VideoItem item)
    {
        var row = new ListViewItem(item.Title) { Tag = item, ToolTipText = item.FullPath };
        row.SubItems.Add(FormatDuration(item.Details?.Duration));
        row.SubItems.Add(SubtitleText(item));
        row.SubItems.Add(FormatSize(item.Size));
        row.SubItems.Add(ResolutionText(item));
        row.SubItems.Add(item.Modified.ToString("d", L.Culture));
        row.SubItems.Add(item.FolderPath);
        _rows[item.Id] = row;
        return row;
    }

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

    internal static string ResolutionText(VideoItem item) =>
        ResolutionLabel.Format(item.Details?.Width ?? 0, item.Details?.Height ?? 0);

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

    private sealed class RowComparer(VideoColumn column, bool descending) : System.Collections.IComparer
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
