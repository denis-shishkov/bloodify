use super::*;
#[derive(Default)]
pub struct Form {
    mode: &'static str,
    email: String,
    name: String,
    password: String,
    repeat: String,
    ticket: String,
    remember: bool,
}
#[derive(Default)]
pub enum Dialog {
    #[default]
    None,
    About,
    Profile,
    Login(Form),
    Info(Track, Value),
    Add(Track),
    Upload(String, Vec<PathBuf>),
    Delete(String),
    Edit(String, String, String, String, Option<Track>),
}
impl Player {
    pub fn login(&mut self) {
        self.modal = Dialog::Login(Form {
            mode: "login",
            remember: true,
            ..Default::default()
        })
    }
    pub fn info(&mut self, t: Track) {
        self.modal = Dialog::Info(
            t.clone(),
            json!({"title":t.title,"artist":t.artist,"album":t.album,"year":t.year}),
        );
        let a = t.clone();
        self.job(
            move |c| {
                if a.path.is_empty() {
                    c.track_info(&a)
                } else {
                    Ok(library::local_tags(&a))
                }
            },
            move |p, v| {
                if let Dialog::Info(cur, meta) = &mut p.modal {
                    if cur.same(&t) {
                        if let Some(obj) = v.as_object() {
                            for (k, val) in obj {
                                if !text(val).is_empty() {
                                    meta[k] = val.clone()
                                }
                            }
                        }
                    }
                }
            },
        );
    }
    pub fn edit_list(&mut self, id: &str) {
        let v = self.playlist(id);
        self.modal = Dialog::Edit(
            id.to_owned(),
            text(&v["name"]),
            text(&v["description"]),
            text(&v["cover"]),
            None,
        )
    }
    pub fn list_item(&mut self, id: &str, index: usize, to: Option<usize>) {
        let items = array(&self.playlist(id)["items"]);
        let Some(x) = items.get(index) else { return };
        self.change(json!({"op":if to.is_some(){"move"}else{"remove"},"id":id,"audio":x["audio"],"track":x["track"],"start":index,"to":to,"count":items.len()}))
    }
    pub fn add_track(&mut self, t: Track) {
        if self.user.is_null() {
            self.login()
        } else if let Some(id) = self.target.clone() {
            self.add_to(&id, &t)
        } else {
            self.modal = Dialog::Add(t)
        }
    }
    fn add_to(&mut self, id: &str, t: &Track) {
        if !t.path.is_empty() {
            self.modal = Dialog::Upload(id.into(), vec![PathBuf::from(&t.path)])
        } else {
            self.change(add_command(id, t))
        }
    }
    fn upload_files(&mut self, id: String, files: Vec<PathBuf>) {
        self.writing = true;
        self.task(
            move |c| {
                let mut count = 0;
                let mut error = String::new();
                for t in library::scan(files) {
                    match c
                        .resolve_file(std::path::Path::new(&t.path))
                        .and_then(|a| c.change(add_command(&id, &a)))
                    {
                        Ok(_) => count += 1,
                        Err(e) => error = e,
                    }
                }
                (count, error)
            },
            |p, (n, e)| {
                p.writing = false;
                p.message(format!("Добавлено треков — {n}. {e}"));
                p.sync_profile()
            },
        )
    }
    fn sign_in(&mut self, f: &Form) {
        let mode = f.mode;
        let remember = f.remember;
        let body = match mode {
            "login" => json!({"email":f.email.trim(),"password":f.password}),
            "activate" | "reset" => {
                json!({"ticket":f.ticket.trim().split('#').next_back(),"name":f.name.trim(),"password":f.password,"repeat":f.repeat})
            }
            _ => json!({"email":f.email.trim()}),
        };
        self.writing = true;
        self.task(
            move |c| c.authenticate(mode, body, remember),
            move |p, result| {
                p.writing = false;
                match result {
                    Ok(s) if s["user"].is_object() => {
                        p.modal = Dialog::None;
                        p.accept(s);
                        p.message("Вы вошли в Shalala")
                    }
                    Ok(s) => {
                        p.message(text(&s["message"]));
                        if let Dialog::Login(form) = &mut p.modal {
                            form.mode = match mode {
                                "register" => "activate",
                                "recover" => "reset",
                                _ => "login",
                            };
                            form.password.clear();
                            form.repeat.clear()
                        }
                    }
                    Err(e) => p.message(e),
                }
            },
        );
    }
    pub fn logout(&mut self) {
        self.persist();
        self.clear_player();
        self.epoch += 1;
        self.user = Value::Null;
        self.personal.clear();
        self.lists = Value::Null;
        self.back.clear();
        self.target = None;
        self.restore();
        self.navigate(Page::Home);
        self.writing = true;
        let old = std::mem::replace(&mut self.api, Cloud::new());
        self.task(
            move |_| old.logout(),
            |p, r| {
                p.writing = false;
                if let Err(e) = r {
                    p.message(e)
                }
            },
        )
    }
    pub fn dialog(&mut self, ctx: &Context) {
        let mut m = std::mem::take(&mut self.modal);
        if matches!(m, Dialog::None) {
            return;
        }
        let mut close = false;
        let response = Modal::new(Id::new("popup")).show(ctx, |ui| {
 ui.set_width(390.);
 ui.add_enabled_ui(!self.writing, |ui| {
 match &mut m{
 Dialog::About=>{
 ui.heading("Что нового");ui.label("Shalala 2.0   ·   Alpha 1");
 ui.label("Нативный плеер на Rust. Поиск по каталогу и файлам, очередь, плейлисты, спектр и караоке.");
 ui.label("Эта сборка запускается отдельно от 1.x. Автообновления отключены.");
 }
 Dialog::Profile=>{ui.heading(text(&self.user["name"]));ui.label(self.email());if ui.button("Выйти из аккаунта").clicked(){self.logout();close=true}}
 Dialog::Login(f)=>{
 ui.heading("Аккаунт Shalala");
 ui.horizontal(|ui|{for(k,v)in [("login","Вход"),("register","Регистрация"),("recover","Сброс пароля")]{if ui.selectable_label(f.mode==k,v).clicked(){f.mode=k;f.password.clear();f.repeat.clear()}}});
 let ticket=matches!(f.mode,"reset"|"activate");
 if ticket{ui.label("Ссылка или код из письма");ui.add(TextEdit::singleline(&mut f.ticket).password(true));if f.mode=="activate"{ui.label("Ваше имя");ui.text_edit_singleline(&mut f.name);}}
 else{ui.label(if f.mode=="login"{"Логин или почта"}else{"Электронная почта"});ui.text_edit_singleline(&mut f.email);}
 if ticket||f.mode=="login"{
 ui.label("Пароль");ui.add(TextEdit::singleline(&mut f.password).password(true));
 if ticket{ui.label("Повторите пароль");ui.add(TextEdit::singleline(&mut f.repeat).password(true));}
 ui.checkbox(&mut f.remember,"Запомнить меня на этом компьютере");
 }
 if primary(ui,if ticket{"Сохранить пароль"}else if f.mode=="login"{"Войти"}else{"Отправить письмо"})||(!self.writing&&ctx.input(|i|i.key_pressed(Key::Enter))){self.sign_in(f)}
 if !ticket&&f.mode!="login"&&ui.link("У меня уже есть письмо").clicked(){f.mode=if f.mode=="register"{"activate"}else{"reset"}}
 }
 Dialog::Info(t,v)=>{
 ui.heading(&t.title);
 ScrollArea::vertical().max_height(280.).show(ui,|ui|{
 for(k,title)in [("artist","Исполнитель"),("album","Альбом"),("year","Год"),("genre","Жанр"),("composer","Композитор"),("label","Лейбл"),("seconds","Секунд"),("isrc","ISRC")]{
 let val=text(&v[k]);if !val.is_empty(){ui.label(format!("{title}   ·   {val}"));}
 }
 if let Some(obj)=v.as_object(){for(k,val)in obj{if let Some(url)=val.as_str(){if ["https://www.youtube.com/","https://youtu.be/","https://music.apple.com/"].iter().any(|prefix|url.starts_with(prefix)){ui.hyperlink_to(k,url);}}}}
 if !t.path.is_empty(){ui.label(&t.path);}
 });
 if ui.button("Добавить в очередь").clicked(){self.queue.push(t.clone());if self.page==Page::Queue{self.refresh()}close=true}
 if primary(ui,"В плейлист"){self.add_track(t.clone());close=true}
 }
 Dialog::Add(t)=>{
 ui.heading("Добавить в плейлист");ui.label(&t.title);
 ScrollArea::vertical().max_height(270.).show(ui,|ui|{for l in array(&self.lists["playlists"]).to_vec(){if ui.button(text(&l["name"])).clicked(){self.add_to(&text(&l["id"]),t);close=true}}});
 if ui.button("+ Создать плейлист").clicked(){self.edit_list(""); if let Dialog::Edit(_,_,_,_,pending)=&mut self.modal{*pending=Some(t.clone())} close=true}
 }
 Dialog::Edit(id,name,summary,cover,pending)=>{
 ui.heading(if id.is_empty(){"Новый плейлист"}else{"Изменить плейлист"});
 ui.add(TextEdit::singleline(name).hint_text("Название"));ui.add(TextEdit::multiline(summary).hint_text("Описание").desired_rows(3));
 if !cover.is_empty(){let(r,_)=ui.allocate_exact_size(vec2(96.,96.),Sense::hover());self.art.paint(ui,r,&format!("{:?}",Id::new(&cover)),cover,false);if ui.button("Убрать обложку").clicked(){cover.clear()}}
 if ui.button("Выбрать обложку").clicked(){if let Some(path)=rfd::FileDialog::new().add_filter("Обложка",&["png","jpg","jpeg","webp"]).pick_file(){match artwork::encode_cover(&path){Ok(c)=>*cover=c,Err(e)=>self.message(e)}}}
 if primary(ui,"Сохранить")&&!name.trim().is_empty(){
 let mut op=json!({"name":name.trim(),"description":summary.trim(),"cover":cover,"op":"create"});
 if !id.is_empty(){op["op"]=json!("edit");op["id"]=json!(id)}
 let pending=pending.clone();
let expected=name.trim().to_owned();
self.writing=true;
self.task(move|c|c.change(op),move|p,r|{
 p.writing=false;
 match r{Ok(v)=>{
 let ids:Vec<_>=array(&v["playlists"]).iter().filter(|l|l["name"]==expected && p.playlist(&text(&l["id"])).is_null()).map(|l|text(&l["id"])).collect();
 p.lists=v;p.modal=Dialog::None;
 if let [new]=ids.as_slice(){p.visit(Page::List(new.clone()));if let Some(t)=pending{p.add_to(new,&t)}}else{p.visit(Page::Lists);if let Some(t)=pending{p.modal=Dialog::Add(t)}}
 },Err(e)=>p.message(e)}
});
 }
 }
 Dialog::Delete(id)=>{ui.heading(format!("Удалить «{}»?",text(&self.playlist(id)["name"])));ui.label("Треки останутся в фонотеке.");if primary(ui,"Удалить плейлист"){self.change(json!({"op":"delete","id":id}));self.visit(Page::Lists);close=true}}
 Dialog::Upload(id,paths)=>{
 ui.heading("Добавление с компьютера");ui.label(format!("Выбрано файлов или папок — {}. Плейлист «{}».",paths.len(),text(&self.playlist(id)["name"])));
 ui.label("Проверим совпадения. Отсутствующие аудиофайлы будут загружены в Shalala, включая музыку во вложенных папках.");
 if primary(ui,"Загрузить и добавить"){self.upload_files(id.clone(),paths.clone());close=true}
 }
 Dialog::None=>{}
 }
 ui.separator();if ui.button("Закрыть").clicked(){close=true}
 });
 if self.writing{ui.spinner();}
 if Instant::now()<self.until{ui.colored_label(rgb(0xffadbc),&self.status);}
 });
        if !close && (!response.should_close() || self.writing) {
            self.modal = m
        }
    }
}
fn add_command(id: &str, t: &Track) -> Value {
    let mut v = t.key();
    v["op"] = json!("add");
    v["id"] = json!(id);
    v
}
#[test]
fn playlist_has_one_reference() {
    let t = Track {
        audio: Some("private".into()),
        track: Some(123),
        ..Default::default()
    };
    assert_eq!(
        add_command("p", &t),
        json!({"op":"add","id":"p","audio":"private"})
    );
}
