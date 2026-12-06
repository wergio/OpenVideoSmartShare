using OpenVideoSmartShare.Library;
using OpenVideoSmartShare.Ui;

namespace OpenVideoSmartShare.Tests;

public class PlayHistoryTests
{
    private static readonly DateTime Start = new(2026, 12, 6, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void KeepsTheStartOfAViewingAndSavesIt()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var history = new PlayHistory(file);
            var changes = 0;
            history.Changed += (_, _) => changes++;
            Assert.Null(history.LastPlayed(@"C:\v\Movie.mkv"));

            history.Record(@"C:\v\Movie.mkv", Start, TimeSpan.FromHours(3));
            // A seek half an hour later opens a new stream: same viewing.
            history.Record(@"C:\v\Movie.mkv", Start.AddMinutes(30), TimeSpan.FromHours(3));
            Assert.Equal(Start.ToLocalTime(), history.LastPlayed(@"c:\V\movie.MKV"));
            Assert.Equal(1, changes);

            // The next day is a new viewing.
            history.Record(@"C:\v\Movie.mkv", Start.AddDays(1), TimeSpan.FromHours(3));
            Assert.Equal(2, changes);

            var reloaded = new PlayHistory(file);
            Assert.Equal(Start.AddDays(1).ToLocalTime(), reloaded.LastPlayed(@"C:\v\Movie.mkv"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void BitrateComesFromSizeAndDuration()
    {
        var item = new VideoItem
        {
            Id = "v1",
            FullPath = @"C:\v\Movie.mkv",
            ParentId = "0",
            MimeType = "video/x-mkv",
            Size = 1_000_000_000,
            Modified = DateTime.Now,
        };
        Assert.Equal(0, VideoListView.Bitrate(item));

        item.Details = new MediaDetails(null, 0, 0, 5_000_000);
        Assert.Equal(5_000_000, VideoListView.Bitrate(item));

        item.Details = new MediaDetails(TimeSpan.FromSeconds(1000), 0, 0, 5_000_000);
        Assert.Equal(8_000_000, VideoListView.Bitrate(item));
    }
}
