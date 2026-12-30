use std::{
    collections::{HashMap, HashSet},
    fs::File,
    io::Read,
    path::Path,
    sync::{Arc, Mutex, MutexGuard},
    time::Duration,
};

use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use crate::Track;

mod remembered;

pub use remembered::{protect, unprotect};

const ORIGIN: &str = "https://preview.shalala.ru";
const LISTENER: &str = "/api/v1/listener/";
const SESSION: &str = "shalala_listener";
const CSRF_COOKIE: &str = "shalala_listener_csrf";
pub const SESSION_EXPIRED: &str = "Сеанс завершён. Войдите снова.";
const MAX_AUDIO: usize = 64 * 1024 * 1024;
const MAX_JSON: usize = 64 * 1024 * 1024;

#[derive(Clone)]
pub struct Cloud {
    agent: Result<ureq::Agent, String>,
    session: Arc<Mutex<Session>>,
}

#[derive(Default)]
struct Session {
    login: String,
    csrf_cookie: String,
    csrf: String,

    personal: HashMap<i64, Track>,
}

impl Default for Cloud {
    fn default() -> Self {
        Self::new()
    }
}

impl Cloud {
    pub fn new() -> Self {
        let agent = native_tls::TlsConnector::new()
            .map(|tls| {
                ureq::AgentBuilder::new()
                    .tls_connector(Arc::new(tls))
                    .redirects(0)
                    .timeout_connect(Duration::from_secs(8))
                    .timeout(Duration::from_secs(180))
                    .user_agent("ShalalaDesktop/2.0")
                    .build()
            })
            .map_err(|error| error.to_string());
        Self {
            agent,
            session: Arc::default(),
        }
    }

