using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Shalala;

public partial class MainWindow
{
    private const string UnknownArtist = "Без исполнителя";
    private Page collectionSource = Page.Albums;

    private sealed record LibraryGroup(string Name, string? Artist, List<Song> Songs)
    {
        public string Title => Artist == null ? Name : $"{Name} · {Artist}";
    }

    private static string ArtistName(Song song) => song.Artist?.Trim() ?? "";

    private static string DisplayArtist(string artist) => artist.Length == 0 ? UnknownArtist : artist;

    private IEnumerable<LibraryGroup> ArtistGroups() =>
        library.GroupBy(ArtistName, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(group => group.Key.Length == 0)
            .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new LibraryGroup(DisplayArtist(group.Key), null, group.ToList()));

    private IEnumerable<LibraryGroup> AlbumGroups() =>
        library.Where(song => !string.IsNullOrWhiteSpace(song.Album))
            .GroupBy(song => song.Album!.Trim(), StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(album => album.Key, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(album => album.GroupBy(song => string.IsNullOrWhiteSpace(song.AlbumArtist) ? ArtistName(song) : song.AlbumArtist.Trim(), StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(group => new LibraryGroup(album.Key, DisplayArtist(group.Key), group.ToList())));

    private void OpenCollection(LibraryGroup group, Page source)
    {
        collectionTitle = group.Title;
        collection = group.Songs;
        collectionSource = source;
        Navigate(Page.Collection);
    }

    private void RenderLibraryGroups(IEnumerable<LibraryGroup> groups, string empty)
    {
        var source = page;
        foreach (var group in groups)
        {
            var button = new Button
            {
                Style = (Style)FindResource("Nav"),
                Content = Label(group.Title, 15),
                ToolTip = group.Title
            };
            button.Click += (_, _) => OpenCollection(group, source);
            TrackRows.Children.Add(button);
        }
        if (TrackRows.Children.Count == 0)
            TrackRows.Children.Add(Label(empty, 15, (Brush)FindResource("Muted")));
    }
}
