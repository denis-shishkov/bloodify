using System.IO;
using System.Windows;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Shalala;

public sealed class AudioEngine
{
    private WaveOutEvent? output;
    private WaveStream? reader;
    private VolumeSampleProvider? gain;
    private Stream? buffer;
    private CancellationTokenSource? loading;
    private double volume = .75;
    private bool playing;
    private TimeSpan pendingPosition;
    private Duration pendingDuration = Duration.Automatic;
    internal SpectrumAnalysis Spectrum { get; } = new();
    internal bool IsPlaying => playing && output is not null;
    public Uri? Source { get; private set; }
    public Duration NaturalDuration => reader is null ? pendingDuration : new Duration(reader.TotalTime);
    public TimeSpan Position
    {
        get => reader?.CurrentTime ?? pendingPosition;
        set
        {
            if (reader is null) { pendingPosition = value; return; }
            reader.CurrentTime = value;
            Spectrum.Reset();
        }
    }
    public double Volume
    {
        get => volume;
        set { volume = Math.Clamp(value, 0, 1); if (gain != null) gain.Volume = (float)volume; }
    }
    public event EventHandler? MediaOpened, MediaEnded;
    public event EventHandler<Exception>? MediaFailed;

    internal void Prepare(TimeSpan position, Duration duration)
    {
        pendingDuration = duration;
        pendingPosition = position;
    }

    public async void Open(Uri uri, bool resume = false)
    {
        var position = pendingPosition;
        var duration = pendingDuration;
        Close();
        if (resume) Prepare(position, duration);
        Source = uri;
        var pending = loading = new CancellationTokenSource();
        var token = pending.Token;
        try
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (!uri.IsFile)
            {
                var data = await CloudLibrary.OpenAsync(uri, token);
                if (token.IsCancellationRequested) { data.Dispose(); return; }
                buffer = data;
            }
            var input = buffer;
            var decoded = await Task.Run<WaveStream>(() => input == null ?
                new MediaFoundationReader(uri.LocalPath) : new StreamMediaFoundationReader(input), token);
            if (token.IsCancellationRequested) { decoded.Dispose(); return; }
            reader = decoded;
            if (pendingPosition > TimeSpan.Zero && pendingPosition < reader.TotalTime)
                reader.CurrentTime = pendingPosition;
            pendingPosition = TimeSpan.Zero;
            pendingDuration = Duration.Automatic;
            var samples = new SpectrumSampleProvider(reader.ToSampleProvider(), Spectrum);
            gain = new VolumeSampleProvider(samples) { Volume = (float)volume };
            var device = output = new WaveOutEvent { DesiredLatency = 150 };
            device.PlaybackStopped += (_, e) =>
            {
                if (device != output || !playing) return;
                playing = false;
                if (e.Exception != null) MediaFailed?.Invoke(this, e.Exception);
                else MediaEnded?.Invoke(this, EventArgs.Empty);
            };
            device.Init(gain);
            MediaOpened?.Invoke(this, EventArgs.Empty);
            if (playing) device.Play();
        }
        catch (Exception e) { if (!token.IsCancellationRequested) MediaFailed?.Invoke(this, e); }
    }
    public void Play() { playing = true; output?.Play(); }
    public void Pause() { playing = false; output?.Pause(); }
    public void Stop() { Pause(); Position = TimeSpan.Zero; }
    public void Close()
    {
        loading?.Cancel(); loading?.Dispose(); loading = null;
        playing = false;
        var device = output; output = null;
        device?.Dispose();
        reader?.Dispose(); reader = null;
        buffer?.Dispose(); buffer = null;
        gain = null; Source = null;
        pendingPosition = TimeSpan.Zero;
        pendingDuration = Duration.Automatic;
        Spectrum.Reset();
    }
}
