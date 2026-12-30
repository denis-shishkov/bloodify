using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Shalala;

public sealed partial class CloudLibrary
{
    const string Origin = "https://preview.shalala.ru";
    readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
    { BaseAddress = new Uri(Origin + "/api/v1/"), MaxResponseContentBufferSize = 64 * 1024 * 1024, Timeout = TimeSpan.FromMinutes(3) };
    readonly Dictionary<string, string> paths = new();

    static CloudLibrary? current;

    static readonly string AccessFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShalalaPreview", "access.txt");
    internal static bool Configured => File.Exists(AccessFile);
    static string[]? Credentials(Window owner)
    {
        var file = AccessFile;
        if (File.Exists(file))
        {
            var values = File.ReadLines(file).Where(s => s.Contains(':') && !s.Contains("https://"))
                .Select(s => s.Split(':', 2)[1].Trim()).ToArray();
            if (values.Length == 4) return values;
        }
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Title = "Войти в Shalala · preview",
            Owner = owner,
            Width = 390,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
            ResizeMode = ResizeMode.NoResize
        };
        var login = new TextBox { Text = "preview" };
        var gate = new PasswordBox();
        var email = new TextBox();
        var password = new PasswordBox();
        void Add(string label, Control field)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 4) });
            field.Padding = new Thickness(6); panel.Children.Add(field);
        }
        Add("Логин сайта (если требуется)", login); Add("Пароль сайта (если требуется)", gate); Add("Почта профиля", email); Add("Пароль профиля", password);
        var ok = new Button { Content = "Подключить", Padding = new Thickness(8), Margin = new Thickness(0, 18, 0, 0), IsDefault = true };
        ok.Click += (_, _) => dialog.DialogResult = true;
        panel.Children.Add(ok);
        return dialog.ShowDialog() == true ? [login.Text.Trim(), gate.Password, email.Text.Trim(), password.Password] : null;
    }

    public async Task<IReadOnlyList<Song>> ConnectAsync(Window owner)
    {
        var credentials = Credentials(owner);
        if (credentials == null) { Stop(); return []; }
        try
        {
            if (credentials[1].Length > 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials[0] + ":" + credentials[1])));
            var state = await client.GetFromJsonAsync<JsonElement>("listener/state");
            using var request = new HttpRequestMessage(HttpMethod.Post, "listener/login");
            request.Headers.Add("Origin", Origin);
            request.Headers.Add("X-CSRFToken", state.GetProperty("csrf").GetString());
            var json = JsonSerializer.Serialize(new { email = credentials[2], password = credentials[3] });
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var data = await client.GetFromJsonAsync<JsonElement>("listener/music");
            if (!data.GetProperty("signedIn").GetBoolean()) throw new InvalidOperationException("Сеанс профиля не создан.");
            var songs = new List<Song>();


            foreach (var item in data.GetProperty("items").EnumerateArray())
            {
                var id = item.GetProperty("id").GetGuid();
                var catalog = item.GetProperty("source").GetString() == "catalog";
                var target = catalog ? "audio/" + item.GetProperty("track").GetInt64() : "listener/listen?id=" + id;
                var parts = (item.GetProperty("name").GetString() ?? "Трек").Split(" — ", 2);
                var key = Origin + "/api/v1/listener/listen?id=" + id;
                paths[key] = target;
                songs.Add(new Song(parts[^1], parts.Length == 2 ? parts[0] : "Shalala", key));
                if (item.GetProperty("track") is { ValueKind: JsonValueKind.Number } track)
                    personal.TryAdd(track.GetInt64(), songs[^1]);
            }

            // Account metadata is independent of audio access.
            try { await LoadProfile(CancellationToken.None); }
            catch (HttpRequestException) { }
            current?.Stop(); current = this;

            return songs;
        }
        catch { Stop(); throw; }
    }

    void Stop() => client.Dispose();

    // Only URLs obtained from the active profile can use its HTTPS session.
    internal static async Task<Stream> OpenAsync(Uri uri, CancellationToken token)
    {
        var session = Active;
        if (!session.paths.TryGetValue(uri.AbsoluteUri, out var path) && !guest.paths.TryGetValue(uri.AbsoluteUri, out path))
            throw new InvalidOperationException("Подключите фонотеку заново.");
        var bytes = await session.client.GetByteArrayAsync(path, token);
        return new MemoryStream(bytes, writable: false);
    }
}
