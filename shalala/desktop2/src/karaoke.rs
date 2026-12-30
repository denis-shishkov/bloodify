mod integrations;
mod lyrics;

use std::{
    path::Path,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver, TryRecvError},
    },
    thread,
};

use eframe::egui;
use serde_json::Value;

use crate::Track;
use lyrics::{Line, Lyrics};

const INK: egui::Color32 = egui::Color32::from_rgb(250, 240, 243);
const MUTED: egui::Color32 = egui::Color32::from_rgb(207, 179, 194);
const ACCENT: egui::Color32 = egui::Color32::from_rgb(255, 155, 189);
const EDGE: egui::Color32 = egui::Color32::from_rgb(98, 57, 77);
const SELECTED: egui::Color32 = egui::Color32::from_rgb(53, 32, 50);

#[derive(Default)]
pub struct Karaoke {
    visible: bool,
    fullscreen: bool,
    toggle_requested: bool,
    auto_lookup: bool,
    startup: bool,
    title: String,
    artist: String,
    album: String,
    key: String,
    library: String,
    fallback_duration: f32,
    duration: f32,
    source: Lyrics,
    translation: Lyrics,
    rows: Vec<Line>,
    active: Option<usize>,
    scroll_to_active: bool,
    notice: String,
    attribution: String,
    machine_translated: bool,
    job: Option<Job>,
}

enum Outcome {
    Lookup(Result<Option<String>, ()>),
    Translation(Result<Vec<String>, ()>),
}

struct Job {
    receiver: Receiver<Outcome>,
    cancelled: Arc<AtomicBool>,
    searching: bool,
}

impl Drop for Job {
    fn drop(&mut self) {
        self.cancelled.store(true, Ordering::Relaxed);
    }
}

impl Karaoke {
    pub fn set_library(&mut self, email: &str) {
        self.library = email.to_owned();
    }

    pub fn open(&mut self, track: &Track, tags: &Value, duration: f32) {
        let tag = |key| {
            tags.get(key)
                .and_then(Value::as_str)
                .filter(|text| !text.trim().is_empty())
        };
        let track_key = if !track.path.is_empty() {
            track.path.clone()
        } else if let Some(path) = tag("path") {
            path.to_owned()
        } else if let Some(id) = &track.audio {
            format!("audio:{id}")
        } else if let Some(id) = track.track {
            format!("track:{id}")
        } else {
            format!("metadata:{}:{}:{}", track.artist, track.album, track.title)
        };
        let mut next = Self {
            visible: true,
            fullscreen: self.fullscreen,
            startup: true,
            auto_lookup: integrations::automatic_lookup(),
            title: tag("title").unwrap_or(&track.title).to_owned(),
            artist: tag("artist").unwrap_or(&track.artist).to_owned(),
            album: tag("album").unwrap_or(&track.album).to_owned(),
            key: format!("{}|{}", self.library, track_key),
            library: self.library.clone(),
            fallback_duration: tags
                .get("seconds")
                .and_then(|seconds| {
                    seconds
                        .as_f64()
                        .or_else(|| seconds.as_str()?.parse::<f64>().ok())
                })
                .map_or(0.0, |seconds| valid_duration(seconds as f32)),
            ..Self::default()
        };
        let saved = integrations::saved(&next.key);
        let saved_source = saved.get("lyrics").and_then(Value::as_str);
        let saved_translation = saved.get("translation").and_then(Value::as_str);
        let path = Path::new(&track.path);
        let is_local = path.is_file();
        let sidecar_source = is_local
            .then(|| integrations::sidecar(path, &["lrc", "txt"]))
            .flatten();
        let sidecar_translation = is_local
            .then(|| integrations::sidecar(path, &["ru.lrc", "ru.txt"]))
            .flatten();
        let local_tags = if is_local && saved_source.is_none() {
            integrations::local_tags(path)
        } else {
            integrations::LocalTags::default()
        };
        let source = saved_source
            .or_else(|| tag("syncedLyrics"))
            .or(local_tags.timed.as_deref())
            .or(sidecar_source.as_deref())
            .or_else(|| tag("lyrics"))
            .or(local_tags.plain.as_deref())
            .unwrap_or_default();
        let translation = saved_translation
            .or_else(|| {
                if saved_source.is_some() {
                    None
                } else {
                    sidecar_translation
                        .as_deref()
                        .or_else(|| tag("translation"))
                        .or(local_tags.translation.as_deref())
                }
            })
            .unwrap_or_default();
        next.source = Lyrics::parse(source);
        next.translation = Lyrics::parse(translation);
        next.rebuild(valid_duration(duration));
        *self = next;
    }