    fn session(&self) -> Result<MutexGuard<'_, Session>, String> {
        self.session.lock().map_err(|_| SESSION_EXPIRED.into())
    }

    pub fn remembered(&self) -> bool {
        remembered::exists()
    }

    pub fn restore(&self) -> Result<Value, String> {
        let mut session = self.session()?;
        let login = remembered::load()?;
        *session = Session {
            login,
            ..Session::default()
        };
        let state = match self.get_listener(&mut session, "state") {
            Ok(state) => state,
            Err(error) => {
                *session = Session::default();
                return Err(error);
            }
        };
        if !state["user"].is_object() {
            *session = Session::default();
            remembered::forget()?;
            return Err(SESSION_EXPIRED.into());
        }
        Ok(state)
    }

    pub fn authenticate(
        &self,
        action: &str,
        fields: Value,
        remember: bool,
    ) -> Result<Value, String> {
        if !matches!(
            action,
            "login" | "register" | "recover" | "activate" | "reset"
        ) {
            return Err("Неизвестная операция профиля.".into());
        }
        let mut session = self.session()?;
        let state = self.post_listener(&mut session, action, fields)?;
        if state["user"].is_object() {
            let outcome = if remember {
                remembered::save(&session.login)
            } else {
                remembered::forget()
            };
            if let Err(error) = outcome {
                let _ = self.post_listener(&mut session, "logout", json!({}));
                *session = Session::default();
                return Err(error);
            }
        }
        Ok(state)
    }

    pub fn logout(&self) -> Result<(), String> {
        let mut session = self.session()?;
        let local = remembered::forget();
        let remote = if session.login.is_empty() {
            Ok(())
        } else {
            self.post_listener(&mut session, "logout", json!({}))
                .map(|_| ())
        };
        *session = Session::default();
        local.and(remote)
    }

    pub fn picks(&self) -> Result<Value, String> {
        let mut session = self.session()?;
        let state = self.get_listener(&mut session, "picks")?;
        if state["user"].is_object() {
            Ok(state)
        } else {
            Err(SESSION_EXPIRED.into())
        }
    }

    pub fn favorite(&self, kind: &str, id: i64, liked: bool) -> Result<Value, String> {
        let mut session = self.session()?;
        self.post_listener(
            &mut session,
            "favorite",
            json!({"kind": kind, "catalog_id": id, "liked": liked}),
        )?;
        self.get_listener(&mut session, "picks")
    }

    pub fn playlists(&self) -> Result<Value, String> {
        let mut session = self.session()?;
        self.get_listener(&mut session, "playlists")
    }

    pub fn change(&self, values: Value) -> Result<Value, String> {
        let mut session = self.session()?;
        self.post_listener(&mut session, "playlist", values)
    }

    pub fn catalog(&self, query: &str) -> Result<Value, String> {
        if query.contains('#') {
            return Err("Некорректный запрос каталога.".into());
        }
        self.get_json(&format!("/player/catalog?{query}"))
    }

    pub fn search(&self, query: &str) -> Result<Value, String> {
        self.catalog(&format!("q={}", percent_encode(query)))
    }

    pub fn details(
        &self,
        kind: &str,
        id: i64,
        page: u32,
        disc: u32,
        letter: &str,
    ) -> Result<Value, String> {
        let mut data = self.catalog(&format!(
            "kind={}&id={id}&page={page}&discography={disc}&letter={}",
            percent_encode(kind),
            percent_encode(letter),
        ))?;
        if kind == "tracks" && data.is_object() {
            data["tracks"] = json!([{
                "id": id, "name": data["name"], "artists": data["artists"], "year": data["year"]
            }]);
        }
        Ok(data)
    }

    pub fn resolve(&self, entries: &[Value]) -> Result<HashMap<i64, Track>, String> {
        let mut playable = {
            let session = self.session()?;
            entries
                .iter()
                .filter_map(|item| {
                    let id = item["id"].as_i64()?;
                    Some((id, session.personal.get(&id)?.clone()))
                })
                .collect::<HashMap<_, _>>()
        };
        let ids: Vec<_> = entries
            .iter()
            .filter_map(|item| item["id"].as_i64())
            .collect::<HashSet<_>>()
            .into_iter()
            .filter(|id| (1..=9_999_999_999).contains(id) && !playable.contains_key(id))
            .collect();
        let mut available = HashSet::new();
        for group in ids.chunks(80) {
            let input = group
                .iter()
                .map(i64::to_string)
                .collect::<Vec<_>>()
                .join(",");
            let data = self.get_json(&format!("/api/v1/audio/availability?ids={input}"))?;
            let found = data["ids"]
                .as_array()
                .ok_or("Некорректный ответ о доступности каталога.")?;
            available.extend(found.iter().filter_map(Value::as_i64));
        }
        for item in entries {
            if let Some(id) = item["id"].as_i64().filter(|id| available.contains(id)) {
                playable
                    .entry(id)
                    .or_insert_with(|| catalog_track(id, item));
            }
        }
        Ok(playable)
    }

    pub fn library(&self) -> Result<Vec<Track>, String> {
        let mut session = self.session()?;
        let items = self.read_library(&mut session)?;
        let tracks: Vec<_> = items.iter().map(library_track).collect::<Result<_, _>>()?;
        session.personal.clear();
        for (item, track) in items.iter().zip(&tracks) {
            if let Some(id) = item["track"].as_i64().filter(|id| valid_track_id(*id)) {
                session.personal.entry(id).or_insert_with(|| track.clone());
            }
        }
        Ok(tracks)
    }

    pub fn track_info(&self, track: &Track) -> Result<Value, String> {
        let mut session = self.session()?;
        self.post_listener(
            &mut session,
            "track-info",
            json!({
                "audio": track.audio,
                "track": track.track,
                "title": track.title,
                "artist": track.artist,
                "album": track.album,
            }),
        )
    }

    pub fn resolve_file(&self, path: &Path) -> Result<Track, String> {
        let bytes = read_bounded(
            File::open(path).map_err(|error| error.to_string())?,
            MAX_AUDIO,
        )?;
        if bytes.is_empty() {
            return Err("Выберите непустой аудиофайл до 64 МБ.".into());
        }
        let digest = format!("{:x}", Sha256::digest(&bytes));
        let mut session = self.session()?;
        let matched = self.post_listener(&mut session, "match-audio", json!({"digest": digest}))?;
        if let Some(id) = matched["track"].as_i64().filter(|id| valid_track_id(*id)) {
            let mut track = Track {
                track: Some(id),
                title: file_title(path).into(),
                ..Track::default()
            };
            if let Ok(info) = self.post_listener(&mut session, "track-info", json!({"track": id})) {
                if let Some(title) = info["title"].as_str().filter(|title| !title.is_empty()) {
                    track.title = title.into();
                }
                track.artist = string(&info["artist"]);
                track.album = string(&info["album"]);
                track.year = year(&info);
            }
            return Ok(track);
        }
        if let Some(id) = matched["audio"].as_str() {
            return self
                .read_library(&mut session)?
                .iter()
                .find(|item| item["id"].as_str() == Some(id))
                .ok_or_else(|| "Аудиозапись недоступна.".to_string())
                .and_then(library_track);
        }
        self.upload_bytes(&mut session, path, &bytes)
    }

    pub fn bytes(&self, track: &Track) -> Result<Vec<u8>, String> {
        if !track.path.is_empty() {
            return std::fs::read(&track.path).map_err(|error| error.to_string());
        }
        if let Some(id) = track.track.filter(|id| valid_track_id(*id)) {
            let request = self.request("GET", &format!("/api/v1/audio/{id}"))?;
            return read_bounded(
                check_response(request.call(), false)?.into_reader(),
                MAX_AUDIO,
            );
        }
        if let Some(id) = track.audio.as_deref().filter(|id| valid_audio_id(id)) {
            let session = self.session()?;
            let request = self.request("GET", &format!("{LISTENER}listen?id={id}"))?;
            let result = with_cookies(&session, request).call();
            drop(session);
            return read_bounded(check_response(result, false)?.into_reader(), MAX_AUDIO);
        }
        Err("Аудиозапись недоступна.".into())
    }

    pub fn artwork(&self, kind: &str, id: i64) -> Result<Vec<u8>, String> {
        if !matches!(kind, "artists" | "albums") || !valid_track_id(id) {
            return Err("Обложка недоступна.".into());
        }
        let request = self.request("GET", &format!("/api/v1/artwork/{kind}/{id}"))?;
        let response = check_response(request.call(), false)?;
        if response.content_type() != "image/jpeg" {
            return Err("Обложка недоступна.".into());
        }
        read_bounded(response.into_reader(), 1024 * 1024)
    }

    fn read_library(&self, session: &mut Session) -> Result<Vec<Value>, String> {
        let mut data = self.get_listener(session, "music")?;
        if data["signedIn"].as_bool() != Some(true) {
            return Err(SESSION_EXPIRED.into());
        }
        match data["items"].take() {
            Value::Array(items) => Ok(items),
            _ => Err("Некорректный ответ фонотеки.".into()),
        }
    }

    fn upload_bytes(
        &self,
        session: &mut Session,
        path: &Path,
        bytes: &[u8],
    ) -> Result<Track, String> {
        self.ensure_csrf(session)?;
        let request = self.request("POST", &format!("{LISTENER}upload"))?;
        let response = signed_request(session, request)
            .set("Content-Type", "application/octet-stream")
            .set("X-Audio-Name", &percent_encode(file_title(path)))
            .send_bytes(bytes);
        let result = listener_json(session, response, false)?;
        let track = library_track(&result)?;
        if let Some(id) = result["track"].as_i64().filter(|id| valid_track_id(*id)) {
            session.personal.insert(id, track.clone());
        }
        Ok(track)
    }

    fn request(&self, method: &str, path: &str) -> Result<ureq::Request, String> {
        Ok(self
            .agent
            .as_ref()
            .map_err(Clone::clone)?
            .request(method, &format!("{ORIGIN}{path}")))
    }

    fn get_json(&self, path: &str) -> Result<Value, String> {
        decode_json(check_response(self.request("GET", path)?.call(), false)?)
    }

    fn get_listener(&self, session: &mut Session, action: &str) -> Result<Value, String> {
        let request = self.request("GET", &format!("{LISTENER}{action}"))?;
        let response = with_cookies(session, request).call();
        listener_json(session, response, false)
    }

    fn post_listener(
        &self,
        session: &mut Session,
        action: &str,
        payload: Value,
    ) -> Result<Value, String> {
        self.ensure_csrf(session)?;
        let request = self.request("POST", &format!("{LISTENER}{action}"))?;
        let response = signed_request(session, request).send_json(payload);
        listener_json(session, response, action == "login")
    }

    fn ensure_csrf(&self, session: &mut Session) -> Result<(), String> {
        if session.csrf.is_empty() || session.csrf_cookie.is_empty() {
            self.get_listener(session, "state")?;
        }
        if session.csrf.is_empty() || session.csrf_cookie.is_empty() {
            return Err("Сервер не подтвердил защиту запроса профиля.".into());
        }
        Ok(())
    }
}

