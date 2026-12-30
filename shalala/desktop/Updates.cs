using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;


namespace Shalala;

public partial class MainWindow
{
    private static readonly Uri UpdateDirectory = new("https://preview.shalala.ru/player/updates/");
    private static readonly HttpClient UpdateClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private ReleaseNotesWindow? notes;
    private readonly CancellationTokenSource updateLifetime = new();
    private byte[]? pendingManifest;
    private bool checkingUpdates;
    private int? downloadPercent;
    private string updateStatus = "Проверяю обновления…";
    private readonly System.Windows.Threading.DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(6) };

    private void OnCheckUpdates(object sender, RoutedEventArgs e) => ShowNotes();

    private void ShowNotes()
    {
        if (notes != null) { notes.Activate(); return; }
        notes = new ReleaseNotesWindow(this, PlayerUpdates.Version.ToString(), () => _ = CheckUpdatesAsync());
        notes.Closed += (_, _) => notes = null;
        notes.Show();
        UpdateMessage(updateStatus, downloadPercent);
    }

    internal void ShowReleaseOnFirstRun()
    {
        var seen = Path.Combine(PlayerUpdates.Folder, "seen.txt");
        try
        {
            if (PlayerUpdates.Rollback == null && File.Exists(seen) &&
                File.ReadAllText(seen) == PlayerUpdates.Version.ToString()) return;
            ShowNotes();
            Directory.CreateDirectory(PlayerUpdates.Folder);
            foreach (var part in Directory.EnumerateFiles(PlayerUpdates.Folder, ".shalala-*.part"))
            {
                try { if (File.GetLastWriteTimeUtc(part) < DateTime.UtcNow.AddDays(-1)) File.Delete(part); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            File.WriteAllText(seen, PlayerUpdates.Version.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void UpdateMessage(string text, int? percent = null)
    {
        downloadPercent = percent;
        updateStatus = text;
        var message = PlayerUpdates.Rollback is { } failed
            ? $"Сбой запуска {failed}. Восстановлена версия {PlayerUpdates.Version}. " + text : text;
        notes?.SetStatus(message, checkingUpdates, percent);
        UpdateButton.ToolTip = "Что нового и обновления · " + message + (percent.HasValue ? $" · {percent} %" : "");
        UpdateButton.Content = pendingManifest == null ? "\uE895" : "\uE896";
        if (pendingManifest != null) UpdateButton.SetResourceReference(ForegroundProperty, "Accent");
        else UpdateButton.ClearValue(ForegroundProperty);
    }

    private void StartUpdates()
    {
        updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        updateTimer.Start();
        _ = CheckUpdatesAsync();
    }

    private void FinishUpdates()
    {
        updateTimer.Stop();
        updateLifetime.Cancel();
        if (pendingManifest == null) return;
        try { PlayerUpdates.Activate(pendingManifest); }
        catch (Exception)
        {
            // Keep the last working build. A cached download is rechecked at next startup.
        }
    }

    private async Task CheckUpdatesAsync()
    {
        if (checkingUpdates || updateLifetime.IsCancellationRequested) return;
        if (!PlayerUpdates.Supported)
        {
            UpdateMessage("Автообновления доступны в автономной сборке Windows x64.");
            return;
        }
        checkingUpdates = true;
        var previousStatus = updateStatus;
        bool downloadFinished = false;
        UpdateMessage("Проверяю обновления…");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await UpdateClient.GetAsync(new Uri(UpdateDirectory, "latest.json"),
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[16 * 1024 + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
            if (length == buffer.Length) throw new InvalidDataException();
            var manifest = buffer[..length];
            var release = UpdateRelease.Verify(manifest, DateTimeOffset.UtcNow);
            if (release.Version <= PlayerUpdates.Version)
            {
                pendingManifest = null;
                UpdateMessage("Установлена последняя версия.");
                return;
            }
            if (PlayerUpdates.Blocked(release))
            {
                UpdateMessage($"Версия {release.Version} пропущена после сбоя. Ждём следующий выпуск.");
                return;
            }
            void Report(long bytes)
            {
                if (downloadFinished || updateLifetime.IsCancellationRequested) return;
                int percent = (int)(100L * bytes / release.Size);
                UpdateMessage($"Загружаю {release.Version} · {bytes / 1048576d:F1} из {release.Size / 1048576d:F1} МБ", percent);
            }
            Report(0);
            Directory.CreateDirectory(PlayerUpdates.Folder);
            using var download = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
            download.CancelAfter(TimeSpan.FromMinutes(15));
            if (!await Task.Run(() => PlayerUpdates.Cached(release), download.Token))
                await DownloadUpdateAsync(release, PlayerUpdates.FileFor(release), download.Token, new Progress<long>(Report));
            downloadFinished = true;
            download.Token.ThrowIfCancellationRequested();
            pendingManifest = manifest;
            UpdateMessage($"Версия {release.Version} установится при закрытии плеера.", 100);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or
            OperationCanceledException or CryptographicException or JsonException or FormatException or InvalidDataException)
        {
            downloadFinished = true;
            if (!updateLifetime.IsCancellationRequested)
                UpdateMessage(pendingManifest == null ? "Не удалось проверить или загрузить обновление. Повторите позже." : previousStatus);
        }
        finally
        {
            checkingUpdates = false;
            if (!updateLifetime.IsCancellationRequested) UpdateMessage(updateStatus, downloadPercent);
        }
    }

    private static async Task DownloadUpdateAsync(UpdateRelease update, string destination, CancellationToken cancellationToken, IProgress<long> progress)
    {
        using var response = await UpdateClient.GetAsync(new Uri(UpdateDirectory, update.FileName),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".shalala-{Guid.NewGuid():N}.part");
        int lastPercent = 0;
        long length = 0;
        bool created = false;
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, useAsync: true))
            {
                created = true;
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    length += count;
                    if (length > update.Size) throw new InvalidDataException("Update size mismatch.");
                    hash.AppendData(buffer.AsSpan(0, count));
                    await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    var percent = (int)(length * 100L / update.Size);
                    if (percent > lastPercent && percent < 100)
                    {
                        lastPercent = percent;
                        progress.Report(length);
                    }
                }
            }

            if (length != update.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), update.Hash))
                throw new InvalidDataException("Update integrity check failed.");
            File.Move(temporary, destination, overwrite: true);
            created = false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (created) File.Delete(temporary);
        }
    }
}