    pub fn take_toggle(&mut self) -> bool {
        std::mem::take(&mut self.toggle_requested)
    }

    pub fn show(&mut self, ctx: &egui::Context, position: f32, duration: f32) -> Option<f32> {
        if !self.visible {
            return None;
        }
        let duration = valid_duration(duration);
        if !self.source.timed && duration != self.duration {
            self.rebuild(duration);
        }
        if std::mem::take(&mut self.startup) {
            if self.auto_lookup && !self.source.timed {
                self.lookup(ctx, duration);
            } else {
                self.auto_translate(ctx);
            }
        }
        self.finish_job(ctx, duration);
        let active = self.rows.partition_point(|row| row.time <= position);
        let active = if self.source.timed || duration > 0.0 {
            active.checked_sub(1)
        } else {
            None
        };
        if active != self.active {
            self.active = active;
            self.scroll_to_active = true;
        }

        let viewport = egui::ViewportId::from_hash_of("karaoke");
        let fullscreen_before = self.fullscreen;
        let seek = ctx.show_viewport_immediate(
            viewport,
            egui::ViewportBuilder::default()
                .with_title("Караоке · Shalala")
                .with_inner_size([900.0, 680.0])
                .with_min_inner_size([540.0, 370.0]),
            |ctx, class| {
                if class == egui::ViewportClass::Embedded {
                    let mut visible = self.visible;
                    let content = egui::Window::new("Караоке · Shalala")
                        .open(&mut visible)
                        .default_size([850.0, 600.0])
                        .show(ctx, |ui| self.content(ui, position, duration));
                    self.visible = visible;
                    return content.and_then(|window| window.inner.flatten());
                }
                if ctx.input(|input| input.viewport().close_requested()) {
                    self.visible = false;
                    return None;
                }
                egui::CentralPanel::default()
                    .frame(
                        egui::Frame::new()
                            .fill(egui::Color32::from_rgb(40, 22, 38))
                            .inner_margin(24),
                    )
                    .show(ctx, |ui| self.content(ui, position, duration))
                    .inner
            },
        );
        if !self.visible {
            self.job = None;
            if self.fullscreen || fullscreen_before {
                ctx.send_viewport_cmd_to(viewport, egui::ViewportCommand::Fullscreen(false));
                if ctx.embed_viewports() {
                    ctx.send_viewport_cmd(egui::ViewportCommand::Fullscreen(false));
                }
            }
            self.fullscreen = false;
        }
        seek
    }

