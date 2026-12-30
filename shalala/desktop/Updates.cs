using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;

namespace Shalala;

public partial class MainWindow
{
    private static readonly Uri UpdateDirectory = new("https://preview.shalala.ru/player/updates/");
    private static readonly HttpClient UpdateClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private UpdateRelease? availableUpdate;
    private bool checkingUpdates;

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(true);

    private async Task CheckUpdatesAsync(bool interactive)
    {
        if (checkingUpdates) return;
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            if (interactive) SetStatus("Обновления доступны для сборки Windows x64.");
            return;
        }

        checkingUpdates = true;
        UpdateButton.IsEnabled = false;
        try
        {
            if (availableUpdate is null || DateTimeOffset.UtcNow >= availableUpdate.ExpiresAt)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await UpdateClient.GetAsync(new Uri(UpdateDirectory, "latest.json"),
                    HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var buffer = new byte[16 * 1024 + 1];
                var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
                if (length == buffer.Length) throw new InvalidDataException("Update manifest is too large.");

                var release = UpdateRelease.Verify(buffer.AsSpan(0, length), DateTimeOffset.UtcNow);
                var current = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
                availableUpdate = release.Version > Version.Parse(current) ? release : null;
            }

            if (availableUpdate is { } update)
            {
                UpdateButton.Content = "\uE896";
                UpdateButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Accent");
                UpdateButton.ToolTip = $"Скачать Shalala {update.Version}";
                if (interactive)
                {
                    var save = new SaveFileDialog { FileName = update.FileName, Filter = "Приложение Windows (*.exe)|*.exe" };
                    if (save.ShowDialog(this) == true)
                    {
                        SetStatus($"Скачивается Shalala {update.Version}…");
                        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                        await DownloadUpdateAsync(update, save.FileName, deadline.Token);
                        SetStatus($"Shalala {update.Version} сохранена в {save.FileName}");
                    }
                }
            }
            else if (interactive)
            {
                SetStatus("Установлена актуальная версия Shalala.");
            }
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or
            UnauthorizedAccessException or OperationCanceledException or CryptographicException or JsonException or FormatException or InvalidDataException)
        {
            if (interactive) SetStatus("Не удалось получить или проверить обновление Shalala.");
        }
        finally
        {
            if (availableUpdate?.ExpiresAt <= DateTimeOffset.UtcNow) availableUpdate = null;
            if (availableUpdate is null)
            {
                UpdateButton.Content = "\uE895";
                UpdateButton.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
                UpdateButton.ToolTip = "Проверить обновления";
            }
            UpdateButton.IsEnabled = true;
            checkingUpdates = false;
        }
    }

    private static async Task DownloadUpdateAsync(UpdateRelease update, string destination, CancellationToken cancellationToken)
    {
        using var response = await UpdateClient.GetAsync(new Uri(UpdateDirectory, update.FileName),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".shalala-{Guid.NewGuid():N}.part");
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
