use std::{
    env, fs,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    process::{self, Command, Stdio},
    sync::atomic::{AtomicBool, AtomicU64, Ordering},
    thread,
    time::{Duration, Instant},
};

use serde::Deserialize;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use unicode_normalization::UnicodeNormalization;

use super::lyrics::Lyrics;

const MAX_IMPORT_SIZE: u64 = 256 * 1024;
const MAX_RESPONSE_SIZE: u64 = 4 * 1024 * 1024;

fn data_dir() -> Option<PathBuf> {
    env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .map(|p| p.join("Shalala2"))
}

pub(super) fn automatic_lookup() -> bool {
    data_dir().is_none_or(|dir| {
        !dir.join("lyrics-offline").exists()
            && (dir.join("lyrics-online").exists()
                || !dir
                    .parent()
                    .is_some_and(|p| p.join("Shalala/lyrics-offline").exists()))
    })
}

pub(super) fn set_automatic_lookup(enabled: bool) -> io::Result<()> {
    let dir = data_dir().ok_or(io::ErrorKind::NotFound)?;
    let marker = dir.join("lyrics-offline");
    if enabled {
        fs::create_dir_all(&dir)?;
        fs::write(dir.join("lyrics-online"), [])?;
        match fs::remove_file(marker) {
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
            result => result,
        }
    } else {
        fs::create_dir_all(dir)?;
        fs::write(marker, "off")
    }
}

fn cache_path(key: &str) -> Option<PathBuf> {
    let digest = Sha256::digest(key.as_bytes());
    Some(data_dir()?.join("lyrics").join(format!("{digest:X}.json")))
}

pub(super) fn saved(key: &str) -> Value {
    cache_path(key)
        .and_then(|path| {
            read_bounded(&path, MAX_RESPONSE_SIZE).ok().or_else(|| {
                let old = data_dir()?
                    .parent()?
                    .join("Shalala/lyrics")
                    .join(path.file_name()?);
                read_bounded(&old, MAX_RESPONSE_SIZE).ok()
            })
        })
        .and_then(|bytes| serde_json::from_slice(&bytes).ok())
        .unwrap_or(Value::Null)
}

pub(super) fn save(key: &str, text: &str, translated: bool) -> io::Result<()> {
    static NEXT_TEMP_ID: AtomicU64 = AtomicU64::new(0);
    let path = cache_path(key).ok_or(io::ErrorKind::NotFound)?;
    fs::create_dir_all(path.parent().ok_or(io::ErrorKind::NotFound)?)?;
    let value = if translated {
        let existing = saved(key);
        match existing.get("lyrics").and_then(Value::as_str) {
            Some(original) => json!({"lyrics": original, "translation": text}),
            None => json!({"translation": text}),
        }
    } else {
        json!({"lyrics": text})
    };
    let id = NEXT_TEMP_ID.fetch_add(1, Ordering::Relaxed);
    let temporary = path.with_extension(format!("{}.{}.tmp", process::id(), id));
    let mut file = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(&temporary)?;
    let result = serde_json::to_writer(&mut file, &value).map_err(io::Error::other);
    drop(file);
    let result = result.and_then(|()| fs::rename(&temporary, path));
    if result.is_err() {
        let _ = fs::remove_file(temporary);
    }
    result
}

fn read_bounded(path: &Path, max: u64) -> io::Result<Vec<u8>> {
    let mut file = fs::File::open(path)?.take(max + 1);
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes)?;
    if bytes.len() as u64 > max {
        return Err(io::Error::from(io::ErrorKind::FileTooLarge).into());
    }
    Ok(bytes)
}

pub(super) fn read_text(path: &Path) -> io::Result<String> {
    let bytes = read_bounded(path, MAX_IMPORT_SIZE)?;
    for (bom, little_endian) in [([0xff, 0xfe], true), ([0xfe, 0xff], false)] {
        if let Some(body) = bytes.strip_prefix(&bom) {
            if body.len() % 2 != 0 {
                return Err(io::ErrorKind::InvalidData.into());
            }
            let units: Vec<_> = body
                .chunks_exact(2)
                .map(|pair| {
                    let pair = [pair[0], pair[1]];
                    if little_endian {
                        u16::from_le_bytes(pair)
                    } else {
                        u16::from_be_bytes(pair)
                    }
                })
                .collect();
            return String::from_utf16(&units).map_err(io::Error::other);
        }
    }
    String::from_utf8(bytes).map_err(io::Error::other)
}

pub(super) fn sidecar(path: &Path, extensions: &[&str]) -> Option<String> {
    extensions
        .iter()
        .find_map(|extension| read_text(&path.with_extension(extension)).ok())
}

#[derive(Default)]
pub(super) struct LocalTags {
    pub timed: Option<String>,
    pub plain: Option<String>,
    pub translation: Option<String>,
}