fn with_cookies(session: &Session, request: ureq::Request) -> ureq::Request {
    let mut cookies = Vec::new();
    if !session.login.is_empty() {
        cookies.push(format!("{SESSION}={}", session.login));
    }
    if !session.csrf_cookie.is_empty() {
        cookies.push(format!("{CSRF_COOKIE}={}", session.csrf_cookie));
    }
    if cookies.is_empty() {
        request
    } else {
        request.set("Cookie", &cookies.join("; "))
    }
}

fn signed_request(session: &Session, request: ureq::Request) -> ureq::Request {
    with_cookies(session, request)
        .set("Origin", ORIGIN)
        .set("X-CSRFToken", &session.csrf)
}

fn listener_json(
    session: &mut Session,
    result: Result<ureq::Response, ureq::Error>,
    login: bool,
) -> Result<Value, String> {
    if let Ok(response) | Err(ureq::Error::Status(_, response)) = &result {
        for cookie in response.all("Set-Cookie") {
            let pair = cookie.split(';').next().unwrap_or_default();
            if let Some((name, value)) = pair.trim().split_once('=') {
                if !value.is_empty() && !valid_cookie(value) {
                    continue;
                }
                match name {
                    SESSION => session.login = value.into(),
                    CSRF_COOKIE => session.csrf_cookie = value.into(),
                    _ => {}
                }
            }
        }
    }
    let data = decode_json(check_response(result, login)?)?;
    if let Some(token) = data["csrf"].as_str().filter(|token| valid_cookie(token)) {
        session.csrf = token.into();
    }
    if let Some(user) = data.get("user") {
        if !user.is_object() {
            session.personal.clear();
        }
    }
    Ok(data)
}