    fn content(&mut self, ui: &mut egui::Ui, position: f32, duration: f32) -> Option<f32> {
        let ctx = ui.ctx().clone();
        if ui.input(|input| {
            input.key_pressed(egui::Key::F11)
                || (self.fullscreen && input.key_pressed(egui::Key::Escape))
        }) {
            self.toggle_fullscreen(&ctx);
        }
        if ui.input(|input| {
            input.key_pressed(egui::Key::Space) && !input.key_released(egui::Key::Space)
        }) && ui.memory(|memory| memory.focused().is_none())
        {
            self.toggle_requested = true;
        }
        ui.heading(egui::RichText::new(&self.title).size(31.0).color(INK));
        if !self.artist.is_empty() {
            ui.label(egui::RichText::new(&self.artist).color(MUTED));
        }
        let origin = match (self.attribution.as_str(), self.machine_translated) {
            ("", false) => String::new(),
            (attribution, false) => attribution.to_owned(),
            ("", true) => "Машинный перевод".to_owned(),
            (attribution, true) => format!("{attribution} · Машинный перевод"),
        };
        if !origin.is_empty() {
            ui.label(egui::RichText::new(origin).color(ACCENT));
        }
        ui.add_space(12.0);

        egui::TopBottomPanel::bottom("karaoke_controls")
            .frame(egui::Frame::new())
            .show_inside(ui, |ui| {
                ui.add_space(12.0);
                ui.horizontal_wrapped(|ui| {
                    ui.label(
                        egui::RichText::new(format!("{} / {}", clock(position), clock(duration)))
                            .color(MUTED),
                    );
                    let notice = if !self.notice.is_empty() {
                        &self.notice
                    } else if self.source.is_empty() {
                        if self.translation.is_empty() {
                            ""
                        } else {
                            "Перевод загружен. Добавьте текст песни."
                        }
                    } else if self.source.timed {
                        "Нажмите на строку, чтобы перейти к ней"
                    } else if duration > 0.0 {
                        "Примерная синхронизация · нажмите на строку, чтобы перейти к ней"
                    } else {
                        "Примерная синхронизация появится, когда станет известна длительность"
                    };
                    if !notice.is_empty() {
                        ui.label(egui::RichText::new(notice).color(MUTED));
                    }
                });
                ui.horizontal_wrapped(|ui| self.buttons(ui, &ctx, duration));
            });

        egui::Frame::new()
            .fill(egui::Color32::from_rgb(23, 15, 27))
            .stroke(egui::Stroke::new(1.0_f32, EDGE))
            .corner_radius(14)
            .inner_margin(12)
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                let mut scroll = egui::ScrollArea::vertical()
                    .id_salt("karaoke_lines")
                    .auto_shrink([false, false]);
                if self.scroll_to_active && self.active.is_none() {
                    scroll = scroll.vertical_scroll_offset(0.0);
                    self.scroll_to_active = false;
                }
                scroll.show(ui, |ui| self.render_lines(ui, duration)).inner
            })
            .inner
    }

    fn render_lines(&mut self, ui: &mut egui::Ui, duration: f32) -> Option<f32> {
        if self.rows.is_empty() {
            ui.heading(egui::RichText::new("Добавьте текст песни").color(INK));
            ui.label(egui::RichText::new(
                "Откройте LRC с метками времени или обычный TXT. Перевод можно добавить отдельным файлом.",
            ).color(MUTED));
            return None;
        }
        let mut seek = None;
        let active_time = self.active.map(|index| self.rows[index].time);
        let center_active = std::mem::take(&mut self.scroll_to_active);
        for (index, row) in self.rows.iter().enumerate() {
            let selected = active_time == Some(row.time);
            let row_view = egui::Frame::new()
                .fill(if selected {
                    SELECTED
                } else {
                    egui::Color32::TRANSPARENT
                })
                .stroke(if selected {
                    egui::Stroke::new(1.0_f32, EDGE)
                } else {
                    egui::Stroke::NONE
                })
                .corner_radius(10)
                .inner_margin(12)
                .show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    let label = if row.text.is_empty() {
                        "♪"
                    } else {
                        row.text.as_str()
                    };
                    ui.add(
                        egui::Label::new(
                            egui::RichText::new(label).size(25.0).color(if selected {
                                INK
                            } else {
                                MUTED
                            }),
                        )
                        .wrap()
                        .selectable(false),
                    );
                    if !row.translation.is_empty() {
                        ui.add(
                            egui::Label::new(
                                egui::RichText::new(&row.translation)
                                    .size(16.0)
                                    .color(if selected { ACCENT } else { MUTED }),
                            )
                            .wrap()
                            .selectable(false),
                        );
                    }
                })
                .response;
            if (self.source.timed || duration > 0.0) && (duration <= 0.0 || row.time <= duration) {
                let click = ui
                    .interact(row_view.rect, ui.id().with(index), egui::Sense::click())
                    .on_hover_cursor(egui::CursorIcon::PointingHand);
                if click.clicked() {
                    seek = Some(row.time);
                }
            }
            if center_active && self.active == Some(index) {
                row_view.scroll_to_me(Some(egui::Align::Center));
            }
        }
        seek
    }

    fn buttons(&mut self, ui: &mut egui::Ui, ctx: &egui::Context, duration: f32) {
        if ui.button("Пауза / играть").clicked() {
            self.toggle_requested = true;
        }
        if ui.button("Открыть текст").clicked() {
            self.import(ctx, false, duration);
        }
        if ui.button("Открыть перевод").clicked() {
            self.import(ctx, true, duration);
        }
        let automatic = ui
            .checkbox(&mut self.auto_lookup, "Автопоиск в LRCLIB")
            .on_hover_text("При открытии караоке отправлять в LRCLIB исполнителя и название");
        if automatic.changed() {
            let preference_saved = integrations::set_automatic_lookup(self.auto_lookup).is_ok();
            if self.auto_lookup && !self.source.timed {
                self.lookup(ctx, duration);
            }
            if !self.auto_lookup && self.job.as_ref().is_some_and(|job| job.searching) {
                self.job = None;
                self.notice.clear();
            }
            if !preference_saved {
                self.notice = "Не удалось сохранить настройку автопоиска.".into();
            }
        }
        if !self.source.timed
            && ui
                .add_enabled(self.job.is_none(), egui::Button::new("Найти текст"))
                .clicked()
        {
            self.lookup(ctx, duration);
        }
        ui.add_enabled_ui(!self.source.is_empty() && self.job.is_none(), |ui| {
            ui.menu_button("Перевести на русский", |ui| {
                for (title, language) in [("С английского", "en"), ("С испанского", "es")]
                {
                    if ui.button(title).clicked() {
                        ui.close_menu();
                        self.translate(ctx, language);
                    }
                }
            });
        });
        if ui
            .button(if self.fullscreen {
                "Оконный режим"
            } else {
                "На весь экран"
            })
            .on_hover_text("F11")
            .clicked()
        {
            self.toggle_fullscreen(ctx);
        }
    }

    fn toggle_fullscreen(&mut self, ctx: &egui::Context) {
        self.fullscreen = !self.fullscreen;
        ctx.send_viewport_cmd(egui::ViewportCommand::Fullscreen(self.fullscreen));
    }

    fn rebuild(&mut self, duration: f32) {
        self.duration = duration;
        self.rows = self.source.with_translation(&self.translation, duration);
        self.scroll_to_active = true;
        self.active = None;
    }

    fn import(&mut self, ctx: &egui::Context, translated: bool, duration: f32) {
        let title = if translated {
            "Открыть перевод"
        } else {
            "Открыть текст песни"
        };
        let Some(path) = rfd::FileDialog::new()
            .set_title(title)
            .add_filter("Файлы текста", &["lrc", "txt"])
            .pick_file()
        else {
            return;
        };
        let text = match integrations::read_text(&path) {
            Ok(text) => text,
            Err(error) => {
                self.notice = if error.kind() == std::io::ErrorKind::FileTooLarge {
                    "Выберите текст до 256 КБ."
                } else {
                    "Не удалось открыть выбранный файл."
                }
                .into();
                return;
            }
        };
        let parsed = Lyrics::parse(&text);
        if parsed.is_empty() {
            self.notice = "В выбранном файле нет текста.".into();
            return;
        }

        self.job = None;
        self.notice.clear();
        self.machine_translated = false;
        if translated {
            self.translation = parsed;
        } else {
            self.source = parsed;
            self.translation = Lyrics::default();
            self.attribution.clear();
        }
        self.rebuild(duration);
        if integrations::save(&self.key, &text, translated).is_err() {
            self.notice = "Текст открыт. Не удалось сохранить его для следующего запуска.".into();
        } else if !translated {
            self.auto_translate(ctx);
        }
    }

    fn lookup(&mut self, ctx: &egui::Context, duration: f32) {
        if self.job.is_some() || self.source.timed {
            return;
        }
        if self.artist.trim().is_empty() || self.title.trim().is_empty() {
            self.notice = "Для поиска нужны исполнитель и название трека.".into();
            self.auto_translate(ctx);
            return;
        }
        let (artist, title, album) = (self.artist.clone(), self.title.clone(), self.album.clone());
        let seconds = if duration > 0.0 {
            duration
        } else {
            self.fallback_duration
        };
        self.notice = "Ищу текст с таймкодами в LRCLIB…".into();
        self.start_job(ctx, true, move |_| {
            Outcome::Lookup(integrations::lookup(&artist, &title, &album, seconds).map_err(|_| ()))
        });
    }

    fn auto_translate(&mut self, ctx: &egui::Context) {
        if !self.source.is_empty() && self.translation.is_empty() {
            self.translate(ctx, "auto");
        }
    }

    fn translate(&mut self, ctx: &egui::Context, language: &'static str) {
        if self.job.is_some() {
            return;
        }
        let lines: Vec<_> = self.source.words().map(str::to_owned).collect();
        if lines.is_empty() {
            return;
        }
        self.notice = "Перевожу на этом компьютере…".into();
        self.start_job(ctx, false, move |cancelled| {
            Outcome::Translation(
                integrations::translate(lines, language, cancelled).map_err(|_| ()),
            )
        });
    }

    fn start_job(
        &mut self,
        ctx: &egui::Context,
        searching: bool,
        work: impl FnOnce(&AtomicBool) -> Outcome + Send + 'static,
    ) {
        let (sender, receiver) = mpsc::channel();
        let cancelled = Arc::new(AtomicBool::new(false));
        let worker_cancelled = cancelled.clone();
        let ctx = ctx.clone();
        thread::spawn(move || {
            if sender.send(work(&worker_cancelled)).is_ok() {
                ctx.request_repaint_of(egui::ViewportId::ROOT);
            }
        });
        self.job = Some(Job {
            receiver,
            cancelled,
            searching,
        });
    }

    fn finish_job(&mut self, ctx: &egui::Context, duration: f32) {
        let Some(job) = &self.job else { return };
        let outcome = match job.receiver.try_recv() {
            Ok(outcome) => outcome,
            Err(TryRecvError::Empty) => return,
            Err(TryRecvError::Disconnected) if job.searching => Outcome::Lookup(Err(())),
            Err(TryRecvError::Disconnected) => Outcome::Translation(Err(())),
        };
        self.job = None;
        self.notice.clear();
        match outcome {
            Outcome::Lookup(result) => {
                match result {
                    Ok(text) => {
                        let found = Lyrics::parse(text.as_deref().unwrap_or_default());
                        let replace = if self.source.is_empty() {
                            !found.is_empty()
                        } else {
                            found.timed && integrations::same_words(&self.source, &found)
                        };
                        if replace {
                            self.attribution = if found.timed {
                                "Текст и таймкоды · LRCLIB"
                            } else {
                                "Текст · LRCLIB"
                            }
                            .into();
                            self.source = found;
                            self.rebuild(duration);
                        } else {
                            self.notice = if self.source.is_empty() {
                                "В LRCLIB нет подходящего текста."
                            } else {
                                "Подходящих таймкодов в LRCLIB нет."
                            }
                            .into();
                        }
                    }
                    Err(()) => {
                        self.notice = "LRCLIB сейчас недоступен. Повторите поиск позже.".into()
                    }
                }
                self.auto_translate(ctx);
            }
            Outcome::Translation(Ok(lines)) => {
                if !lines.is_empty() {
                    self.translation = Lyrics::parse(&lines.join("\n"));
                    self.machine_translated = true;
                    self.rebuild(duration);
                }
            }
            Outcome::Translation(Err(())) => {
                self.notice =
                    "Перевод недоступен. Проверьте локальные модели или откройте готовый перевод."
                        .into();
            }
        }
    }
}

fn valid_duration(seconds: f32) -> f32 {
    if seconds.is_finite() {
        seconds.max(0.0)
    } else {
        0.0
    }
}

fn clock(seconds: f32) -> String {
    let seconds = valid_duration(seconds) as u64;
    format!("{}:{:02}", seconds / 60, seconds % 60)
}
