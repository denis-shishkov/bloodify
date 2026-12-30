use super::*;
use base64::{
    Engine,
    engine::general_purpose::{STANDARD, URL_SAFE},
};
use std::collections::{HashMap, HashSet};
pub fn encode_cover(path: &std::path::Path) -> Result<String, String> {
    if path.metadata().map_err(|e| e.to_string())?.len() > 30 * 1024 * 1024 {
        return Err("Изображение больше 30 МБ".into());
    }
    let img = image::open(path).map_err(|e| e.to_string())?;
    for side in [384, 320, 256, 192, 128] {
        let tile = img
            .resize_to_fill(side, side, image::imageops::FilterType::Triangle)
            .into_rgb8();
        for quality in [86, 72, 56] {
            let mut out = vec![];
            image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, quality)
                .encode_image(&tile)
                .map_err(|e| e.to_string())?;
            if out.len() <= 40960 {
                return Ok(URL_SAFE.encode(out));
            }
        }
    }
    Err("Не удалось сжать обложку".into())
}
fn decode(bytes: Vec<u8>) -> Option<ColorImage> {
    let mut reader = image::ImageReader::new(std::io::Cursor::new(bytes))
        .with_guessed_format()
        .ok()?;
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(96 * 1024 * 1024);
    limits.max_image_width = Some(6000);
    limits.max_image_height = Some(6000);
    reader.limits(limits);
    let im = reader.decode().ok()?.thumbnail(240, 240).into_rgba8();
    Some(ColorImage::from_rgba_unmultiplied(
        [im.width() as usize, im.height() as usize],
        im.as_raw(),
    ))
}
pub struct Images {
    map: HashMap<String, TextureHandle>,
    seen: HashSet<String>,
    tx: mpsc::SyncSender<(String, String)>,
    rx: mpsc::Receiver<(String, Option<ColorImage>)>,
    pub logo: TextureHandle,
}
impl Images {
    pub fn new(ctx: Context) -> Self {
        let (tx, work) = mpsc::sync_channel::<(String, String)>(24);
        let work = Arc::new(std::sync::Mutex::new(work));
        let (results, rx) = mpsc::channel();
        for _ in 0..3 {
            let (work, tx, ctx) = (work.clone(), results.clone(), ctx.clone());
            std::thread::spawn(move || {
                let client = Cloud::new();
                loop {
                    let Ok((key, value)) = work.lock().unwrap().recv() else {
                        break;
                    };
                    let image = if let Some((kind, id)) = value
                        .split_once(':')
                        .filter(|(k, _)| matches!(*k, "artists" | "albums"))
                    {
                        client
                            .artwork(kind, id.parse().unwrap_or_default())
                            .ok()
                            .and_then(decode)
                    } else if value.starts_with("data:image/") {
                        value
                            .split_once(',')
                            .and_then(|(_, v)| STANDARD.decode(v).ok())
                            .and_then(decode)
                    } else if value.starts_with("https://") {
                        apple(&value).and_then(decode)
                    } else {
                        URL_SAFE.decode(value).ok().and_then(decode)
                    };
                    if tx.send((key, image)).is_err() {
                        break;
                    }
                    ctx.request_repaint();
                }
            });
        }
        let logo = ctx.load_texture(
            "logo",
            decode(include_bytes!("../../desktop/Shalala.png").to_vec()).unwrap(),
            TextureOptions::LINEAR,
        );
        Self {
            map: HashMap::new(),
            seen: HashSet::new(),
            tx,
            rx,
            logo,
        }
    }
    pub fn paint(&mut self, ui: &Ui, r: Rect, key: &str, value: &str, round: bool) {
        while let Ok((id, image)) = self.rx.try_recv() {
            if let Some(image) = image {
                if self.map.len() > 96 {
                    self.map.clear();
                    self.seen.clear()
                }
                self.map.insert(
                    id,
                    ui.ctx().load_texture("art", image, TextureOptions::LINEAR),
                );
            }
        }
        if !ui.is_rect_visible(r) {
            return;
        }
        let radius = if round {
            r.width() / 2.
        } else {
            r.width() * 0.10
        };
        if let Some(tex) = self.map.get(key) {
            Image::new(tex).corner_radius(radius).paint_at(ui, r);
            return;
        }
        if !value.is_empty()
            && !self.seen.contains(key)
            && self.tx.try_send((key.into(), value.into())).is_ok()
        {
            self.seen.insert(key.into());
        }
        let seed = key
            .bytes()
            .fold(0usize, |x, b| x.wrapping_mul(31).wrapping_add(b as usize));
        let color = [
            rgb(0x802945),
            rgb(0x343568),
            rgb(0x165955),
            rgb(0x81402d),
            rgb(0x503461),
        ][seed % 5];
        let p = ui.painter();
        p.rect_filled(r, radius, color);
        for k in 0..13 {
            let a = k as f32 / 12.;
            let h = r.height()
                * (0.05 + 0.21 * ((a * 8. + seed as u16 as f32).sin().abs()))
                * (a * std::f32::consts::PI).sin().max(0.1);
            let c = pos2(r.left() + r.width() * (0.15 + a * 0.7), r.center().y);
            p.line_segment(
                [c - vec2(0., h), c + vec2(0., h)],
                Stroke::new((r.width() / 42.).max(1.), Color32::from_white_alpha(170)),
            );
        }
    }
}
fn apple(url: &str) -> Option<Vec<u8>> {
    use std::io::Read;
    let (host, path) = url.strip_prefix("https://")?.split_once('/')?;
    if !host.ends_with(".mzstatic.com")
        || !host
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-')
        || !path.starts_with("image/thumb/Music")
    {
        return None;
    }
    let agent = ureq::AgentBuilder::new()
        .tls_connector(Arc::new(native_tls::TlsConnector::new().ok()?))
        .redirects(0)
        .timeout(Duration::from_secs(8))
        .build();
    let mut buf = vec![];
    agent
        .get(url)
        .call()
        .ok()?
        .into_reader()
        .take(1024 * 1024)
        .read_to_end(&mut buf)
        .ok()?;
    Some(buf)
}
