use std::f32::consts::TAU;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use rodio::Source;
use rustfft::{Fft, FftPlanner, num_complex::Complex32};

const FFT_SIZE: usize = 4096;
const BLOCK_SIZE: usize = 128;
const BANDS: usize = 64;

pub(super) struct Capture {
    frames: [[f32; 2]; FFT_SIZE],
    cursor: usize,
    sample_rate: u32,
}

impl Default for Capture {
    fn default() -> Self {
        Self {
            frames: [[0.0; 2]; FFT_SIZE],
            cursor: 0,
            sample_rate: 0,
        }
    }
}

impl Capture {
    fn push(&mut self, values: &[[f32; 2]], sample_rate: u32) {
        if self.sample_rate != sample_rate {
            *self = Self::default();
            self.sample_rate = sample_rate;
        }
        let count = values.len().min(FFT_SIZE - self.cursor);
        self.frames[self.cursor..self.cursor + count].copy_from_slice(&values[..count]);
        self.frames[..values.len() - count].copy_from_slice(&values[count..]);
        self.cursor = (self.cursor + values.len()) % FFT_SIZE;
    }
}

pub(super) struct Analyzer {
    fft: Arc<dyn Fft<f32>>,
    hann: [f32; FFT_SIZE],
}

impl Analyzer {
    pub(super) fn new() -> Self {
        Self {
            fft: FftPlanner::new().plan_fft_forward(FFT_SIZE),
            hann: std::array::from_fn(|i| 0.5 - 0.5 * (TAU * i as f32 / FFT_SIZE as f32).cos()),
        }
    }

    pub(super) fn bands(&self, capture: &Mutex<Capture>) -> [f32; BANDS] {
        let mut left = [Complex32::ZERO; FFT_SIZE];
        let mut right = [Complex32::ZERO; FFT_SIZE];
        let sample_rate = {
            let capture = capture.lock().unwrap();
            if capture.sample_rate <= 60 {
                return [0.0; BANDS];
            }
            for i in 0..FFT_SIZE {
                let frame = capture.frames[(capture.cursor + i) % FFT_SIZE];
                left[i].re = frame[0] * self.hann[i];
                right[i].re = frame[1] * self.hann[i];
            }
            capture.sample_rate as f32
        };

        let mut scratch = vec![Complex32::ZERO; self.fft.get_inplace_scratch_len()];
        self.fft.process_with_scratch(&mut left, &mut scratch);
        self.fft.process_with_scratch(&mut right, &mut scratch);
        let top = 16_000.0_f32.min(sample_rate * 0.5);
        let bins_per_hz = FFT_SIZE as f32 / sample_rate;
        let edge = |index| 30.0 * (top / 30.0).powf(index as f32 / BANDS as f32);
        std::array::from_fn(|index| {
            let begin = ((edge(index) * bins_per_hz).round() as usize).clamp(1, FFT_SIZE / 2);
            let end = ((edge(index + 1) * bins_per_hz).round() as usize)
                .saturating_sub(1)
                .clamp(begin, FFT_SIZE / 2);
            let power = (begin..=end)
                .map(|bin| left[bin].norm_sqr().max(right[bin].norm_sqr()))
                .fold(0.0_f32, f32::max);
            let db = 10.0 * (power * (4.0 / FFT_SIZE as f32).powi(2)).max(1e-12).log10();
            ((db + 68.0) / 68.0).clamp(0.0, 1.0)
        })
    }
}

pub(super) struct SpectrumSource<S> {
    source: S,
    capture: Arc<Mutex<Capture>>,
    block: [[f32; 2]; BLOCK_SIZE],
    frames: usize,
    channel: u16,
    channels: u16,
    sample_rate: u32,
}

impl<S: Source> SpectrumSource<S> {
    pub(super) fn new(source: S, capture: Arc<Mutex<Capture>>) -> Self {
        Self {
            channels: source.channels(),
            sample_rate: source.sample_rate(),
            source,
            capture,
            block: [[0.0; 2]; BLOCK_SIZE],
            frames: 0,
            channel: 0,
        }
    }

    fn flush(&mut self) {
        if self.frames > 0 {
            self.capture
                .lock()
                .unwrap()
                .push(&self.block[..self.frames], self.sample_rate);
            self.frames = 0;
        }
    }
}

impl<S: Source> Iterator for SpectrumSource<S> {
    type Item = f32;

    fn next(&mut self) -> Option<f32> {
        let channels = self.source.channels();
        let sample_rate = self.source.sample_rate();
        if self.channels != channels || self.sample_rate != sample_rate {
            self.flush();
            self.channels = channels;
            self.sample_rate = sample_rate;
            self.channel = 0;
        }
        let Some(sample) = self.source.next() else {
            self.flush();
            return None;
        };

        if self.channel == 0 {
            self.block[self.frames] = [sample; 2];
        } else if self.channel == 1 {
            self.block[self.frames][1] = sample;
        }
        self.channel += 1;
        if self.channel == self.channels {
            self.channel = 0;
            self.frames += 1;
            if self.frames == BLOCK_SIZE {
                self.flush();
            }
        }
        Some(sample)
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        self.source.size_hint()
    }
}

impl<S: Source> Source for SpectrumSource<S> {
    fn current_span_len(&self) -> Option<usize> {
        self.source.current_span_len()
    }

    fn channels(&self) -> u16 {
        self.source.channels()
    }

    fn sample_rate(&self) -> u32 {
        self.source.sample_rate()
    }

    fn total_duration(&self) -> Option<Duration> {
        self.source.total_duration()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use rodio::buffer::SamplesBuffer;

    #[test]
    fn spectrum_finds_tone_on_opposite_stereo_channels() {
        let rate = 48_000;
        let tone = 1_000.0;
        let samples: Vec<_> = (0..FFT_SIZE)
            .flat_map(|frame| {
                let sample = 0.5 * (TAU * tone * frame as f32 / rate as f32).sin();
                [sample, -sample]
            })
            .collect();
        let capture = Arc::default();
        let source =
            SpectrumSource::new(SamplesBuffer::new(2, rate, samples), Arc::clone(&capture));
        assert_eq!(source.count(), FFT_SIZE * 2);
        let bands = Analyzer::new().bands(&capture);
        let (peak, level) = bands
            .iter()
            .copied()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(&b.1))
            .unwrap();
        let expected = ((tone / 30.0).ln() / (16_000.0_f32 / 30.0).ln() * BANDS as f32) as usize;
        assert_eq!(peak, expected);
        assert!(level > 0.85);
        assert!(bands[15] < 0.1);
    }
}