pub(super) fn local_tags(path: &Path) -> LocalTags {
    use lofty::{
        config::ParseOptions,
        file::TaggedFileExt,
        probe::Probe,
        tag::{ItemKey, TagType},
    };

    let audio = Probe::open(path).and_then(|probe| {
        probe
            .options(
                ParseOptions::new()
                    .read_properties(false)
                    .read_cover_art(false),
            )
            .read()
    });
    let Ok(audio) = audio else {
        return LocalTags::default();
    };
    let custom_field = |keys: &[&str]| {
        keys.iter().find_map(|key| {
            audio
                .tags()
                .iter()
                .flat_map(|tag| tag.items())
                .find_map(|item| {
                    if let ItemKey::Unknown(name) = item.key()
                        && name.eq_ignore_ascii_case(key)
                    {
                        item.value().text().filter(|text| !text.trim().is_empty())
                    } else {
                        None
                    }
                })
        })
    };
    let plain = audio
        .tags()
        .iter()
        .find_map(|tag| tag.get_string(&ItemKey::Lyrics))
        .or_else(|| custom_field(&["LYRICS", "UNSYNCEDLYRICS"]));
    LocalTags {
        timed: audio.tag(TagType::Id3v2).and_then(id3_timed_text),
        plain: plain.map(str::to_owned),
        translation: custom_field(&["LYRICS_TRANSLATION", "TRANSLATION", "LYRICS_RU"])
            .map(str::to_owned),
    }
}

fn id3_timed_text(tag: &lofty::tag::Tag) -> Option<String> {
    use lofty::id3::v2::{
        Frame, Id3v2Tag, SyncTextContentType, SynchronizedTextFrame, TimestampFormat,
    };
    use std::fmt::Write as _;

    let tag = Id3v2Tag::from(tag.clone());
    let synced = (&tag).into_iter().find_map(|frame| {
        let Frame::Binary(frame) = frame else {
            return None;
        };
        if frame.id().as_str() != "SYLT" || frame.data.len() as u64 > MAX_IMPORT_SIZE {
            return None;
        }
        let synced = SynchronizedTextFrame::parse(&frame.data, frame.flags()).ok()?;
        (synced.timestamp_format == TimestampFormat::MS
            && synced.content_type == SyncTextContentType::Lyrics)
            .then_some(synced)
    })?;
    let mut lrc = String::new();
    for (timestamp, text) in synced.content.into_iter().take(2000) {
        let minutes = timestamp / 60_000;
        let seconds = timestamp / 1000 % 60;
        let fraction = timestamp % 1000;
        let text = text.trim().replace(['\r', '\n'], " ");
        let _ = writeln!(lrc, "[{minutes:02}:{seconds:02}.{fraction:03}]{text}");
    }
    (!lrc.is_empty()).then_some(lrc)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    track_name: Option<String>,
    artist_name: Option<String>,
    album_name: Option<String>,
    duration: f32,
    plain_lyrics: Option<String>,
    synced_lyrics: Option<String>,
    instrumental: bool,
}

