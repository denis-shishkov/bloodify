#[cfg(windows)]
mod media_foundation;
mod spectrum;

use std::fs::File;
use std::io::{BufReader, Cursor, Read, Seek};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use rodio::{Decoder, OutputStream, OutputStreamBuilder, Sink, Source, decoder::DecoderError};
use spectrum::{Analyzer, Capture, SpectrumSource};

trait AudioInput: Read + Seek + Send + Sync {}
impl<T: Read + Seek + Send + Sync> AudioInput for T {}
type TrackDecoder = Box<dyn Source + Send>;

enum TrackInput {
    Path(PathBuf),
    Bytes(Arc<[u8]>),
    #[cfg(windows)]
    Native(media_foundation::Pcm),
}

impl TrackInput {
    fn decoder(&self) -> Result<TrackDecoder, DecoderError> {
        let (reader, len, hint): (Box<dyn AudioInput>, _, _) = match self {
            Self::Path(path) => {
                let file =
                    File::open(path).map_err(|error| DecoderError::IoError(error.to_string()))?;
                let len = file
                    .metadata()
                    .map_err(|error| DecoderError::IoError(error.to_string()))?
                    .len();
                (
                    Box::new(file),
                    len,
                    path.extension().and_then(|ext| ext.to_str()),
                )
            }
            Self::Bytes(bytes) => (
                Box::new(Cursor::new(Arc::clone(bytes))),
                bytes.len() as u64,
                None,
            ),
            #[cfg(windows)]
            Self::Native(pcm) => return Ok(Box::new(pcm.clone())),
        };
        let mut builder = Decoder::builder()
            .with_data(BufReader::new(reader))
            .with_byte_len(len)
            .with_seekable(true);
        if let Some(hint) = hint {
            builder = builder.with_hint(hint);
        }
        builder
            .build()
            .map(|decoder| Box::new(decoder) as TrackDecoder)
    }
}

pub struct Audio {
    track: Option<TrackInput>,
    sink: Option<Sink>,
    output: OutputStream,
    start: Duration,
    duration: Option<Duration>,
    level: f32,
    capture: Arc<Mutex<Capture>>,
    analyzer: Analyzer,
}

impl Audio {
    pub fn new() -> Result<Self, String> {
        let mut output =
            OutputStreamBuilder::open_default_stream().map_err(|error| error.to_string())?;
        output.log_on_drop(false);
        Ok(Self {
            track: None,
            sink: None,
            output,
            start: Duration::ZERO,
            duration: None,
            level: 0.75,
            capture: Arc::default(),
            analyzer: Analyzer::new(),
        })
    }

    pub fn open_path(&mut self, path: impl AsRef<Path>, position: f64) -> Result<(), String> {
        self.open(TrackInput::Path(path.as_ref().to_owned()), position)
    }

    pub fn open_bytes(&mut self, bytes: Vec<u8>, position: f64) -> Result<(), String> {
        self.open(TrackInput::Bytes(bytes.into()), position)
    }

    fn open(&mut self, track: TrackInput, seconds: f64) -> Result<(), String> {
        #[cfg(windows)]
        let (track, decoder) = match track.decoder() {
            Ok(decoder) => (track, decoder),
            Err(error @ DecoderError::UnrecognizedFormat) => {
                let pcm = media_foundation::decode(&track)
                    .map_err(|fallback| format!("{error} ({fallback})"))?;
                let track = TrackInput::Native(pcm);
                let decoder = track.decoder().map_err(|error| error.to_string())?;
                (track, decoder)
            }
            Err(error) => return Err(error.to_string()),
        };
        #[cfg(not(windows))]
        let decoder = track.decoder().map_err(|error| error.to_string())?;
        let duration = decoder.total_duration();
        let position = clamp_position(seconds, duration);
        let (decoder, position) = position_decoder(&track, decoder, position, duration)?;
        self.replace_sink(decoder, position, true);
        self.track = Some(track);
        self.duration = duration;
        Ok(())
    }

    fn replace_sink(&mut self, decoder: Option<TrackDecoder>, position: Duration, paused: bool) {
        let sink = Sink::connect_new(self.output.mixer());
        sink.set_volume(self.level);
        sink.pause();
        let capture = Arc::default();
        if let Some(decoder) = decoder {
            sink.append(SpectrumSource::new(decoder, Arc::clone(&capture)));
        }
        self.sink = Some(sink);
        self.capture = capture;
        self.start = position;
        if !paused {
            self.play();
        }
    }

    pub fn play(&self) {
        if let Some(sink) = &self.sink {
            sink.play();
        }
    }

    pub fn pause(&self) {
        if let Some(sink) = &self.sink {
            sink.pause();
        }
    }

