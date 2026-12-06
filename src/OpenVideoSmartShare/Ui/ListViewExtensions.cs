namespace OpenVideoSmartShare.Ui;

internal static class ListViewExtensions
{
    /// <summary>
    /// The right-most column on screen, by display order, among those that are shown: hidden
    /// columns have no width.
    /// </summary>
    public static ColumnHeader? LastShownColumn(this ListView list) =>
        list.Columns.Cast<ColumnHeader>().Where(c => c.Width > 0).MaxBy(c => c.DisplayIndex);

    /// <summary>Stretches the last column over the remaining width so no horizontal scrollbar appears.</summary>
    public static void FillLastColumn(this ListView list, int minimumLogicalWidth = 80)
    {
        if (list.Columns.Count == 0 || !list.IsHandleCreated || list.LastShownColumn() is not { } last)
        {
            return;
        }

        var others = list.Columns.Cast<ColumnHeader>().Where(c => c != last).Sum(c => c.Width);
        var remaining = list.ClientSize.Width - others;
        var minimum = list.LogicalToDeviceUnits(minimumLogicalWidth);
        var width = Math.Max(minimum, remaining);
        if (last.Width != width)
        {
            last.Width = width;
        }
    }

    /// <summary>Keeps the last column filling the list while it or its columns are resized.</summary>
    public static void KeepLastColumnFilled(this ListView list)
    {
        list.Resize += (_, _) => list.FillLastColumn();
        list.ColumnWidthChanged += (_, e) =>
        {
            if (list.Columns[e.ColumnIndex] != list.LastShownColumn())
            {
                list.FillLastColumn();
            }
        };
        list.HandleCreated += (_, _) => list.FillLastColumn();
    }
}
