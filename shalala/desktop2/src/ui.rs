use super::*;
use panels::Dialog;
pub fn rgb(n: u32) -> Color32 {
    Color32::from_rgb((n >> 16) as u8, (n >> 8) as u8, n as u8)
}
const RED: u32 = 0xe42250;
const HOT: u32 = 0xff6583;
const DIM: u32 = 0xb3a7af;
pub fn setup(ctx: &Context) {
    let mut f = FontDefinitions::default();
    for (i, font) in ["segoeui", "seguisym"].iter().enumerate() {
        if let Ok(bytes) = std::fs::read(format!("C:/Windows/Fonts/{font}.ttf")) {
            f.font_data
                .insert(font.to_string(), FontData::from_owned(bytes).into());
            f.families
                .get_mut(&FontFamily::Proportional)
                .unwrap()
                .insert(i.min(1), font.to_string());
        }
    }
    ctx.set_fonts(f);
    let mut s = Style::default();
    s.visuals = Visuals::dark();
    s.visuals.panel_fill = rgb(0x151217);
    s.visuals.window_fill = rgb(0x242027);
    s.visuals.override_text_color = Some(rgb(0xfaf5f8));
    s.visuals.selection.bg_fill = rgb(RED);
    s.visuals.widgets.inactive.weak_bg_fill = rgb(0x332c35);
    s.visuals.widgets.hovered.weak_bg_fill = rgb(0x543442);
    s.visuals.widgets.active.bg_fill = rgb(RED);
    s.visuals.widgets.hovered.bg_fill = rgb(HOT);
    s.spacing.button_padding = vec2(11., 6.);
    s.spacing.item_spacing = vec2(7., 6.);
    for t in [TextStyle::Button, TextStyle::Body] {
        s.text_styles.insert(t, FontId::proportional(15.));
    }
    ctx.set_theme(Theme::Dark);
    ctx.set_style_of(Theme::Dark, s.clone());
    ctx.set_style_of(Theme::Light, s)
}
pub fn primary(ui: &mut Ui, s: &str) -> bool {
    ui.add(
        Button::new(RichText::new(s).strong().color(Color32::WHITE))
            .fill(rgb(RED))
            .corner_radius(8),
    )
    .clicked()
}
fn time(v: f64) -> String {
    let s = v as u64;
    format!("{}:{:02}", s / 60, s % 60)
}
fn label(ui: &mut Ui, s: &str) {
    ui.label(RichText::new(s).color(rgb(DIM)).size(13.));
}
fn panel(c: u32, m: i8) -> Frame {
    Frame::new().fill(rgb(c)).inner_margin(m)
}
fn icon(ui: &mut Ui, s: &str, tip: &str, on: bool) -> bool {
    ui.add(
        Button::new(
            RichText::new(s)
                .size(19.)
                .color(rgb(if on { HOT } else { 0xeee7ed })),
        )
        .frame(false)
        .min_size(vec2(26., 30.)),
    )
    .on_hover_text(tip)
    .clicked()
}
pub fn files() -> Vec<PathBuf> {
    rfd::FileDialog::new()
        .add_filter("Музыка", &library::FORMATS)
        .pick_files()
        .unwrap_or_default()
}
impl Player {
    fn open_files(&mut self, folder: bool) {
        let v = if folder {
            rfd::FileDialog::new().pick_folder().into_iter().collect()
        } else {
            files()
        };
        if !v.is_empty() {
            self.import(v)
        }
    }
    pub fn draw(&mut self, ctx: &Context) {
        let free = matches!(self.modal, Dialog::None) && !ctx.wants_keyboard_input();
        if free {
            if ctx.input(|i| i.key_pressed(Key::Space)) {
                self.toggle()
            }
            if ctx.input(|i| i.key_pressed(Key::F11)) {
                self.spectrum = true;
                self.full = !self.full;
                ctx.send_viewport_cmd(ViewportCommand::Fullscreen(self.full))
            }
            if ctx.input(|i| i.key_pressed(Key::Escape)) {
                self.exit_visual()
            }
            let paths: Vec<_> = ctx.input(|i| {
                i.raw
                    .dropped_files
                    .iter()
                    .filter_map(|x| x.path.clone())
                    .collect()
            });
            if !paths.is_empty() {
                if let Page::List(id) = &self.page {
                    self.modal = Dialog::Upload(id.clone(), paths)
                } else {
                    self.import(paths)
                }
            }
        }
        TopBottomPanel::bottom("transport")
            .exact_height(94.)
            .frame(panel(0x211c23, 12))
            .show(ctx, |ui| self.transport(ui));
        if self.spectrum {
            CentralPanel::default().show(ctx, |ui| {
                ui.horizontal(|ui| {
                    if ui.button("‹   К музыке").clicked() {
                        self.exit_visual()
                    }
                    label(ui, "F11   На весь экран");
                });
                let r = ui.available_rect_before_wrap().shrink(32.);
                let bars = self
                    .engine
                    .as_ref()
                    .map(|a| a.spectrum())
                    .unwrap_or([0.; 64]);
                for (i, b) in bars.iter().enumerate() {
                    let w = r.width() / 64.;
                    let h = 3. + b.clamp(0., 1.) * r.height() * 0.43;
                    ui.painter().rect_filled(
                        Rect::from_center_size(
                            pos2(r.left() + w * (i as f32 + 0.5), r.center().y),
                            vec2(w * 0.72, h * 2.),
                        ),
                        4,
                        rgb(0xff365c + i as u32 * 0x0102),
                    );
                }
            });
            return;
        }
        SidePanel::left("nav")
            .exact_width(206.)
            .resizable(false)
            .frame(panel(0x0f0d11, 15))
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    ui.add(Image::new(&self.art.logo).fit_to_exact_size(vec2(34., 34.)));
                    ui.label(RichText::new("Shalala").strong().size(25.));
                });
                ui.add_space(19.);
                for (i, (s, page)) in [
                    ("⌂    Главная", Page::Home),
                    ("◎    Каталог Shalala", Page::catalog()),
                    ("✧    Рекомендации", Page::Picks("mix".into())),
                    ("♡    Избранное", Page::Liked),
                    ("♫    Моя фонотека", Page::Library),
                    ("☷    Плейлисты", Page::Lists),
                    ("☰    Очередь", Page::Queue),
                ]
                .into_iter()
                .enumerate()
                {
                    if i == 3 {
                        ui.add_space(10.);
                        label(ui, "МОЯ МУЗЫКА")
                    }
                    let active = page == self.page
                        || matches!(
                            (&page, &self.page),
                            (Page::Catalog(..), Page::Catalog(..))
                                | (Page::Picks(_), Page::Picks(_))
                                | (Page::Lists, Page::List(_))
                        );
                    let (rect, resp) =
                        ui.allocate_exact_size(vec2(ui.available_width(), 34.), Sense::click());
                    if active || resp.hovered() {
                        ui.painter().rect_filled(
                            rect,
                            7,
                            rgb(if active { 0x502234 } else { 0x2b222b }),
                        );
                    }
                    let (icon, title) = s.split_once("    ").unwrap_or(("", s));
                    ui.painter().text(
                        rect.left_center() + vec2(17., 0.),
                        Align2::CENTER_CENTER,
                        icon,
                        FontId::proportional(17.),
                        rgb(if active { HOT } else { DIM }),
                    );
                    ui.painter().text(
                        rect.left_center() + vec2(34., 0.),
                        Align2::LEFT_CENTER,
                        title,
                        FontId::proportional(15.),
                        rgb(0xfffaff),
                    );
                    if resp.on_hover_cursor(CursorIcon::PointingHand).clicked() {
                        self.visit(page)
                    }
                }
                ui.separator();
                if ui.button("+   Открыть файлы").clicked() {
                    self.open_files(false)
                }
                if ui.button("+   Открыть папку").clicked() {
                    self.open_files(true)
                }
                ui.with_layout(Layout::bottom_up(Align::LEFT), |ui| {
                    if ui.small_button("Что нового   ·   2.0 α").clicked() {
                        self.modal = Dialog::About
                    }
                });
            });
        CentralPanel::default()
            .frame(panel(0x171419, 20))
            .show(ctx, |ui| {
                ui.horizontal(|ui| {
                    if ui
                        .add_enabled(!self.back.is_empty(), Button::new(" ‹ "))
                        .clicked()
                    {
                        if let Some(page) = self.back.pop() {
                            self.navigate(page)
                        }
                    }
                    let r = ui.add_sized(
                        [ui.available_width() - 175., 34.],
                        TextEdit::singleline(&mut self.query)
                            .hint_text("Поиск по фонотеке и каталогу       Ctrl + K")
                            .margin(vec2(12., 7.)),
                    );
                    if ctx.input(|i| i.modifiers.ctrl && i.key_pressed(Key::K)) {
                        r.request_focus()
                    }
                    if r.changed() {
                        self.search_after = Some(Instant::now() + Duration::from_millis(330));
                        ctx.request_repaint_after(Duration::from_millis(345))
                    }
                    if self.search_after.is_some_and(|x| Instant::now() >= x) {
                        let q = self.query.trim().to_owned();
                        self.search_after = None;
                        if !q.is_empty() {
                            self.visit(Page::Search(q))
                        } else if matches!(self.page, Page::Search(_)) {
                            let page = self.back.pop().unwrap_or(Page::Home);
                            self.navigate(page)
                        }
                    }
                    if self.busy || self.writing {
                        ui.spinner();
                    }
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        if self.user.is_null() {
                            if primary(ui, "Войти") {
                                self.login()
                            }
                        } else if ui
                            .add(Button::new(text(&self.user["name"])).truncate())
                            .clicked()
                        {
                            self.modal = Dialog::Profile
                        }
                    });
                });
                ui.add_space(13.);
                if Instant::now() < self.until && !self.status.is_empty() {
                    ui.colored_label(rgb(0xffb3bc), &self.status);
                }
                if let Some(id) = self.target.clone() {
                    ui.horizontal(|ui| {
                        ui.label(format!(
                            "Добавляем в «{}»",
                            text(&self.playlist(&id)["name"])
                        ));
                        if primary(ui, "Готово") {
                            self.target = None;
                            self.visit(Page::List(id))
                        }
                    });
                }
                let mut area = ScrollArea::vertical()
                    .auto_shrink([false, false])
                    .id_salt("body");
                if self.landing {
                    area = area.vertical_scroll_offset(0.);
                    self.landing = false
                }
                area.show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    self.content(ui);
                });
            });
    }
    fn exit_visual(&mut self) {
        self.spectrum = false;
        if self.full {
            self.full = false;
            self.ctx
                .send_viewport_cmd(ViewportCommand::Fullscreen(false))
        }
    }
    fn transport(&mut self, ui: &mut Ui) {
        let cur = self.current().cloned();
        ui.horizontal(|ui| {
            let w = ui.available_width();
            ui.allocate_ui_with_layout(
                vec2(w * 0.29, 66.),
                Layout::left_to_right(Align::Center),
                |ui| {
                    ui.set_min_width(w * 0.29);
                    let (r, resp) = ui.allocate_exact_size(vec2(58., 58.), Sense::click());
                    if let Some(t) = &cur {
                        let art = self.tags["cover"]
                            .as_str()
                            .filter(|s| !s.is_empty())
                            .or(self.tags["releaseArt"].as_str())
                            .unwrap_or("");
                        self.art.paint(
                            ui,
                            r,
                            &format!("now-{}-{}", self.generation, art.len()),
                            art,
                            false,
                        );
                        if resp.clicked() {
                            self.info(t.clone())
                        }
                        ui.vertical(|ui| {
                            ui.add_space(6.);
                            ui.add(Label::new(RichText::new(&t.title).strong()).truncate());
                            ui.add(Label::new(RichText::new(&t.artist).color(rgb(DIM))).truncate());
                        });
                    } else {
                        Image::new(&self.art.logo).paint_at(ui, r);
                        ui.label("Shalala");
                    }
                },
            );
            ui.allocate_ui_with_layout(vec2(w * 0.42, 68.), Layout::top_down(Align::Min), |ui| {
                ui.horizontal(|ui| {
                    ui.add_space((w * 0.21 - 113.).max(0.));
                    if icon(ui, "⤨", "Перемешать", self.shuffle) {
                        self.shuffle = !self.shuffle
                    }
                    if icon(ui, "|◀", "Предыдущий", false) {
                        self.skip(false)
                    }
                    if primary(
                        ui,
                        if self.pending {
                            "…"
                        } else if self.playing {
                            "❚❚"
                        } else {
                            " ▶ "
                        },
                    ) {
                        self.toggle()
                    }
                    if icon(ui, "▶|", "Следующий", false) {
                        self.skip(true)
                    }
                    if icon(ui, "↻", "Повтор трека", self.repeat) {
                        self.repeat = !self.repeat
                    }
                });
                ui.horizontal(|ui| {
                    let d = self.duration();
                    let mut x = self.seek.unwrap_or_else(|| self.position());
                    label(ui, &time(x));
                    ui.spacing_mut().slider_width = w * 0.42 - 100.;
                    let r = ui.add_enabled(
                        d > 0.,
                        Slider::new(&mut x, 0.0..=d.max(1.))
                            .show_value(false)
                            .trailing_fill(true),
                    );
                    if r.dragged() {
                        self.seek = Some(x)
                    } else if r.drag_stopped() || r.changed() {
                        self.seek = None;
                        self.jump(x)
                    }
                    label(ui, &time(d));
                });
            });
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                ui.spacing_mut().slider_width = (w * 0.23 - 122.).clamp(54., 116.);
                if ui
                    .add(
                        Slider::new(&mut self.volume, 0.0..=1.0)
                            .show_value(false)
                            .trailing_fill(true),
                    )
                    .on_hover_text("Громкость")
                    .changed()
                {
                    if let Some(a) = &mut self.engine {
                        a.volume(self.volume)
                    }
                }
                if icon(ui, "▥", "Визуализатор · F11", self.spectrum) {
                    if self.spectrum {
                        self.exit_visual()
                    } else {
                        self.spectrum = true
                    }
                }
                if let Some(t) = cur {
                    if icon(ui, "♫", "Текст и караоке", false) {
                        self.karaoke.set_library(&self.email());
                        self.karaoke.open(&t, &self.tags, self.duration() as f32)
                    }
                    let liked = self.liked(&t);
                    if icon(ui, if liked { "♥" } else { "♡" }, "Избранное", liked) {
                        self.like(&t)
                    }
                    if icon(ui, "+", "В плейлист", false) {
                        self.add_track(t)
                    }
                }
            });
        });
    }
    fn content(&mut self, ui: &mut Ui) {
        let page = self.page.clone();
        if page == Page::Home {
            let (r, _) = ui.allocate_exact_size(vec2(ui.available_width(), 152.), Sense::hover());
            let p = ui.painter();
            p.rect_filled(r, 16, rgb(0x541931));
            for i in 0..94 {
                let a = i as f32 / 94.;
                let h = (a * 3.14).sin()
                    * (12. + 48. * (a * 11.).sin().abs())
                    * (0.78 + 0.22 * (a * 54.).cos());
                let c = pos2(r.right() - r.width() * 0.47 * (1. - a), r.center().y);
                p.line_segment(
                    [c - vec2(0., h), c + vec2(0., h)],
                    Stroke::new(3_f32, rgb(0xfb476c + i * 0x0100)),
                );
            }
            ui.scope_builder(UiBuilder::new().max_rect(r.shrink(22.)), |ui| {
                label(ui, "SHALALA     /     2.0   ALPHA");
                ui.label(RichText::new("Слушать музыку").size(31.).strong());
                ui.add_space(5.);
                ui.horizontal(|ui| {
                    if primary(ui, "Открыть каталог") {
                        self.visit(Page::catalog())
                    }
                    if ui.button("Выбрать файлы").clicked() {
                        self.open_files(false)
                    }
                });
            });
            ui.advance_cursor_after_rect(r);
            ui.add_space(12.);
            if self.rows.is_empty() {
                ui.label("Перетащите музыку в окно или войдите, чтобы открыть свою фонотеку.");
                return;
            }
            ui.heading("Из фонотеки");
        } else {
            ui.horizontal(|ui| {
                ui.add(Label::new(RichText::new(page.title(self)).size(29.).strong()).truncate());
                if !self.rows.is_empty() && primary(ui, "▶   Слушать") {
                    self.play_rows(0)
                }
                if icon(ui, "↻", "Обновить", false) {
                    if self.user.is_object() {
                        self.sync_profile()
                    } else {
                        self.refresh()
                    }
                }
            });
        }
        match &page {
            Page::Library => {
                ui.horizontal(|ui| {
                    for a in [true, false] {
                        let dest = Page::ArtistList(a);
                        if ui.button(dest.title(self)).clicked() {
                            self.visit(dest)
                        }
                    }
                    if ui.button("+ Файлы").clicked() {
                        self.open_files(false)
                    }
                });
            }
            Page::ArtistList(a) => {
                let names = self
                    .all()
                    .map(|t| browser::group(t, *a).to_owned())
                    .filter(|s| !s.is_empty())
                    .collect::<std::collections::BTreeSet<_>>();
                ui.horizontal_wrapped(|ui| {
                    for name in names {
                        if ui.button(&name).clicked() {
                            self.visit(Page::Group(*a, name))
                        }
                    }
                });
                return;
            }
            Page::Picks(mode) => {
                ui.horizontal(|ui| {
                    for (k, v) in [
                        ("mix", "Для вас"),
                        ("familiar", "Знакомое"),
                        ("discovery", "Открытия"),
                    ] {
                        if ui.selectable_label(mode == k, v).clicked() {
                            self.visit(Page::Picks(k.into()))
                        }
                    }
                });
            }
            Page::Lists => {
                if self.user.is_object() {
                    if primary(ui, "+ Новый плейлист") {
                        self.edit_list("")
                    }
                    for l in array(&self.lists["playlists"]).to_vec() {
                        ui.horizontal(|ui| {
                            let (r, _) = ui.allocate_exact_size(vec2(55., 55.), Sense::hover());
                            let cover = text(&l["cover"]);
                            self.art
                                .paint(ui, r, &format!("{:?}", Id::new(&cover)), &cover, false);
                            if ui.button(text(&l["name"])).clicked() {
                                self.visit(Page::List(text(&l["id"])))
                            }
                            label(
                                ui,
                                &format!(
                                    "{}  ·  {}",
                                    array(&l["items"]).len(),
                                    text(&l["description"])
                                ),
                            );
                        });
                    }
                    return;
                }
            }
            Page::List(id) => {
                let l = self.playlist(id);
                label(ui, &text(&l["description"]));
                ui.horizontal_wrapped(|ui| {
                    if primary(ui, "+ Добавить треки") {
                        self.target = Some(id.clone());
                        self.visit(Page::Library)
                    }
                    if ui.button("С компьютера").clicked() {
                        let f = files();
                        if !f.is_empty() {
                            self.modal = Dialog::Upload(id.clone(), f)
                        }
                    }
                    if ui.button("Изменить").clicked() {
                        self.edit_list(id)
                    }
                    if ui.button("Удалить").clicked() {
                        self.modal = Dialog::Delete(id.clone())
                    }
                });
            }
            Page::Catalog(kind, id, title, page, disc, letter) => {
                if kind == "artists"
                    && *id > 0
                    && ui
                        .button(if self.likes("artist", *id) {
                            "♥ В избранном"
                        } else {
                            "♡ В избранное"
                        })
                        .clicked()
                {
                    self.favorite("artist", *id)
                }
                ui.horizontal_wrapped(|ui| {
                    for l in array(&self.data["letters"]).to_vec() {
                        if ui.selectable_label(text(&l) == *letter, text(&l)).clicked() {
                            self.visit(Page::Catalog(
                                kind.clone(),
                                *id,
                                title.clone(),
                                1,
                                1,
                                text(&l),
                            ))
                        }
                    }
                });
                ui.horizontal(|ui| {
                    for (m, d) in [("more", false), ("moreAlbums", true)] {
                        if self.data[m] == true
                            && ui
                                .button(if d {
                                    "Ещё альбомы"
                                } else {
                                    "Следующая страница"
                                })
                                .clicked()
                        {
                            self.visit(Page::Catalog(
                                kind.clone(),
                                *id,
                                title.clone(),
                                page + (!d as u32),
                                disc + (d as u32),
                                letter.clone(),
                            ))
                        }
                    }
                });
            }
            _ => {}
        }
        if self.user.is_null() && matches!(page, Page::Lists | Page::Picks(_)) {
            if primary(ui, "Войти в Shalala") {
                self.login()
            }
            return;
        }
        for (key, name) in [
            ("artists", "Исполнители"),
            ("albums", "Альбомы"),
            ("similar", "Похожие исполнители"),
            ("tags", "Жанры"),
        ] {
            if array(&self.data[key]).is_empty() {
                continue;
            }
            ui.add_space(9.);
            ui.heading(name);
            let kind = if key == "similar" { "artists" } else { key };
            ScrollArea::horizontal().id_salt(key).show(ui, |ui| {
                ui.horizontal(|ui| {
                    for i in 0..array(&self.data[key]).len() {
                        let item = &self.data[key][i];
                        let id = item["id"].as_i64().unwrap_or(0);
                        let title = text(&item["name"]);
                        let (r, res) = ui.allocate_exact_size(
                            vec2(128., if key == "tags" { 34. } else { 146. }),
                            Sense::click(),
                        );
                        if !ui.is_rect_visible(r) {
                            continue;
                        }
                        let k = format!("{kind}:{id}");
                        if key != "tags" {
                            self.art.paint(
                                ui,
                                Rect::from_center_size(
                                    r.center() - vec2(0., 14.),
                                    vec2(110., 110.),
                                ),
                                &k,
                                &k,
                                kind == "artists",
                            )
                        }
                        ui.painter()
                            .with_clip_rect(r.intersect(ui.clip_rect()))
                            .text(
                                r.center_bottom() - vec2(0., 17.),
                                Align2::CENTER_CENTER,
                                &title,
                                FontId::proportional(14.),
                                rgb(if res.hovered() { HOT } else { 0xffffff }),
                            );
                        if res.on_hover_text(&title).clicked() {
                            self.visit(Page::Catalog(kind.into(), id, title, 1, 1, String::new()));
                            break;
                        }
                    }
                });
            });
        }
        if self.rows.is_empty() && !self.busy && self.data["artists"].is_null() {
            label(ui, "Здесь пока нет треков")
        }
        ui.add_space(7.);
        self.song_rows(ui, &page)
    }
    fn song_rows(&mut self, ui: &mut Ui, page: &Page) {
        let rows = self.rows.clone();
        let pitch = 58.;
        let y = ui.cursor().top();
        let clip = ui.clip_rect();
        let start = (((clip.top() - y) / pitch).floor() as usize).min(rows.len());
        let end = (((clip.bottom() - y) / pitch).ceil() as usize).min(rows.len());
        let (all, _) = ui.allocate_exact_size(
            vec2(ui.available_width(), pitch * rows.len() as f32),
            Sense::hover(),
        );
        for i in start..end {
            let row = &rows[i];
            let t = &row.t;
            let r = Rect::from_min_size(
                all.min + vec2(0., pitch * i as f32),
                vec2(all.width(), pitch - 3.),
            );
            let current = self.current().is_some_and(|x| x.same(t));
            let over = ui.rect_contains_pointer(r);
            let list = matches!(page, Page::List(_) | Page::Queue);
            if over || current || self.drag == Some(i) {
                ui.painter()
                    .rect_filled(r, 8, rgb(if current { 0x462334 } else { 0x302a31 }));
            }
            if list {
                let handle = ui
                    .interact(
                        Rect::from_min_size(r.min, vec2(34., 52.)),
                        Id::new(("drag", i)),
                        Sense::drag(),
                    )
                    .on_hover_cursor(CursorIcon::Grab);
                ui.painter().text(
                    r.left_center() + vec2(16., 0.),
                    Align2::CENTER_CENTER,
                    "☰",
                    FontId::proportional(15.),
                    rgb(DIM),
                );
                if handle.drag_started() {
                    self.drag = Some(i)
                }
                if let Some(from) = self.drag {
                    if ui.input(|x| x.pointer.interact_pos().is_some_and(|p| r.contains(p))) {
                        ui.painter().hline(
                            r.x_range(),
                            if i > from { r.bottom() } else { r.top() },
                            Stroke::new(2_f32, rgb(HOT)),
                        );
                        if ui.input(|x| x.pointer.any_released()) && from != i && from < rows.len()
                        {
                            if let Page::List(id) = page {
                                self.list_item(id, from, Some(i))
                            } else {
                                let t = self.queue.remove(from);
                                self.queue.insert(i, t);
                                self.index = if self.index == from {
                                    i
                                } else {
                                    let j = self.index - usize::from(self.index > from);
                                    j + usize::from(j >= i)
                                };
                                self.history.clear();
                                self.refresh()
                            }
                        }
                    }
                }
            }
            let left = r.min + vec2(if list { 36. } else { 6. }, 6.);
            self.art.paint(
                ui,
                Rect::from_min_size(left, vec2(42., 42.)),
                &t.title,
                "",
                false,
            );
            let right = r.right() - if list { 164. } else { 128. };
            let body = Rect::from_min_max(pos2(left.x, r.top()), pos2(right, r.bottom()));
            let p = ui.painter().with_clip_rect(clip.intersect(body));
            p.text(
                left + vec2(52., 0.),
                Align2::LEFT_TOP,
                &t.title,
                FontId::proportional(16.),
                rgb(if current { HOT } else { 0xf6eff4 }),
            );
            let sub = [
                t.artist.as_str(),
                &t.album,
                &t.year,
                &row.note,
                if !row.playable {
                    "Нет аудио"
                } else if !t.path.is_empty() {
                    "На компьютере"
                } else {
                    ""
                },
            ]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join("   ·   ");
            p.text(
                left + vec2(52., 23.),
                Align2::LEFT_TOP,
                sub,
                FontId::proportional(13.),
                rgb(DIM),
            );
            if ui
                .interact(body, Id::new(("song", i)), Sense::click())
                .on_hover_cursor(CursorIcon::PointingHand)
                .clicked()
            {
                if row.playable {
                    if current {
                        self.toggle()
                    } else {
                        self.play_rows(i)
                    }
                } else if let Some(id) = t.track {
                    self.visit(Page::Catalog(
                        "tracks".into(),
                        id,
                        t.title.clone(),
                        1,
                        1,
                        String::new(),
                    ))
                }
            }
            ui.scope_builder(
                UiBuilder::new()
                    .id_salt(i)
                    .max_rect(Rect::from_min_max(pos2(right, r.top()), r.max))
                    .layout(Layout::right_to_left(Align::Center)),
                |ui| {
                    if let Page::List(id) = page {
                        if icon(ui, "×", "Убрать из плейлиста", false) {
                            self.list_item(id, i, None)
                        }
                    }
                    if icon(ui, "⋯", "О треке и очередь", false) {
                        self.info(t.clone())
                    }
                    if icon(ui, "+", "В плейлист", self.target.is_some()) {
                        self.add_track(t.clone())
                    }
                    let liked = self.liked(t);
                    if icon(ui, if liked { "♥" } else { "♡" }, "Избранное", liked) {
                        self.like(t)
                    }
                },
            );
        }
        if ui.input(|x| x.pointer.any_released()) {
            self.drag = None
        }
    }
}
