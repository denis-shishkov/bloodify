using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Shalala;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (PlayerUpdates.LaunchInstalled(e.Args)) { Shutdown(); return; }
        base.OnStartup(e);
        var window = new MainWindow();
        window.ContentRendered += Ready;
        window.Show();
        void Ready(object? sender, EventArgs args)
        {
            window.ContentRendered -= Ready;
            PlayerUpdates.SignalReady();
            window.ShowReleaseOnFirstRun();
        }
    }
}

// Keep the original portable EXE as a launcher and the last-resort working player.
// Only signed local manifests can select a binary. No executable paths come from JSON.
internal static class PlayerUpdates
{
    static PlayerUpdates() { }

#if PORTABLE
    internal static bool Supported => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
        System.Runtime.InteropServices.Architecture.X64;
#else
    internal static bool Supported => false;
#endif

    private const string ReadyVariable = "SHALALA_BOOT_EVENT";
    private const string RootVariable = "SHALALA_BOOT_PATH";
    private const string RollbackVariable = "SHALALA_ROLLBACK";
    private static readonly string? ReadyEvent = Environment.GetEnvironmentVariable(ReadyVariable);
    private static readonly string Root = Environment.GetEnvironmentVariable(RootVariable) ?? Environment.ProcessPath!;
    internal static readonly string AppFolder = Path.GetDirectoryName(Root)!;
    internal static readonly Version Version = new(typeof(App).Assembly.GetName().Version!.ToString(3));
    private static readonly string Id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root.ToUpperInvariant())));
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Shalala", "updates", Id);
    private static readonly string StatePath = Path.Combine(Folder, "installed.json");
    internal static string? Rollback { get; private set; } = Environment.GetEnvironmentVariable(RollbackVariable);
    private sealed record State(byte[]? Active = null, byte[]? Previous = null, string? Blocked = null);

    private static State Read()
    {
        if (!File.Exists(StatePath)) return new();
        if (new FileInfo(StatePath).Length > 65536) throw new InvalidDataException();
        return JsonSerializer.Deserialize<State>(File.ReadAllBytes(StatePath)) ?? throw new InvalidDataException();
    }

    private static void Write(State state)
    {
        var temp = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(true);
            }
            File.Move(temp, StatePath, true);
        }
        finally { File.Delete(temp); }
    }

    // Expiry applies to acquisition and activation. An installed player must also work offline.
    private static UpdateRelease? Installed(byte[]? manifest)
    {
        if (manifest == null) return null;
        try { return UpdateRelease.Verify(manifest, DateTimeOffset.MinValue); }
        catch (Exception) { return null; }
    }

    internal static bool Blocked(UpdateRelease update) => Read().Blocked == update.Version.ToString();
    internal static string FileFor(UpdateRelease release) => Path.Combine(Folder, release.FileName);

    private static FileStream OpenVerified(UpdateRelease release)
    {
        var file = File.Open(FileFor(release), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length != release.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), release.Hash))
                throw new InvalidDataException("Shalala update integrity check failed.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static bool Cached(UpdateRelease release)
    {
        try { using var file = OpenVerified(release); return true; }
        catch (Exception) { return false; }
    }

    private static FileStream Lock() => File.Open(Path.Combine(Folder, "switch.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static void Activate(byte[] manifest)
    {
        var release = UpdateRelease.Verify(manifest, DateTimeOffset.UtcNow);
        using var candidate = OpenVerified(release);
        using var guard = Lock();
        var state = Read();
        var active = Installed(state.Active);
        if (release.Version <= Version || state.Blocked == release.Version.ToString() ||
            (active != null && active.Version > Version)) return;
        // Don't let a second, older process overwrite a concurrent rollback.
        if (ReadyEvent != null && active?.Version != Version) return;
        var previous = active?.Version == Version ? state.Active : null;
        Write(new State(manifest, previous, state.Blocked));
        var obsolete = Installed(state.Previous);
        if (obsolete != null && obsolete.Version < Version)
            try { File.Delete(FileFor(obsolete)); } catch (IOException) { }
    }

    internal static bool LaunchInstalled(string[] args)
    {
        foreach (var key in new[] { ReadyVariable, RootVariable, RollbackVariable })
            Environment.SetEnvironmentVariable(key, null);
        if (!Supported || ReadyEvent != null || !File.Exists(StatePath)) return false;
        try
        {
            var state = Read();
            for (var attempt = 0; attempt < 2 && state.Active != null; attempt++)
            {
                var release = Installed(state.Active);
                if (release != null && release.Version <= Version) break;
                if (release != null && TryStart(release, args)) return true;
                Rollback = release?.Version.ToString() ?? "повреждённой версии";
                var fallback = new State(state.Previous, null, release?.Version.ToString() ?? state.Blocked);
                using (var guard = Lock())
                {
                    if (Read().Active is not { } current || !current.SequenceEqual(state.Active)) break;
                    Write(fallback);
                }
                state = fallback;
            }
        }
        catch (Exception) { Rollback = "недоступной версии"; }
        return false;
    }

    private static bool TryStart(UpdateRelease release, string[] args)
    {
        try
        {
            using var verified = OpenVerified(release);
            var name = @"Local\Shalala-" + Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            var start = new ProcessStartInfo(FileFor(release)) { UseShellExecute = false };
            start.Environment[ReadyVariable] = name;
            start.Environment[RootVariable] = Root;
            if (!string.IsNullOrEmpty(Rollback)) start.Environment[RollbackVariable] = Rollback;
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start);
            if (child == null) return false;
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (ready.WaitOne(100)) return true;
                if (child.HasExited) return ready.WaitOne(0);
            }
            if (ready.WaitOne(0)) return true;
            if (!child.HasExited) child.Kill();
            child.WaitForExit(3000);
        }
        catch (Exception) { return false; }
        return false;
    }

    internal static void SignalReady()
    {
        if (ReadyEvent == null) return;
        try { using var signal = EventWaitHandle.OpenExisting(ReadyEvent); signal.Set(); }
        catch (WaitHandleCannotBeOpenedException) { }
    }
}
