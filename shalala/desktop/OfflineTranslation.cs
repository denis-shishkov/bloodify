using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Shalala;

internal static class OfflineTranslation
{
    internal static async Task<string> Translate(string[] lines, string lang, CancellationToken token)
    {
        if (lines.Length is 0 or > 600 || lines.Any(line => line.Length > 600))
            throw new InvalidDataException();
        var dir = Path.Combine(AppContext.BaseDirectory, "translation");
        var start = new ProcessStartInfo(Path.Combine(dir, "env", "Scripts", "python.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = dir
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(Path.Combine(dir, "translate.py"));
        using var proc = Process.Start(start) ?? throw new IOException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var stop = timeout.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch (Exception) { }
        });
        var result = proc.StandardOutput.ReadToEndAsync();
        var errors = proc.StandardError.ReadToEndAsync();
        await proc.StandardInput.WriteAsync(JsonSerializer.Serialize(new { lines, lang }));
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(timeout.Token);
        await errors;
        if (proc.ExitCode != 0) throw new IOException();
        var translated = JsonSerializer.Deserialize<string[]>(await result);
        if (lang == "auto" && translated?.Length == 0) return "";
        if (translated?.Length != lines.Length) throw new IOException();
        return string.Join("\n", translated);
    }
}
