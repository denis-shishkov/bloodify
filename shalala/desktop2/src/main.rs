#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
use serde::{Deserialize, Serialize};
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Track {
    pub path: String,
    pub title: String,
    pub artist: String,
    pub album: String,
    pub year: String,
    pub track: Option<i64>,
    pub audio: Option<String>,
}
use eframe::egui::*;
use serde_json::{Value, json};
use std::{
    path::PathBuf,
    sync::{Arc, mpsc},
    time::{Duration, Instant},
};
mod artwork;
mod audio;
mod browser;
mod cloud;
mod karaoke;
mod library;
mod panels;
mod ui;
use browser::Page;
use cloud::Cloud;
use library::{Library, Resume};
use ui::*;
fn text(v: &Value) -> String {
    v.as_str().unwrap_or("").to_string()
}
fn array(v: &Value) -> &[Value] {
    v.as_array().map(Vec::as_slice).unwrap_or_default()
}
impl Track {
    fn key(&self) -> Value {
        if let Some(id) = &self.audio {
            json!({"audio":id})
        } else {
            json!({"track":self.track})
        }
    }
    fn same(&self, other: &Self) -> bool {
        if self.path.is_empty() {
            self.key() == other.key()
        } else {
            self.path == other.path
        }
    }
}
type Callback = Box<dyn FnOnce(&mut Player) + Send>;
struct Player {
    ctx: Context,
    tx: mpsc::Sender<Callback>,
    rx: mpsc::Receiver<Callback>,
    api: Cloud,
    epoch: u64,
    user: Value,
    lists: Value,
    personal: Vec<Track>,
    library: Library,
    queue: Vec<Track>,
    index: usize,
    engine: Option<audio::Audio>,
    pending: bool,
    playing: bool,
    generation: u64,
    resume: f64,
    volume: f32,
    repeat: bool,
    shuffle: bool,
    history: Vec<usize>,
    seek: Option<f64>,
    page: Page,
    back: Vec<Page>,
    data: Value,
    rows: Arc<Vec<browser::Row>>,
    request: u64,
    busy: bool,
    query: String,
    search_after: Option<Instant>,
    status: String,
    until: Instant,
    modal: panels::Dialog,
    karaoke: karaoke::Karaoke,
    spectrum: bool,
    full: bool,
    drag: Option<usize>,
    target: Option<String>,
    art: artwork::Images,
    tags: Value,
    writing: bool,
    landing: bool,
    saved: Instant,
}
impl Player {
    fn new(cc: &eframe::CreationContext<'_>) -> Self {
        let ctx = cc.egui_ctx.clone();
        setup(&ctx);
        let (tx, rx) = mpsc::channel();
        let mut p = Self {
            ctx: ctx.clone(),
            tx,
            rx,
            api: Cloud::new(),
            epoch: 0,
            user: Value::Null,
            lists: Value::Null,
            personal: vec![],
            library: Library::load(),
            queue: vec![],
            index: 0,
            engine: None,
            pending: false,
            playing: false,
            generation: 0,
            resume: 0.,
            volume: 0.72,
            repeat: false,
            shuffle: false,
            history: vec![],
            seek: None,
            page: Page::Home,
            back: vec![],
            data: Value::Null,
            rows: Arc::default(),
            request: 0,
            busy: false,
            query: String::new(),
            search_after: None,
            status: String::new(),
            until: Instant::now(),
            modal: Default::default(),
            karaoke: Default::default(),
            spectrum: false,
            full: false,
            drag: None,
            target: None,
            art: artwork::Images::new(ctx),
            tags: Value::Null,
            writing: false,
            landing: true,
            saved: Instant::now(),
        };
        p.restore();
        #[cfg(debug_assertions)]
        if std::env::var_os("SHALALA_CAPTURE").is_some() {
            p.volume = 0.;
        }
        p.refresh();
        if p.api.remembered() {
            p.job(|c| c.restore(), |p, state| p.accept(state));
        }
        let files = std::env::args_os()
            .skip(1)
            .map(PathBuf::from)
            .filter(|p| p.exists())
            .collect::<Vec<_>>();
        if !files.is_empty() {
            p.import(files)
        }
        p
    }
    fn task<T: Send + 'static>(
        &self,
        job: impl FnOnce(Cloud) -> T + Send + 'static,
        apply: impl FnOnce(&mut Self, T) + Send + 'static,
    ) {
        let (c, tx, ctx, epoch) = (
            self.api.clone(),
            self.tx.clone(),
            self.ctx.clone(),
            self.epoch,
        );
        std::thread::spawn(move || {
            let r = job(c);
            let _ = tx.send(Box::new(move |p| {
                if p.epoch == epoch {
                    apply(p, r)
                }
            }));
            ctx.request_repaint();
        });
    }
    fn job<T: Send + 'static>(
        &self,
        job: impl FnOnce(Cloud) -> Result<T, String> + Send + 'static,
        apply: impl FnOnce(&mut Self, T) + Send + 'static,
    ) {
        self.task(job, move |p, r| match r {
            Ok(v) => apply(p, v),
            Err(e) => {
                if e == cloud::SESSION_EXPIRED && p.user.is_object() {
                    p.logout();
                }
                p.message(e)
            }
        })
    }
    fn message(&mut self, s: impl Into<String>) {
        self.status = s.into();
        self.until = Instant::now() + Duration::from_secs(6);
        self.ctx.request_repaint_after(Duration::from_secs(6))
    }
    fn current(&self) -> Option<&Track> {
        self.queue.get(self.index)
    }
    fn email(&self) -> String {
        text(&self.user["email"])
    }
    fn position(&self) -> f64 {
        self.engine
            .as_ref()
            .map(|a| a.position())
            .unwrap_or(self.resume)
    }
    fn duration(&self) -> f64 {
        self.engine
            .as_ref()
            .map(|a| a.duration())
            .unwrap_or_default()
    }
    fn persist(&self) {
        if self.queue.is_empty() {
            return;
        }
        Resume {
            queue: self.queue.clone(),
            index: self.index,
            seconds: self.position(),
            volume: self.volume,
            repeat: self.repeat,
            shuffle: self.shuffle,
        }
        .save(&self.email())
    }
    fn restore(&mut self) {
        if let Some(state) = Resume::load(&self.email()) {
            self.queue = state.queue;
            self.index = state.index;
            self.resume = state.seconds;
            self.volume = state.volume.clamp(0., 1.);
            self.repeat = state.repeat;
            self.shuffle = state.shuffle;
        }
    }
    fn clear_player(&mut self) {
        self.generation += 1;
        self.engine = None;
        self.playing = false;
        self.pending = false;
        self.queue.clear();
        self.history.clear();
        self.index = 0;
        self.resume = 0.;
        self.tags = Value::Null;
        self.karaoke = Default::default();
    }
    fn accept(&mut self, state: Value) {
        if !state["user"].is_object() {
            return;
        }
        let keep = self.playing || self.pending;
        self.persist();
        self.user = state["user"].clone();
        if !keep {
            self.clear_player();
            self.restore()
        }
        self.sync_profile();
    }
    fn sync_profile(&self) {
        self.job(
            |c| Ok((c.library()?, c.playlists()?, c.picks()?)),
            |p, (songs, lists, picks)| {
                p.personal = songs;
                p.lists = lists;
                if picks["user"].is_object() {
                    p.user = picks["user"].clone()
                }
                for t in &mut p.queue {
                    if t.audio.is_some() {
                        if let Some(latest) = p.personal.iter().find(|s| s.same(t)) {
                            *t = latest.clone()
                        }
                    }
                }
                p.refresh();
            },
        )
    }
    fn import(&mut self, files: Vec<PathBuf>) {
        self.message("Читаю аудиофайлы…");
        self.task(
            move |_| library::scan(files),
            |p, list| {
                if list.is_empty() {
                    p.message("Не найдены поддерживаемые аудиофайлы");
                    return;
                }
                p.library.add(&list);
                p.visit(Page::Library);
                p.start(list, 0);
            },
        )
    }
    fn start(&mut self, list: Vec<Track>, index: usize) {
        if list.is_empty() {
            return;
        }
        self.queue = list;
        self.index = index;
        self.history.clear();
        self.load(0.);
    }
    fn load(&mut self, pos: f64) {
        let Some(t) = self.current().cloned() else {
            return;
        };
        self.generation += 1;
        let id = self.generation;
        self.engine = None;
        self.resume = pos;
        self.pending = true;
        self.playing = true;
        self.seek = None;
        self.karaoke = Default::default();
        self.tags = Value::Null;
        let meta = t.clone();
        self.task(
            move |c| {
                if meta.path.is_empty() {
                    c.track_info(&meta).unwrap_or_default()
                } else {
                    library::local_tags(&meta)
                }
            },
            move |p, v| {
                if p.generation == id {
                    p.tags = v
                }
            },
        );
        self.task(
            move |c| {
                if t.path.is_empty() {
                    c.bytes(&t).map(Some)
                } else {
                    Ok(None)
                }
            },
            move |p, r| {
                if p.generation != id {
                    return;
                }
                p.pending = false;
                let result = r.and_then(|data| {
                    let mut a = audio::Audio::new()?;
                    a.volume(p.volume);
                    if let Some(bytes) = data {
                        a.open_bytes(bytes, pos)?
                    } else {
                        a.open_path(&p.queue[p.index].path, pos)?
                    }
                    if p.playing {
                        a.play()
                    }
                    Ok(a)
                });
                match result {
                    Ok(a) => {
                        p.engine = Some(a);
                        p.status.clear()
                    }
                    Err(e) => {
                        p.playing = false;
                        p.message(format!("Не удалось воспроизвести · {e}"))
                    }
                }
            },
        );
    }
    fn toggle(&mut self) {
        if let Some(a) = &self.engine {
            if self.playing {
                a.pause()
            } else {
                a.play()
            }
            self.playing = !self.playing
        } else if self.pending {
            self.playing = !self.playing
        } else if self.current().is_some() {
            self.load(self.resume)
        } else {
            self.play_rows(0)
        }
    }
    fn skip(&mut self, next: bool) {
        let n = self.queue.len();
        if n == 0 {
            return;
        }
        if next {
            self.history.push(self.index);
            let step = if self.shuffle && n > 1 {
                1 + std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .subsec_nanos() as usize
                    % (n - 1)
            } else {
                1
            };
            self.index = (self.index + step) % n;
        } else {
            self.index = self.history.pop().unwrap_or((self.index + n - 1) % n)
        }
        self.load(0.);
    }
    fn jump(&mut self, to: f64) {
        if let Some(a) = &mut self.engine {
            if let Err(e) = a.seek(to) {
                self.message(e)
            }
        } else {
            self.resume = to
        }
    }
}
impl eframe::App for Player {
    fn update(&mut self, ctx: &Context, _: &mut eframe::Frame) {
        while let Ok(f) = self.rx.try_recv() {
            f(self)
        }
        if self.playing && self.engine.as_ref().is_some_and(|a| a.ended()) {
            if self.repeat {
                self.load(0.)
            } else if self.index + 1 < self.queue.len() || self.shuffle {
                self.skip(true)
            } else {
                self.playing = false;
                self.engine = None;
                self.resume = 0.
            }
        }
        if self.playing {
            ctx.request_repaint_after(Duration::from_millis(if self.spectrum { 24 } else { 180 }));
            if self.saved.elapsed() > Duration::from_secs(20) {
                self.persist();
                self.saved = Instant::now()
            }
        }
        self.draw(ctx);
        #[cfg(debug_assertions)]
        if let Some(path) = std::env::var_os("SHALALA_CAPTURE") {
            if let Some(frame) = ctx.input(|i| {
                i.events.iter().find_map(|e| match e {
                    Event::Screenshot { image, .. } => Some(image.clone()),
                    _ => None,
                })
            }) {
                let bytes: Vec<_> = frame.pixels.iter().flat_map(|p| p.to_array()).collect();
                image::save_buffer(
                    path,
                    &bytes,
                    frame.width() as u32,
                    frame.height() as u32,
                    image::ColorType::Rgba8,
                )
                .unwrap();
                ctx.send_viewport_cmd(ViewportCommand::Close);
            } else if ctx.input(|i| i.time) > 1.0 {
                ctx.send_viewport_cmd(ViewportCommand::Screenshot(Default::default()));
            } else {
                ctx.request_repaint();
            }
        }
        self.dialog(ctx);
        if let Some(t) = self
            .karaoke
            .show(ctx, self.position() as f32, self.duration() as f32)
        {
            self.jump(t as f64)
        }
        if self.karaoke.take_toggle() {
            self.toggle()
        }
    }
    fn on_exit(&mut self, _: Option<&eframe::glow::Context>) {
        self.persist()
    }
}
fn main() -> eframe::Result {
    let icon =
        eframe::icon_data::from_png_bytes(include_bytes!("../../desktop/Shalala.png")).unwrap();
    let options = eframe::NativeOptions {
        viewport: ViewportBuilder::default()
            .with_inner_size([1210., 790.])
            .with_min_inner_size([900., 600.])
            .with_icon(icon),
        persist_window: false,
        ..Default::default()
    };
    eframe::run_native(
        "Shalala 2.0  ·  Alpha",
        options,
        Box::new(|cc| Ok(Box::new(Player::new(cc)))),
    )
}
