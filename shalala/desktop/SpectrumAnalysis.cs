using NAudio.Dsp;
using NAudio.Wave;

namespace Shalala;

internal sealed class SpectrumSampleProvider(ISampleProvider source, SpectrumAnalysis spectrum) : ISampleProvider
{
    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = source.Read(buffer, offset, count);
        spectrum.Capture(buffer.AsSpan(offset, read), WaveFormat.Channels, WaveFormat.SampleRate);
        return read;
    }
}

internal sealed class SpectrumAnalysis
{
    private const int FftOrder = 12;
    private const int FftSize = 1 << FftOrder;
    private readonly object gate = new();
    private readonly float[] left = new float[FftSize];
    private readonly float[] right = new float[FftSize];
    private readonly Complex[] leftFft = new Complex[FftSize];
    private readonly Complex[] rightFft = new Complex[FftSize];
    private readonly float[] window = Enumerable.Range(0, FftSize)
        .Select(index => (float)FastFourierTransform.HannWindow(index, FftSize)).ToArray();
    private volatile bool enabled;
    private int cursor, sampleRate, filled;
    private long revision;

    public void SetEnabled(bool value)
    {
        lock (gate)
        {
            enabled = value;
            Reset();
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            cursor = 0;
            filled = 0;
            revision++;
        }
    }

    public void Capture(ReadOnlySpan<float> samples, int channels, int rate)
    {
        if (!enabled || samples.IsEmpty) return;
        lock (gate)
        {
            if (!enabled) return;
            sampleRate = rate;
            for (var index = 0; index + channels <= samples.Length; index += channels)
            {
                left[cursor] = samples[index];
                right[cursor] = channels == 1 ? samples[index] : samples[index + 1];
                cursor = (cursor + 1) & (FftSize - 1);
            }
            filled = Math.Min(FftSize, filled + samples.Length / channels);
            revision++;
        }
    }

    public bool TryReadBands(Span<double> bands, ref long lastRevision)
    {
        int rate;
        lock (gate)
        {
            if (revision == lastRevision) return false;
            lastRevision = revision;
            if (filled == 0)
            {
                bands.Clear();
                return true;
            }

            rate = sampleRate;
            var first = cursor - filled;
            var padding = FftSize - filled;
            for (var index = 0; index < FftSize; index++)
            {
                var sample = (first + index - padding) & (FftSize - 1);
                leftFft[index] = new Complex { X = index < padding ? 0 : left[sample] * window[index] };
                rightFft[index] = new Complex { X = index < padding ? 0 : right[sample] * window[index] };
            }
        }

        FastFourierTransform.FFT(true, FftOrder, leftFft);
        FastFourierTransform.FFT(true, FftOrder, rightFft);
        var nyquist = rate / 2.0;
        var high = Math.Min(16000, nyquist);
        var binsPerHertz = FftSize / (double)rate;
        for (var index = 0; index < bands.Length; index++)
        {
            var lowEdge = 30 * Math.Pow(high / 30, (double)index / bands.Length);
            var highEdge = 30 * Math.Pow(high / 30, (double)(index + 1) / bands.Length);
            var startBin = Math.Clamp((int)Math.Round(lowEdge * binsPerHertz), 1, FftSize / 2);
            var endBin = Math.Clamp((int)Math.Round(highEdge * binsPerHertz) - 1, startBin, FftSize / 2);
            var maxPower = 0f;
            for (var bin = startBin; bin <= endBin; bin++)
            {
                var l = leftFft[bin];
                var r = rightFft[bin];
                maxPower = Math.Max(maxPower, Math.Max(l.X * l.X + l.Y * l.Y, r.X * r.X + r.Y * r.Y));
            }
            // Forward FFT scales by 1/N and the Hann window halves the coherent amplitude.
            var db = 10 * Math.Log10(Math.Max(1e-12, 16 * maxPower));
            bands[index] = Math.Clamp((db + 68) / 68, 0, 1);
        }

        return true;
    }
}