internal sealed record UpdateRelease(Version Version, DateTimeOffset ExpiresAt, long Size, byte[] Hash)
{
    private const string PublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAECxr4AOn7/FPoA3ikQyGtDeJEECX//K8JRIvhczb1LXaTJl/cIXjC1n3iyPgHVc6EM14G+i0gSf0ZMQ5qkBwGeQ==";
    private static readonly Regex ReleaseVersion = new(@"\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z");

    public string FileName => $"Shalala-{Version}.exe";

    public static UpdateRelease Verify(ReadOnlySpan<byte> manifest, DateTimeOffset now)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(manifest);
        if (envelope is not { Payload: not null, Signature: not null })
            throw new InvalidDataException("Missing update signature.");

        var payloadBytes = Convert.FromBase64String(envelope.Payload);
        var signature = Convert.FromBase64String(envelope.Signature);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
        if (!verifier.VerifyData(payloadBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid update signature.");

        var payload = JsonSerializer.Deserialize<Payload>(payloadBytes);
        if (payload is not { Schema: 1, Runtime: "win-x64", Version: not null, Sha256.Length: 64 }
            || !ReleaseVersion.IsMatch(payload.Version)
            || !Version.TryParse(payload.Version, out var version)
            || payload.Size is <= 0 or > 1024 * 1024 * 1024
            || payload.ExpiresAt <= now)
            throw new InvalidDataException("Invalid or expired update metadata.");

        return new UpdateRelease(version, payload.ExpiresAt, payload.Size, Convert.FromHexString(payload.Sha256));
    }

    private sealed record Envelope(string? Payload, string? Signature);
    private sealed record Payload(int Schema, string? Runtime, string? Version, DateTimeOffset ExpiresAt, long Size, string? Sha256);
}
