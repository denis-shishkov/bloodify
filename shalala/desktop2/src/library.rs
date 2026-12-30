use super::*;
use lofty::{prelude::*, probe::Probe};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

pub fn root() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("Shalala2")
}
#[derive(Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Library {
    pub files: Vec<Track>,
    pub likes: HashSet<String>,
}
impl Library {
    pub fn load() -> Self {
        if let Ok(bytes) = fs::read(root().join("library.json")) {
            return serde_json::from_slice(&bytes).unwrap_or_default();
        }
        let mut library = Self::default();
        if let Some(data) = root()
            .parent()
            .and_then(|p| fs::read(p.join("Shalala/library.json")).ok())
            .and_then(|b| serde_json::from_slice::<Value>(&b).ok())
        {
            for s in array(&data["Songs"]) {
                let path = text(&s["Path"]);
                if path.is_empty() || path.starts_with("http") {
                    continue;
                }
                library.files.push(Track {
                    path,
                    title: text(&s["Title"]),
                    artist: text(&s["Artist"]),
                    album: text(&s["Album"]),
                    year: text(&s["Year"]),
                    ..Default::default()
                });
            }
            library.likes = array(&data["Favorites"])
                .iter()
                .filter_map(|s| s.as_str().map(String::from))
                .collect();
        }
        library
    }
    pub fn save(&self) {
        if let Ok(data) = serde_json::to_vec(self) {
            write("library.json", data)
        }
    }
    pub fn add(&mut self, tracks: &[Track]) {
        let mut known: HashSet<_> = self.files.iter().map(|t| t.path.to_lowercase()).collect();
        self.files.extend(
            tracks
                .iter()
                .filter(|t| known.insert(t.path.to_lowercase()))
                .cloned(),
        );
        self.save();
    }
}
fn write(name: &str, bytes: Vec<u8>) {
    let dir = root();
    if fs::create_dir_all(&dir).is_err() {
        return;
    }
    let tmp = dir.join(format!("{}.{}.tmp", name, std::process::id()));
    if fs::write(&tmp, bytes).is_ok() {
        let _ = fs::rename(tmp, dir.join(name));
    }
}
#[derive(Serialize, Deserialize)]
pub struct Resume {
    pub queue: Vec<Track>,
    pub index: usize,
    pub seconds: f64,
    pub volume: f32,
    pub repeat: bool,
    pub shuffle: bool,
}
fn key(email: &str) -> (String, Vec<u8>) {
    let digest = Sha256::digest(format!("Shalala2/queue/{}", email.to_lowercase()));
    (format!("{digest:x}.bin"), digest.to_vec())
}
impl Resume {
    pub fn load(email: &str) -> Option<Self> {
        let (file, entropy) = key(email);
        let bytes = fs::read(root().join(file)).ok()?;
        let data = cloud::unprotect(&bytes, &entropy).ok()?;
        let q: Self = serde_json::from_slice(&data).ok()?;
        (q.index < q.queue.len() && q.seconds >= 0.0).then_some(q)
    }
    pub fn save(&self, email: &str) {
        let (name, entropy) = key(email);
        if let Ok(bytes) = serde_json::to_vec(self) {
            if let Ok(data) = cloud::protect(&bytes, &entropy) {
                write(&name, data)
            }
        }
    }
}

pub const FORMATS: [&str; 12] = [
    "opus", "wma", "mp3", "ogg", "wav", "flac", "m4a", "aac", "mp4", "oga", "aiff", "webm",
];
pub fn scan(paths: Vec<PathBuf>) -> Vec<Track> {
    fn walk(path: PathBuf, list: &mut Vec<PathBuf>, depth: u8) {
        if depth > 40 || path.is_symlink() || list.len() >= 50000 {
            return;
        }
        if path.is_dir() {
            if let Ok(entries) = fs::read_dir(path) {
                for item in entries.flatten() {
                    walk(item.path(), list, depth + 1)
                }
            }
        } else if path.is_file()
            && path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| FORMATS.contains(&e.to_lowercase().as_str()))
        {
            list.push(path)
        }
    }
    let mut list = vec![];
    for path in paths {
        walk(path, &mut list, 0)
    }
    list.sort();
    list.dedup();
    list.into_iter().map(|path| describe(&path)).collect()
}
fn clean(s: &str) -> String {
    static CLEAN: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r"(?i)(?:[\s\-–—]+[\[(]?(?:kissvk\.com|skysound\.cc|(?:96|128|160|192|224|256|320)\s*kbps)[\])]?)+$").unwrap()
    });
    CLEAN
        .replace_all(&s.replace('_', " "), "")
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
}
pub fn describe(path: &Path) -> Track {
    let name = clean(&path.file_stem().unwrap_or_default().to_string_lossy());
    let mut t = Track {
        path: path.to_string_lossy().to_string(),
        ..Default::default()
    };
    if let Ok(audio) = Probe::open(path).and_then(|p| p.read()) {
        if let Some(tag) = audio.primary_tag().or_else(|| audio.first_tag()) {
            t.title = tag.title().map(|v| clean(&v)).unwrap_or_default();
            t.artist = tag.artist().unwrap_or_default().trim().to_owned();
            t.album = tag.album().unwrap_or_default().to_string();
            t.year = tag.year().map(|v| v.to_string()).unwrap_or_default();
        }
    }
    if t.title.is_empty() || t.title == name {
        t.title = name.clone();
        if let Some((a, b)) = [" — ", " - ", " – "]
            .iter()
            .find_map(|sep| name.split_once(sep))
        {
            if !a.is_empty()
                && !b.is_empty()
                && a.parse::<u32>().is_err()
                && (t.artist.is_empty() || t.artist == a)
            {
                t.artist = a.into();
                t.title = b.into();
            }
        }
    }
    t
}
pub fn local_tags(t: &Track) -> Value {
    let mut v = json!({"artist":t.artist,"title":t.title,"year":t.year,"album":t.album});
    if let Ok(audio) = Probe::open(&t.path).and_then(|p| p.read()) {
        v["seconds"] = json!(audio.properties().duration().as_secs().to_string());
        for tag in audio.tags() {
            for (key, k) in [
                (ItemKey::Lyrics, "lyrics"),
                (ItemKey::Genre, "genre"),
                (ItemKey::Composer, "composer"),
                (ItemKey::AlbumArtist, "albumArtist"),
            ] {
                if let Some(field) = tag.get_string(&key) {
                    v[k] = json!(field)
                }
            }
            if let Some(pic) = tag
                .pictures()
                .first()
                .filter(|p| p.data().len() < 8 * 1024 * 1024)
            {
                use base64::Engine;
                v["cover"] = json!(format!(
                    "data:image/jpeg;base64,{}",
                    base64::engine::general_purpose::STANDARD.encode(pic.data())
                ))
            }
        }
    }
    v
}
#[test]
fn no_fake_artist() {
    let t = describe(Path::new("Artist - Name_320kbps.mp3"));
    assert_eq!(t.title, "Name");
    assert_eq!(t.artist, "Artist");
    assert_eq!(describe(Path::new("001.wav")).artist, "")
}