fn check_response(
    result: Result<ureq::Response, ureq::Error>,
    login: bool,
) -> Result<ureq::Response, String> {
    match result {
        Ok(response) if (200..300).contains(&response.status()) => Ok(response),
        Ok(response) => Err(format!("Сервер вернул код {}.", response.status())),
        Err(ureq::Error::Status(401, _)) if !login => Err(SESSION_EXPIRED.into()),
        Err(ureq::Error::Status(code, response)) => {
            let data = decode_json(response).unwrap_or_default();
            Err(data["error"]
                .as_str()
                .filter(|msg| !msg.is_empty())
                .map(str::to_owned)
                .unwrap_or_else(|| format!("Сервер вернул код {code}.")))
        }
        Err(ureq::Error::Transport(error)) => {
            Err(format!("Не удалось подключиться к Shalala. {error}"))
        }
    }
}

fn decode_json(response: ureq::Response) -> Result<Value, String> {
    let bytes = read_bounded(response.into_reader(), MAX_JSON)?;
    serde_json::from_slice(&bytes).map_err(|_| "Некорректный ответ Shalala.".into())
}

fn read_bounded(reader: impl Read, max: usize) -> Result<Vec<u8>, String> {
    let mut bytes = Vec::new();
    reader
        .take(max as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(|error| error.to_string())?;
    if bytes.len() > max {
        return Err("Размер данных превышает допустимый предел.".into());
    }
    Ok(bytes)
}

fn valid_cookie(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 256
        && value
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-'))
}

fn valid_audio_id(id: &str) -> bool {
    id.len() == 36
        && id.bytes().enumerate().all(|(index, byte)| {
            if matches!(index, 8 | 13 | 18 | 23) {
                byte == b'-'
            } else {
                byte.is_ascii_hexdigit()
            }
        })
}

fn valid_track_id(id: i64) -> bool {
    (1..(1 << 53)).contains(&id)
}

fn percent_encode(input: &str) -> String {
    const HEX: &[u8] = b"0123456789ABCDEF";
    let mut result = String::new();
    for byte in input.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            result.push(char::from(byte));
        } else {
            result.push('%');
            result.push(char::from(HEX[usize::from(byte >> 4)]));
            result.push(char::from(HEX[usize::from(byte & 15)]));
        }
    }
    result
}