fn normalize(value: &str) -> String {
    value
        .nfkc()
        .filter(|ch| ch.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}

pub(super) fn same_words(first: &Lyrics, second: &Lyrics) -> bool {
    let words = |lyrics: &Lyrics| {
        lyrics
            .words()
            .map(normalize)
            .filter(|word| !word.is_empty())
            .collect::<Vec<_>>()
    };
    words(first) == words(second)
}

pub(super) fn lookup(
    artist: &str,
    title: &str,
    album: &str,
    seconds: f32,
) -> Result<Option<String>, Box<dyn std::error::Error>> {
    if artist.chars().count() > 240
        || title.chars().count() > 240
        || normalize(artist).is_empty()
        || normalize(title).is_empty()
    {
        return Ok(None);
    }
    let agent = ureq::AgentBuilder::new()
        .tls_connector(std::sync::Arc::new(native_tls::TlsConnector::new()?))
        .redirects(0)
        .timeout(Duration::from_secs(10))
        .user_agent(concat!(
            "Shalala/",
            env!("CARGO_PKG_VERSION"),
            " (https://preview.shalala.ru/player)"
        ))
        .build();
    let response = agent
        .get("https://lrclib.net/api/search")
        .query("artist_name", artist)
        .query("track_name", title)
        .call()?;
    if response.status() != 200 {
        return Err(io::Error::other("LRCLIB returned an unexpected status").into());
    }
    let mut bytes = Vec::new();
    response
        .into_reader()
        .take(MAX_RESPONSE_SIZE + 1)
        .read_to_end(&mut bytes)?;
    if bytes.len() as u64 > MAX_RESPONSE_SIZE {
        return Err(io::Error::from(io::ErrorKind::FileTooLarge).into());
    }
    let entries = serde_json::from_slice::<Vec<Entry>>(&bytes)?;
    Ok(select(entries, artist, title, album, seconds))
}

fn select(
    entries: Vec<Entry>,
    artist: &str,
    title: &str,
    album: &str,
    seconds: f32,
) -> Option<String> {
    let (artist, title, album) = (normalize(artist), normalize(title), normalize(album));
    let album_matches = |entry: &Entry| {
        !album.is_empty() && normalize(entry.album_name.as_deref().unwrap_or_default()) == album
    };
    let mut matches: Vec<_> = entries
        .into_iter()
        .filter(|entry| {
            !entry.instrumental
                && normalize(entry.artist_name.as_deref().unwrap_or_default()) == artist
                && normalize(entry.track_name.as_deref().unwrap_or_default()) == title
                && (seconds <= 0.0 || (entry.duration - seconds).abs() <= 2.5)
        })
        .collect();
    matches.sort_by(|first, second| {
        album_matches(second)
            .cmp(&album_matches(first))
            .then_with(|| {
                (first.duration - seconds)
                    .abs()
                    .total_cmp(&(second.duration - seconds).abs())
            })
    });
    if seconds <= 0.0 && matches.len() > 1 {
        matches.retain(album_matches);
        if matches.len() != 1 {
            return None;
        }
    }
    let valid = |text: &&String| text.len() <= 131_072 && !text.trim().is_empty();
    for entry in &matches {
        if let Some(text) = entry.synced_lyrics.as_ref().filter(valid) {
            let parsed = Lyrics::parse(text);
            if parsed.timed
                && parsed.words().next().is_some()
                && (seconds <= 0.0 || parsed.last_time() <= seconds + 3.0)
            {
                return Some(text.clone());
            }
        }
    }
    matches
        .into_iter()
        .filter_map(|entry| entry.plain_lyrics)
        .find(|text| valid(&text))
}

fn translation_dir() -> Option<PathBuf> {
    let exe = env::current_exe().ok();
    let launcher = env::var_os("SHALALA_BOOT_PATH").map(PathBuf::from);
    launcher
        .iter()
        .chain(exe.iter())
        .filter_map(|path| path.parent())
        .flat_map(|dir| [Some(dir), dir.parent()])
        .flatten()
        .map(|dir| dir.join("translation"))
        .find(|dir| {
            dir.join("translate.py").is_file() && dir.join("env/Scripts/python.exe").is_file()
        })
}

pub(super) fn translate(
    lines: Vec<String>,
    lang: &str,
    cancelled: &AtomicBool,
) -> io::Result<Vec<String>> {
    if lines.is_empty() || lines.len() > 600 || lines.iter().any(|line| line.chars().count() > 600)
    {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let count = lines.len();
    let dir = translation_dir().ok_or(io::ErrorKind::NotFound)?;
    let mut command = Command::new(dir.join("env/Scripts/python.exe"));
    command
        .arg("-I")
        .arg(dir.join("translate.py"))
        .current_dir(dir)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x0800_0000);
    }
    let payload =
        serde_json::to_vec(&json!({"lines": lines, "lang": lang})).map_err(io::Error::other)?;
    let mut child = command.spawn()?;
    let mut input = child.stdin.take().expect("piped stdin");
    let output = child.stdout.take().expect("piped stdout");
    let writer = thread::spawn(move || input.write_all(&payload));
    let reader = thread::spawn(move || {
        let mut bytes = Vec::new();
        output.take(MAX_RESPONSE_SIZE + 1).read_to_end(&mut bytes)?;
        Ok::<_, io::Error>(bytes)
    });
    let started = Instant::now();
    loop {
        if cancelled.load(Ordering::Relaxed) || started.elapsed() > Duration::from_secs(180) {
            let _ = child.kill();
            let _ = child.wait();
            return Err(io::ErrorKind::Interrupted.into());
        }
        match child.try_wait() {
            Ok(Some(status)) if status.success() => break,
            Ok(Some(_)) => return Err(io::Error::other("Translation process failed")),
            Ok(None) => thread::sleep(Duration::from_millis(100)),
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(error);
            }
        }
    }
    writer
        .join()
        .map_err(|_| io::Error::other("Translation input thread failed"))??;
    let bytes = reader
        .join()
        .map_err(|_| io::Error::other("Translation output thread failed"))??;
    if bytes.len() as u64 > MAX_RESPONSE_SIZE {
        return Err(io::Error::from(io::ErrorKind::FileTooLarge).into());
    }
    let translated = serde_json::from_slice::<Vec<String>>(&bytes).map_err(io::Error::other)?;
    if translated.len() != count && !(lang == "auto" && translated.is_empty()) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    Ok(translated)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn selects_matching_text_and_rejects_bad_duration() {
        let matching = serde_json::json!({
            "artistName": "Ｅxample", "trackName": "A demo", "albumName": "Demo album",
            "duration": 12, "plainLyrics": "Sample line", "syncedLyrics": "[00:02]Sample line",
            "instrumental": false,
        });
        let mut wrong = matching.clone();
        wrong["duration"] = json!(50);
        wrong["syncedLyrics"] = json!("[00:02]Different line");
        let matches = serde_json::from_value(json!([wrong, matching])).unwrap();
        assert_eq!(
            select(matches, "Example", "A demo", "Demo album", 12.0).as_deref(),
            Some("[00:02]Sample line")
        );
    }
}
