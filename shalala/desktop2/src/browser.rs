use super::*;
#[derive(Clone, PartialEq, Debug)]
pub enum Page {
    Home,
    Library,
    Liked,
    Lists,
    Queue,
    Group(bool, String),
    List(String),
    Catalog(String, i64, String, u32, u32, String),
    Search(String),
    Picks(String),
    ArtistList(bool),
}
impl Page {
    pub fn catalog() -> Self {
        Self::Catalog(
            "home".into(),
            0,
            "Каталог Shalala".into(),
            1,
            1,
            String::new(),
        )
    }
    pub fn title(&self, p: &Player) -> String {
        match self {
            Self::Home => "Главная",
            Self::Library => "Моя фонотека",
            Self::Liked => "Избранное",
            Self::Lists => "Плейлисты",
            Self::Queue => "Очередь",
            Self::ArtistList(true) => "Исполнители",
            Self::ArtistList(false) => "Альбомы",
            Self::List(id) => return text(&p.playlist(id)["name"]),
            Self::Group(_, name) | Self::Catalog(_, _, name, ..) => name,
            Self::Picks(_) => "Рекомендации",
            Self::Search(_) => "Поиск",
        }
        .into()
    }
}
#[derive(Clone)]
pub struct Row {
    pub t: Track,
    pub playable: bool,
    pub note: String,
}
impl Row {
    pub fn new(t: Track) -> Self {
        Self {
            t,
            playable: true,
            note: String::new(),
        }
    }
}
fn catalog_song(item: &Value) -> Track {
    Track {
        track: item["id"].as_i64(),
        title: text(&item["name"]),
        artist: array(&item["artists"])
            .iter()
            .map(|a| text(&a["name"]))
            .collect::<Vec<_>>()
            .join(", "),
        year: item["year"]
            .as_i64()
            .map(|y| y.to_string())
            .unwrap_or_default(),
        ..Default::default()
    }
}
pub fn group(t: &Track, artist: bool) -> &str {
    if artist {
        if t.artist.is_empty() {
            "Без исполнителя"
        } else {
            &t.artist
        }
    } else {
        &t.album
    }
}
impl Player {
    pub fn playlist(&self, id: &str) -> &Value {
        array(&self.lists["playlists"])
            .iter()
            .find(|l| l["id"] == id)
            .unwrap_or(&Value::Null)
    }
    pub fn visit(&mut self, next: Page) {
        if self.page != next {
            if !matches!((&self.page, &next), (Page::Search(_), Page::Search(_))) {
                self.back.push(self.page.clone())
            }
            if self.back.len() > 48 {
                self.back.remove(0);
            }
        }
        self.navigate(next)
    }
    pub fn navigate(&mut self, next: Page) {
        self.query = match &next {
            Page::Search(q) => q.clone(),
            _ => String::new(),
        };
        self.search_after = None;
        self.drag = None;
        self.page = next;
        self.refresh();
        self.landing = true;
    }
    pub fn all(&self) -> impl Iterator<Item = &Track> {
        self.personal.iter().chain(self.library.files.iter())
    }
    pub fn likes(&self, kind: &str, id: i64) -> bool {
        array(&self.user["favorites"])
            .iter()
            .any(|a| a["kind"] == kind && a["catalog_id"] == id)
    }
    pub fn liked(&self, t: &Track) -> bool {
        if !t.path.is_empty() {
            self.library.likes.contains(&t.path)
        } else if let Some(id) = &t.audio {
            array(&self.lists["likedAudio"])
                .iter()
                .any(|a| a.as_str() == Some(id))
        } else {
            t.track.is_some_and(|id| self.likes("track", id))
        }
    }
    pub fn like(&mut self, t: &Track) {
        let liked = !self.liked(t);
        if !t.path.is_empty() {
            if liked {
                self.library.likes.insert(t.path.clone());
            } else {
                self.library.likes.remove(&t.path);
            }
            self.library.save();
            if self.page == Page::Liked {
                self.refresh()
            }
        } else if self.user.is_null() {
            self.login()
        } else if let Some(id) = &t.audio {
            self.change(json!({"op":"like","audio":id,"liked":liked}))
        } else if let Some(id) = t.track {
            self.favorite("track", id)
        }
    }
    pub fn favorite(&mut self, kind: &'static str, id: i64) {
        if self.user.is_null() {
            self.login();
            return;
        }
        let liked = !self.likes(kind, id);
        self.job(
            move |c| c.favorite(kind, id, liked),
            |p, v| {
                p.user = v["user"].clone();
                if matches!(p.page, Page::Liked | Page::Picks(_)) {
                    p.refresh()
                }
            },
        );
    }
    pub fn change(&mut self, op: Value) {
        if self.writing {
            return;
        }
        self.writing = true;
        self.task(
            move |c| c.change(op),
            |p, res| {
                p.writing = false;
                match res {
                    Ok(v) => {
                        p.lists = v;
                        p.message("Сохранено в Shalala");
                        if matches!(p.page, Page::List(_) | Page::Lists | Page::Liked) {
                            p.refresh()
                        }
                    }
                    Err(e) => p.message(e),
                }
            },
        )
    }
    pub fn play_rows(&mut self, index: usize) {
        let pos = self.rows.iter().take(index).filter(|r| r.playable).count();
        let list = self
            .rows
            .iter()
            .filter(|r| r.playable)
            .map(|r| r.t.clone())
            .collect::<Vec<_>>();
        if pos < list.len() {
            self.start(list, pos)
        }
    }
    pub fn refresh(&mut self) {
        self.request += 1;
        let id = self.request;
        self.busy = false;
        self.data = Value::Null;
        let mut rows = Vec::new();
        let mut remote = Value::Null;
        let mut playlist = None;
        match &self.page {
            Page::Home => rows.extend(self.all().take(16).cloned().map(Row::new)),
            Page::Library => rows.extend(self.all().cloned().map(Row::new)),
            Page::Group(a, name) => rows.extend(
                self.all()
                    .filter(|t| group(t, *a) == name)
                    .cloned()
                    .map(Row::new),
            ),
            Page::Queue => rows.extend(self.queue.iter().cloned().map(Row::new)),
            Page::Search(q) => {
                let q = q.to_lowercase();
                rows.extend(
                    self.all()
                        .filter(|t| {
                            format!("{} {} {}", t.artist, t.title, t.album)
                                .to_lowercase()
                                .contains(&q)
                        })
                        .cloned()
                        .map(Row::new),
                );
            }
            Page::List(key) => {
                let items = array(&self.playlist(key)["items"]);
                let tracks=items.iter().filter(|i|i["track"].is_number()).map(|i|json!({"id":i["track"],"name":i["name"],"artists":[{"name":i["artist"]}]})).collect::<Vec<_>>();
                remote = json!({"tracks":tracks});
                playlist = Some(items.to_vec());
            }
            Page::Liked => {
                rows.extend(self.all().filter(|t| self.liked(t)).cloned().map(Row::new));
                let mut artists = vec![];
                let mut tracks = vec![];
                for f in array(&self.user["favorites"]) {
                    if !f["item"].is_object() {
                        continue;
                    }
                    if f["kind"] == "artist" {
                        artists.push(f["item"].clone())
                    } else {
                        tracks.push(f["item"].clone())
                    }
                }
                remote = json!({"artists":artists,"tracks":tracks});
            }
            Page::Picks(mode) => {
                let mut picks = vec![];
                for x in array(&self.user["picks"][mode]) {
                    let mut t = x["item"].clone();
                    if t.is_object() {
                        t["reason"] = x["reason"].clone();
                        picks.push(t)
                    }
                }
                if picks.is_empty() {
                    remote = json!({"artists":self.user["suggestions"]})
                } else {
                    remote = json!({"tracks":picks})
                }
            }
            _ => {}
        }
        self.rows = Arc::new(rows);
        if remote.is_null() && !matches!(self.page, Page::Search(_) | Page::Catalog(..)) {
            return;
        }
        self.busy = true;
        let page = self.page.clone();
        self.task(
            move |c| -> Result<_, String> {
                let v = match page {
                    Page::Search(q) => c.search(&q)?,
                    Page::Catalog(kind, id, _, page, disc, letter) => {
                        c.details(&kind, id, page, disc, &letter)?
                    }
                    _ => remote,
                };
                let allowed = c.resolve(array(&v["tracks"]))?;
                Ok((v, allowed))
            },
            move |p, result| {
                if p.request != id {
                    return;
                }
                p.busy = false;
                let (v, allowed) = match result {
                    Ok(x) => x,
                    Err(e) => {
                        p.message(e);
                        return;
                    }
                };
                let mut list = (*p.rows).clone();
                let resolve = |t: &Track| {
                    p.personal
                        .iter()
                        .find(|x| {
                            (t.audio.is_some() && x.audio == t.audio)
                                || (t.track.is_some() && x.track == t.track)
                        })
                        .cloned()
                        .or_else(|| t.track.and_then(|id| allowed.get(&id).cloned()))
                };
                if let Some(items) = playlist {
                    for i in items {
                        let t = Track {
                            title: text(&i["name"]),
                            artist: text(&i["artist"]),
                            track: i["track"].as_i64(),
                            audio: i["audio"].as_str().map(String::from),
                            ..Default::default()
                        };
                        let found = resolve(&t);
                        list.push(Row {
                            playable: found.is_some(),
                            t: found.unwrap_or(t),
                            note: String::new(),
                        });
                    }
                } else {
                    for item in array(&v["tracks"]) {
                        let t = catalog_song(item);
                        let found = resolve(&t);
                        if let Some(f) = &found {
                            if list.iter().any(|r| r.t.same(f)) {
                                continue;
                            }
                        }
                        list.push(Row {
                            playable: found.is_some(),
                            t: found.unwrap_or(t),
                            note: text(&item["reason"]),
                        });
                    }
                }
                p.rows = Arc::new(list);
                p.data = v;
            },
        );
    }
}
