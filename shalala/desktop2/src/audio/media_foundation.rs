use std::ptr;
use std::sync::Arc;
use std::time::Duration;

use rodio::{Source, source::SeekError};
use windows::Win32::Media::MediaFoundation::*;
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize};
use windows::Win32::UI::Shell::SHCreateMemStream;
use windows::core::{HSTRING, Interface, PCWSTR};

use super::TrackInput;

const STREAM: u32 = MF_SOURCE_READER_FIRST_AUDIO_STREAM.0 as u32;

pub(super) fn decode(input: &TrackInput) -> Result<Pcm, String> {
    // All COM objects are created and released on the caller's thread.
    unsafe {
        let initialized = CoInitializeEx(None, COINIT_MULTITHREADED);
        if initialized.is_err() && initialized.0 as u32 != 0x80010106 {
            return Err(initialized.message());
        }
        let _com = ComGuard(initialized.is_ok());
        MFStartup(MF_VERSION, MFSTARTUP_FULL).map_err(|error| error.to_string())?;
        let _mf = MfGuard;
        let reader = match input {
            TrackInput::Path(path) => {
                let path = HSTRING::from(path.as_os_str());
                MFCreateSourceReaderFromURL(PCWSTR(path.as_ptr()), None)
                    .map_err(|error| error.to_string())?
            }
            TrackInput::Bytes(bytes) => {
                if bytes.len() > u32::MAX as usize {
                    return Err("Media Foundation input exceeds 4 GiB".to_owned());
                }
                let stream = SHCreateMemStream(Some(bytes))
                    .ok_or("Could not allocate Media Foundation input stream")?;
                let byte_stream =
                    MFCreateMFByteStreamOnStreamEx(&stream).map_err(|error| error.to_string())?;
                if let Ok(attributes) = byte_stream.cast::<IMFAttributes>() {
                    let mime = if bytes.starts_with(b"OggS") {
                        windows::core::w!("audio/ogg")
                    } else if bytes.starts_with(&[0x30, 0x26, 0xb2, 0x75]) {
                        windows::core::w!("audio/x-ms-wma")
                    } else {
                        PCWSTR::null()
                    };
                    if !mime.is_null() {
                        attributes
                            .SetString(&MF_BYTESTREAM_CONTENT_TYPE, mime)
                            .map_err(|error| error.to_string())?;
                    }
                }
                MFCreateSourceReaderFromByteStream(&byte_stream, None)
                    .map_err(|error| error.to_string())?
            }
            TrackInput::Native(pcm) => return Ok(pcm.clone()),
        };
        read_pcm(&reader)
    }
}

struct ComGuard(bool);

impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.0 {
            unsafe { CoUninitialize() };
        }
    }
}

struct MfGuard;

impl Drop for MfGuard {
    fn drop(&mut self) {
        let _ = unsafe { MFShutdown() };
    }
}

unsafe fn read_pcm(reader: &IMFSourceReader) -> Result<Pcm, String> {
    unsafe {
        reader
            .SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS.0 as u32, false)
            .map_err(|error| error.to_string())?;
        reader
            .SetStreamSelection(STREAM, true)
            .map_err(|error| error.to_string())?;
        let media_type = MFCreateMediaType().map_err(|error| error.to_string())?;
        media_type
            .SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)
            .map_err(|error| error.to_string())?;
        media_type
            .SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_Float)
            .map_err(|error| error.to_string())?;
        reader
            .SetCurrentMediaType(STREAM, None, &media_type)
            .map_err(|error| error.to_string())?;
        let media_type = reader
            .GetCurrentMediaType(STREAM)
            .map_err(|error| error.to_string())?;
        let channels = media_type
            .GetUINT32(&MF_MT_AUDIO_NUM_CHANNELS)
            .map_err(|error| error.to_string())?;
        let sample_rate = media_type
            .GetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND)
            .map_err(|error| error.to_string())?;
        let channels = u16::try_from(channels).map_err(|error| error.to_string())?;
        if channels == 0 || sample_rate == 0 {
            return Err("Invalid Media Foundation audio format".to_owned());
        }

        let mut pcm = Vec::new();
        loop {
            let mut flags = 0;
            let mut sample = None;
            reader
                .ReadSample(STREAM, 0, None, Some(&mut flags), None, Some(&mut sample))
                .map_err(|error| error.to_string())?;
            if flags & MF_SOURCE_READERF_ERROR.0 as u32 != 0 {
                return Err("Media Foundation read failed".to_owned());
            }
            if flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED.0 as u32 != 0 {
                return Err("Media Foundation audio format changed mid-stream".to_owned());
            }
            if let Some(sample) = sample {
                let buffer = sample
                    .ConvertToContiguousBuffer()
                    .map_err(|error| error.to_string())?;
                let mut data = ptr::null_mut();
                let mut len = 0;
                buffer
                    .Lock(&mut data, None, Some(&mut len))
                    .map_err(|error| error.to_string())?;
                if len > 0 && !data.is_null() {
                    let bytes = std::slice::from_raw_parts(data, len as usize);
                    pcm.extend(
                        bytes
                            .chunks_exact(4)
                            .map(|slice| f32::from_le_bytes(slice.try_into().unwrap())),
                    );
                }
                buffer.Unlock().map_err(|error| error.to_string())?;
            }
            if flags & MF_SOURCE_READERF_ENDOFSTREAM.0 as u32 != 0 {
                break;
            }
        }
        if pcm.is_empty() {
            return Err("Media Foundation returned no audio".to_owned());
        }
        Ok(Pcm {
            samples: Arc::new(pcm),
            channels,
            sample_rate,
            cursor: 0,
        })
    }
}

#[derive(Clone)]
pub(super) struct Pcm {
    samples: Arc<Vec<f32>>,
    channels: u16,
    sample_rate: u32,
    cursor: usize,
}

impl Iterator for Pcm {
    type Item = f32;

    fn next(&mut self) -> Option<f32> {
        let sample = *self.samples.get(self.cursor)?;
        self.cursor += 1;
        Some(sample)
    }
}

impl Source for Pcm {
    fn current_span_len(&self) -> Option<usize> {
        None
    }

    fn channels(&self) -> u16 {
        self.channels
    }

    fn sample_rate(&self) -> u32 {
        self.sample_rate
    }

    fn total_duration(&self) -> Option<Duration> {
        Some(Duration::from_secs_f64(
            (self.samples.len() / usize::from(self.channels)) as f64 / f64::from(self.sample_rate),
        ))
    }

    fn try_seek(&mut self, pos: Duration) -> Result<(), SeekError> {
        let frames = (pos.as_secs_f64() * f64::from(self.sample_rate)) as usize;
        self.cursor = frames
            .saturating_mul(usize::from(self.channels))
            .min(self.samples.len());
        Ok(())
    }
}