fn string(value: &Value) -> String {
    value.as_str().unwrap_or_default().into()
}

fn year(item: &Value) -> String {
    for key in ["year", "albumYear"] {
        let value = &item[key];
        if let Some(number) = value.as_i64() {
            return number.to_string();
        }
        if let Some(text) = value.as_str().filter(|text| !text.is_empty()) {
            return text.split('-').next().unwrap_or(text).into();
        }
    }
    String::new()
}

fn file_title(path: &Path) -> &str {
    path.file_stem()
        .and_then(|part| part.to_str())
        .unwrap_or("Трек")
}

fn catalog_track(id: i64, item: &Value) -> Track {
    let artist = item["artists"]
        .as_array()
        .map(|artists| {
            artists
                .iter()
                .filter_map(|artist| artist["name"].as_str())
                .collect::<Vec<_>>()
                .join(", ")
        })
        .unwrap_or_default();
    Track {
        track: Some(id),
        title: string(&item["name"]),
        artist,
        year: year(item),
        ..Track::default()
    }
}

fn library_track(item: &Value) -> Result<Track, String> {
    let audio = item["id"]
        .as_str()
        .filter(|id| valid_audio_id(id))
        .ok_or("Некорректный идентификатор аудиозаписи.")?;
    let track = if item["source"] == "catalog" {
        Some(
            item["track"]
                .as_i64()
                .filter(|id| valid_track_id(*id))
                .ok_or("Некорректный идентификатор трека.")?,
        )
    } else {
        None
    };
    let metadata = &item["metadata"];
    let name = item["name"]
        .as_str()
        .filter(|name| !name.is_empty())
        .unwrap_or("Трек");
    let mut title = metadata["title"]
        .as_str()
        .filter(|text| !text.is_empty())
        .unwrap_or(name);
    let mut artist = metadata["artist"].as_str().unwrap_or_default();
    if artist.is_empty() && title == name {
        if let Some((credit, song)) = [" — ", " - ", " – "]
            .into_iter()
            .find_map(|sep| name.split_once(sep))
        {
            if !credit.is_empty() && !song.is_empty() && credit.parse::<i64>().is_err() {
                artist = credit;
                title = song;
            }
        }
    }
    Ok(Track {
        track,
        audio: Some(audio.into()),
        title: title.into(),
        artist: artist.into(),
        album: string(&metadata["album"]),
        year: year(metadata),
        ..Track::default()
    })
}

#[cfg(test)]
mod tests {
    use super::{Cloud, library_track, percent_encode};
    use serde_json::json;

    #[test]
    fn cloud_can_be_shared_between_workers() {
        fn assert_traits<T: Clone + Send + Sync>() {}
        assert_traits::<Cloud>();
    }

    #[test]
    fn encodes_query_values_and_audio_names() {
        assert_eq!(percent_encode("Я & #?+"), "%D0%AF%20%26%20%23%3F%2B");
    }

    #[test]
    fn library_tracks_keep_private_ids_and_do_not_play_catalog_hints() {
        let id = "21aec1ef-b313-4ea6-9d8a-5e1faec39f32";
        let mut row = json!({
            "id": id, "source": "upload", "track": 123, "name": "Artist — Song",
            "metadata": {"album": "Demo", "year": "2023-02-10"}
        });
        let upload = library_track(&row).unwrap();
        assert_eq!(upload.audio.as_deref(), Some(id));
        assert_eq!(upload.track, None);
        assert!(upload.path.is_empty());
        assert_eq!(
            (upload.artist.as_str(), upload.title.as_str()),
            ("Artist", "Song")
        );
        assert_eq!(upload.year, "2023");

        row["source"] = json!("catalog");
        let catalog = library_track(&row).unwrap();
        assert_eq!(catalog.track, Some(123));
        assert_eq!(catalog.audio.as_deref(), Some(id));
    }
}