    pub fn seek(&mut self, seconds: f64) -> Result<(), String> {
        let Some(track) = &self.track else {
            return Ok(());
        };
        let paused = self.sink.as_ref().is_none_or(Sink::is_paused);
        let position = clamp_position(seconds, self.duration);
        let (decoder, position) = position_decoder(
            track,
            track.decoder().map_err(|error| error.to_string())?,
            position,
            self.duration,
        )?;
        self.replace_sink(decoder, position, paused);
        Ok(())
    }

    pub fn volume(&mut self, level: f32) {
        if level.is_finite() {
            self.level = level.clamp(0.0, 1.0);
            if let Some(sink) = &self.sink {
                sink.set_volume(self.level);
            }
        }
    }

    pub fn position(&self) -> f64 {
        let played = self.sink.as_ref().map_or(Duration::ZERO, Sink::get_pos);
        let position = self.start.saturating_add(played);
        self.duration
            .map_or(position, |duration| {
                if self.ended() {
                    duration
                } else {
                    position.min(duration)
                }
            })
            .as_secs_f64()
    }

    pub fn duration(&self) -> f64 {
        self.duration.map_or(0.0, |duration| duration.as_secs_f64())
    }

    pub fn ended(&self) -> bool {
        self.sink.as_ref().is_some_and(Sink::empty)
    }

    pub fn spectrum(&self) -> [f32; 64] {
        if self
            .sink
            .as_ref()
            .is_none_or(|sink| sink.is_paused() || sink.empty())
        {
            return [0.0; 64];
        }
        self.analyzer.bands(&self.capture)
    }
}

fn clamp_position(seconds: f64, duration: Option<Duration>) -> Duration {
    let seconds = if seconds.is_finite() {
        seconds.max(0.0)
    } else {
        0.0
    };
    let position = Duration::try_from_secs_f64(seconds).unwrap_or(Duration::MAX);
    duration.map_or(position, |duration| position.min(duration))
}

fn position_decoder(
    track: &TrackInput,
    mut decoder: TrackDecoder,
    target: Duration,
    duration: Option<Duration>,
) -> Result<(Option<TrackDecoder>, Duration), String> {
    if target.is_zero() {
        return Ok((Some(decoder), target));
    }
    if duration == Some(target) {
        return Ok((None, target));
    }
    if decoder.try_seek(target).is_ok() {
        return Ok((Some(decoder), target));
    }
    decoder = track.decoder().map_err(|error| error.to_string())?;

    // Some elementary streams can only seek forward by decoding from the beginning.
    let mut position = 0.0;
    let seconds = target.as_secs_f64();
    while position < seconds {
        let channels = usize::from(decoder.channels());
        let rate = f64::from(decoder.sample_rate());
        let frame_count = ((seconds - position) * rate).ceil() as usize;
        let span_samples = decoder.current_span_len().unwrap_or(usize::MAX);
        let frames = frame_count.min((span_samples / channels).max(1));
        let samples = frames.saturating_mul(channels);
        if samples == 0 || decoder.nth(samples - 1).is_none() {
            return Ok((None, Duration::from_secs_f64(position)));
        }
        position += frames as f64 / rate;
    }
    Ok((Some(decoder), Duration::from_secs_f64(position)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wav_buffer_reports_duration_and_seeks_to_pcm_samples() {
        let rate = 8_000_u32;
        let sample_bytes = rate * 2;
        let mut wav = b"RIFF".to_vec();
        wav.extend((36 + sample_bytes).to_le_bytes());
        wav.extend(b"WAVEfmt ");
        wav.extend(16_u32.to_le_bytes());
        wav.extend(1_u16.to_le_bytes());
        wav.extend(1_u16.to_le_bytes());
        wav.extend(rate.to_le_bytes());
        wav.extend(sample_bytes.to_le_bytes());
        wav.extend(2_u16.to_le_bytes());
        wav.extend(16_u16.to_le_bytes());
        wav.extend(b"data");
        wav.extend(sample_bytes.to_le_bytes());
        for frame in 0..rate {
            let sample = if frame < rate / 2 { 0_i16 } else { 16_384 };
            wav.extend(sample.to_le_bytes());
        }

        let track = TrackInput::Bytes(wav.into());
        let decoder = track.decoder().unwrap();
        let duration = decoder.total_duration();
        assert_eq!(duration, Some(Duration::from_secs(1)));
        let position = Duration::from_millis(750);
        let (decoder, actual) = position_decoder(&track, decoder, position, duration).unwrap();
        assert_eq!(actual, position);
        let sample = decoder.unwrap().next().unwrap();
        assert!((sample - 0.5).abs() < 0.01);
    }
}
