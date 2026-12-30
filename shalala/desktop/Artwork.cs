using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shalala;

public sealed partial class CloudLibrary
{
    private static readonly SemaphoreSlim imageSlots = new(4);
    private static readonly Dictionary<string, BitmapImage?> covers = new();
    private static readonly HttpClient releaseImages = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(8) };

    internal async Task LoadArtAsync(Border target, string kind, long id, CancellationToken token, Uri? artwork = null)
    {
        if (artwork != null && (artwork.Scheme != "https" || !artwork.IsDefaultPort ||
            artwork.UserInfo != "" || !artwork.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase)
            || !artwork.AbsolutePath.StartsWith("/image/thumb/Music", StringComparison.Ordinal))) return;
        var path = artwork?.AbsoluteUri ?? $"artwork/{kind}/{id}";
        try
        {
            await imageSlots.WaitAsync(token);
            try
            {
                if (!covers.TryGetValue(path, out var image))
                {
                    using var response = await (artwork == null ? client : releaseImages).GetAsync(path, token);
                    if (response.StatusCode != HttpStatusCode.NotFound)
                    {
                        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "image/jpeg") return;
                        using var data = new MemoryStream(await response.Content.ReadAsByteArrayAsync(token));
                        image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.DecodePixelWidth = kind == "albums" ? 320 : 112;
                        image.StreamSource = data;
                        image.EndInit();
                        image.Freeze();
                    }
                    if (covers.Count >= 240) covers.Remove(covers.Keys.First());
                    covers[path] = image;
                }
                if (image != null && !token.IsCancellationRequested)
                {
                    target.Child = null;
                    target.CornerRadius = new System.Windows.CornerRadius(7);
                    target.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                }
            }
            finally { imageSlots.Release(); }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or NotSupportedException or FormatException or ArgumentException or ObjectDisposedException) { /* Keep generated artwork. */ }
    }
}
