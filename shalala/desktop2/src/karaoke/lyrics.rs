use std::sync::LazyLock;

use regex::Regex;

static TIMESTAMP: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\[([0-9]+):([0-5]?[0-9])(?:[.:]([0-9]{1,3}))?\]").unwrap());
static OFFSET: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)\[offset\s*:\s*([+-]?[0-9]+)\s*\]").unwrap());
static METADATA: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)^\s*\[[a-z][a-z0-9_-]*\s*:[^\]]*\]\s*$").unwrap());

#[derive(Clone, Default)]
pub(super) struct Lyrics {
    pub timed: bool,
    rows: Vec<Line>,
}

#[derive(Clone)]
pub(super) struct Line {
    pub time: f32,
    pub text: String,
    pub translation: String,
}

impl Lyrics {
    pub fn parse(source: &str) -> Self {
        let offset = OFFSET
            .captures(source)
            .and_then(|tag| tag[1].parse::<i32>().ok())
            .map_or(0.0, |milliseconds| milliseconds as f32 / 1000.0);
        let mut timed = Vec::new();
        let mut plain = Vec::new();
        for raw in source.lines() {
            if timed.len() + plain.len() >= 2000 {
                break;
            }
            let line = raw.trim().trim_start_matches('\u{feff}').trim_start();
            if line.is_empty() || METADATA.is_match(line) {
                continue;
            }

            let mut tags = TIMESTAMP.captures_iter(line).peekable();
            if tags.peek().is_none() {
                plain.push(Line::new(0.0, line));
                continue;
            }
            let text = TIMESTAMP.replace_all(line, "");
            for tag in tags.take(2000 - timed.len()) {
                let Ok(minutes @ 0..=1440) = tag[1].parse::<u16>() else {
                    continue;
                };
                let seconds = tag[2].parse::<f32>().unwrap_or_default();
                let fraction = tag.get(3).map_or(0.0, |digits| {
                    let digits = digits.as_str();
                    digits.parse::<f32>().unwrap_or_default() / 10_f32.powi(digits.len() as i32)
                });
                let timestamp = (f32::from(minutes) * 60.0 + seconds + fraction + offset).max(0.0);
                timed.push(Line::new(timestamp, text.trim()));
            }
        }
        if timed.is_empty() {
            Self {
                timed: false,
                rows: plain,
            }
        } else {
            timed.sort_by(|first, second| first.time.total_cmp(&second.time));
            Self {
                timed: true,
                rows: timed,
            }
        }
    }

    pub fn is_empty(&self) -> bool {
        self.rows.is_empty()
    }

    pub fn words(&self) -> impl Iterator<Item = &str> {
        self.rows
            .iter()
            .map(|row| row.text.as_str())
            .filter(|text| !text.is_empty())
    }

    pub fn last_time(&self) -> f32 {
        self.rows.last().map_or(0.0, |row| row.time)
    }

    pub fn with_translation(&self, translation: &Self, duration: f32) -> Vec<Line> {
        let mut rows = self.rows.clone();
        let step = duration / rows.len().max(1) as f32;
        let mut translation_index = 0;
        for (index, row) in rows.iter_mut().enumerate() {
            if !self.timed {
                row.time = step * index as f32;
            }
            if self.timed && translation.timed {
                let distance = |line: &Line| (line.time - row.time).abs();
                let candidates = &translation.rows;
                while translation_index + 1 < candidates.len()
                    && distance(&candidates[translation_index + 1])
                        < distance(&candidates[translation_index])
                {
                    translation_index += 1;
                }
                let candidate = &candidates[translation_index];
                if distance(candidate) <= 0.75 {
                    row.translation.clone_from(&candidate.text);
                }
            } else if !row.text.is_empty()
                && let Some(candidate) = translation.rows.get(translation_index)
            {
                row.translation.clone_from(&candidate.text);
                translation_index += 1;
            }
        }
        rows
    }
}

impl Line {
    fn new(time: f32, text: &str) -> Self {
        Self {
            time,
            text: text.into(),
            translation: String::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aligns_lrc_with_offset_and_repeated_timestamps() {
        let lyrics = Lyrics::parse("[ar:Example]\n[offset:-250]\n[00:04][00:01.50]Red");
        let translation = Lyrics::parse("[00:01.250]Красный\n[00:03.76]Алый");
        let rows = lyrics.with_translation(&translation, 20.0);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].time, 1.25);
        assert_eq!(rows[0].translation, "Красный");
        assert_eq!(rows[1].time, 3.75);
        assert_eq!(rows[1].translation, "Алый");
    }

    #[test]
    fn estimates_plain_positions_and_ignores_blank_cues_for_translation() {
        let plain = Lyrics::parse("First\nSecond");
        assert_eq!(
            plain.with_translation(&Lyrics::default(), 10.0)[1].time,
            5.0
        );
        let timed = Lyrics::parse("[00:01]\n[00:02]Example");
        let rows = timed.with_translation(&Lyrics::parse("Пример"), 0.0);
        assert!(rows[0].translation.is_empty());
        assert_eq!(rows[1].translation, "Пример");
    }
}
