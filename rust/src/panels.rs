use crate::{
    ai, choose,
    desktop::Desktop,
    dialogs,
    feeds::{self, Feeds},
    paint::{Canvas, INK},
    settings::Settings,
    shell, warn, Screen,
};
use serde_json::{json, Value};
use std::time::{Duration, Instant};
use windows::{
    core::HSTRING,
    Win32::{
        Foundation::*,
        UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};
const KEYS: [&str; 6] = [
    "weather",
    "recentFolders",
    "hardware",
    "antigravity",
    "codex",
    "orca",
];
const LABELS: [&str; 6] = [
    "天气",
    "最近文件夹",
    "系统监控",
    "Antigravity",
    "Codex",
    "Orca",
];
const GRAY: u32 = 0xff526479;
const MINT: u32 = 0xff60e4bc;
const WHITE: u32 = 0xfffafcff;
const CLIENT: [usize; 3] = [2, 1, 0];
const ISLAND: usize = 6;

pub struct Panels {
    owner: HWND,
    windows: Vec<HWND>,
    feeds: Feeds,
    monitor: ai::Monitor,
    model: ai::Update,
    expanded: bool,
    dirty: [bool; 7],
    drag: Option<(usize, POINT, RECT)>,
    last_alert: Option<(Instant, String)>,
    rendered: [bool; 7],
    last_on_top: bool,
    island_music_y: i32,
}

fn point(l: LPARAM, dpi: f32) -> (i32, i32) {
    (
        (l.0 as i16 as f32 / dpi) as i32,
        ((l.0 >> 16) as i16 as f32 / dpi) as i32,
    )
}
fn dimensions(i: usize) -> (i32, i32) {
    match i {
        0 => (196, 184),
        1 => (264, 184),
        2 => (312, 184),
        _ => (446, 224),
    }
}
// Keep the default spacing, then shrink gaps and margins before allowing overlap.
fn chat_slot(start: i32, end: i32, size: i32, count: i32, slot: i32) -> i32 {
    let first = start.min(end - count * size).max(8);
    let step = ((end - size - first) / (count - 1).max(1)).clamp(0, size + 14);
    first + slot * step
}
fn place(
    i: usize,
    settings: &Value,
    screen: &Screen,
    scale: f32,
    bar: bool,
    available: &[bool; 3],
) -> (i32, i32) {
    let work = screen.work;
    let (w, h) = dimensions(i);
    let right = (work.right as f32 / scale) as i32;
    let bottom = (work.bottom as f32 / scale) as i32;
    let p = &settings["Widgets"][KEYS[i]];
    let standard_x = match i {
        1 => 238,
        2 => right - w - 28,
        _ => 28,
    };
    let standard_y = if i >= 3 {
        226 + (i as i32 - 3) * 238
    } else {
        28
    };
    let mut x = p["Left"].as_f64().map_or(standard_x, |v| v as i32);
    let mut y = p["Top"].as_f64().map_or(standard_y, |v| v as i32);
    if i == 2 && x == 0 && y == 0 {
        x = standard_x;
        y = 28
    }
    let top = if bar {
        32
    } else {
        (work.top as f32 / scale).ceil() as i32
    };
    let left = (work.left as f32 / scale).ceil() as i32;
    let mut bottom_gap = 8;
    if x == standard_x && y == standard_y {
        let (chat_width, chat_height) = dimensions(3);
        let visible = CLIENT.iter().enumerate().filter(|(j, k)| {
            available[**k] && settings["Widgets"][KEYS[3 + j]]["Visible"] != false
        });
        let count = visible.clone().count() as i32;
        let rows = ((bottom - top - 226 - 8 - chat_height) / 238 + 1).clamp(1, 3);
        let columns = ((count + rows - 1) / rows)
            .min((right - left - 16) / chat_width)
            .max(1);
        // Leave room for the utility widgets above the tallest chat column.
        let tallest = (count + columns - 1) / columns;
        let space = bottom - top - tallest * chat_height - dimensions(0).1;
        bottom_gap = (space - 8).clamp(0, 8);
        if i < 3 {
            y = y.min(space - bottom_gap - 2);
        } else {
            let index = visible.take_while(|(j, _)| *j < i - 3).count() as i32;
            let col = (index / rows).min(columns - 1);
            let lines = if col + 1 == columns {
                count - col * rows
            } else {
                rows
            };
            x = left + chat_slot(28 - left, right - left - 8, w, columns, col);
            y = chat_slot(226, bottom - top - bottom_gap, h, lines, index - col * rows);
        }
    }
    let x = x.clamp(left + 8, (right - w - 8).max(left + 8));
    let y = (y + top).clamp(top + 6, (bottom - h - bottom_gap).max(top + 6));
    (
        (x as f32 * scale).round() as i32,
        (y as f32 * scale).round() as i32,
    )
}
fn show(h: HWND, top: bool) {
    unsafe {
        let flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE;
        if !top {
            let _ = SetWindowPos(h, Some(HWND_NOTOPMOST), 0, 0, 0, 0, flags);
        }
        let _ = SetWindowPos(
            h,
            Some(if top { HWND_TOPMOST } else { HWND_BOTTOM }),
            0,
            0,
            0,
            0,
            flags,
        );
    }
}
fn row(y: i32, first: i32, height: i32) -> Option<usize> {
    (y >= first).then(|| ((y - first) / height) as usize)
}

fn mark_ai_changes(dirty: &mut [bool; 7], old: &ai::Update, new: &ai::Update, expanded: bool) {
    if old.available != new.available {
        // The default widget positions depend on the number of visible chat windows.
        dirty[..ISLAND].fill(true);
    } else {
        for (i, client) in CLIENT.into_iter().enumerate() {
            dirty[i + 3] |= old.conversations[client] != new.conversations[client];
        }
    }
    // Recent activity and cover art are held separately by Monitor.
    dirty[ISLAND] |= expanded || old.weekly != new.weekly || old.running != new.running;
}

impl Panels {
    pub fn new(owner: HWND) -> Result<Self, String> {
        let mut windows = vec![];
        for title in LABELS.into_iter().chain(["灵动岛"]) {
            windows.push(
                unsafe { crate::window(&HSTRING::from(format!("清桌 · {title}"))) }
                    .map_err(|e| e.to_string())?,
            );
        }
        Ok(Self {
            owner,
            windows,
            feeds: Feeds::new(),
            monitor: ai::Monitor::new(),
            model: Default::default(),
            expanded: false,
            dirty: [true; 7],
            drag: None,
            last_alert: None,
            rendered: [false; 7],
            last_on_top: false,
            island_music_y: -1,
        })
    }

    pub fn tick(
        &mut self,
        screen: &Screen,
        s: &mut Settings,
        desk: &Desktop,
        changed: bool,
    ) -> Result<(), String> {
        let scale = screen.dpi as f32 / 96.;
        let bar = s.flag("ReplaceTaskbar");
        for (dirty, updated) in self.dirty.iter_mut().zip(self.feeds.tick(&s.data)) {
            *dirty |= updated;
        }
        let fresh = self.monitor.poll(s.flag("ShowIsland"));
        if let Some(m) = fresh {
            if !m.finished.is_empty() && s.flag("NotifyAiFinished") {
                let text = m.finished.join("  ·  ");
                desk.notify("清桌 · AI 任务完成", &text);
                self.last_alert = Some((Instant::now(), text));
                self.dirty[ISLAND] = true;
            }
            mark_ai_changes(&mut self.dirty, &self.model, &m, self.expanded);
            self.model = m;
        }
        if let Some(list) = self.feeds.cities.take() {
            let names: Vec<_> = list
                .iter()
                .map(|v| {
                    ["name", "admin1", "country"]
                        .iter()
                        .filter_map(|k| v[*k].as_str())
                        .collect::<Vec<_>>()
                        .join(" · ")
                })
                .collect();
            if list.is_empty() {
                warn("没有找到城市，请检查网络或换一个城市名。")
            } else if let Some(i) = choose(self.owner, names.iter().map(String::as_str)) {
                if let Some(city) = list.get(i) {
                    s.save(|v| {
                        v["WeatherCity"] = city["name"].clone();
                        v["WeatherLat"] = city["latitude"].clone();
                        v["WeatherLon"] = city["longitude"].clone()
                    });
                    self.feeds.reset_weather();
                    self.dirty[0] = true;
                }
            }
        }
        if self
            .last_alert
            .as_ref()
            .is_some_and(|(t, _)| t.elapsed() >= Duration::from_secs(7))
        {
            self.last_alert = None;
            self.dirty[ISLAND] = true;
        }
        if let Some((i, _, _)) = self.drag {
            if unsafe { GetCapture() } != self.windows[i] {
                self.drag = None;
                self.dirty[i] = true;
            }
        }
        let elevate = s.flag("IslandOnTop") || self.last_alert.is_some() || self.expanded;
        for (i, &h) in self.windows.iter().enumerate() {
            let visible = if i == ISLAND {
                s.flag("ShowIsland") && !screen.fullscreen
            } else {
                s.data["Widgets"][KEYS[i]]["Visible"] != false
                    && (i < 3 || self.model.available[CLIENT[i - 3]])
            };
            if !visible {
                if self.rendered[i] {
                    unsafe {
                        let _ = ShowWindow(h, SW_HIDE);
                    }
                    self.rendered[i] = false;
                }
                continue;
            }
            if self.drag.is_some_and(|d| d.0 == i) {
                continue;
            }
            let restore = !self.rendered[i]
                || unsafe { IsIconic(h).as_bool() || !IsWindowVisible(h).as_bool() };
            if changed || restore || self.dirty[i] {
                if i == ISLAND {
                    self.island_music_y = self.island(h, screen, scale, bar)?;
                } else {
                    let (x, y) = place(i, &s.data, screen, scale, bar, &self.model.available);
                    self.widget(i, h, x, y, scale, &s.data)?;
                }
                self.dirty[i] = false;
            }
            if changed || restore || (i == ISLAND && elevate != self.last_on_top) {
                if restore {
                    unsafe {
                        let _ = ShowWindow(h, SW_SHOWNOACTIVATE);
                    }
                }
                show(h, i == ISLAND && elevate);
            }
            self.rendered[i] = true;
        }
        self.last_on_top = elevate;
        Ok(())
    }
    fn widget(
        &self,
        i: usize,
        h: HWND,
        x: i32,
        y: i32,
        scale: f32,
        data: &Value,
    ) -> Result<(), String> {
        let (w, height) = dimensions(i);
        let c = Canvas::new(w, height, scale)?;
        let accent = [
            0xff217aca, 0xffd5842b, 0xff117c8a, 0xff475ee2, 0xff148567, 0xff8054d6,
        ][i];
        c.rect(0, 0, w, height, 19, 0x77ffffff);
        c.rect(
            1,
            1,
            w - 2,
            height - 2,
            18,
            if i == 0 { 0xed225f9c } else { 0xe9f8faff },
        );
        let f = &self.feeds;
        if i == 0 {
            let d = &f.weather;
            c.left(15, 10, w - 28, 26, &feeds::city(data).0, 17, WHITE);
            if d.is_null() {
                c.text(0, 55, w, 55, "等待天气数据", 16, WHITE)
            } else {
                let val = |k: &str| {
                    d[k].as_f64()
                        .map(|v| format!("{v:.0}°"))
                        .unwrap_or("—".into())
                };
                c.left(13, 33, 113, 65, &val("TemperatureC"), 44, WHITE);
                let symbol = match d["WeatherCode"].as_i64().unwrap_or(0) {
                    0 if d["IsDay"] == false => "☾",
                    0 => "☀",
                    51..=67 | 80..=99 => "☂",
                    71..=77 => "❄",
                    _ => "☁",
                };
                c.text(113, 39, 68, 55, symbol, 37, 0xffffdc80);
                c.left(
                    16,
                    99,
                    w - 30,
                    26,
                    d["ConditionText"].as_str().unwrap_or("天气"),
                    16,
                    WHITE,
                );
                c.left(
                    16,
                    127,
                    w - 30,
                    23,
                    &format!("最高 {}    最低 {}", val("HighTempC"), val("LowTempC")),
                    13,
                    WHITE,
                );
                let when = d["UpdatedAt"]
                    .as_str()
                    .and_then(|t| t.get(11..16))
                    .unwrap_or("");
                c.left(
                    16,
                    149,
                    w - 30,
                    22,
                    &format!("体感 {}    {when} 更新", val("ApparentTempC")),
                    11,
                    0xffcce4ff,
                );
            }
        } else {
            c.rect(16, 17, 9, 9, 4, accent);
            c.left(32, 8, w - 50, 26, LABELS[i], 15, INK);
            if i >= 3 {
                c.left(161, 10, 130, 22, "最近对话", 12, GRAY);
            }
            c.text(w - 44, 9, 34, 22, "···", 16, GRAY);
            if i == 1 {
                if f.folders.is_empty() {
                    c.text(0, 59, w, 55, "暂无最近文件夹", 13, GRAY)
                }
                for (index, path) in f.folders.iter().take(5).enumerate() {
                    let t = 38 + index as i32 * 27;
                    c.rect(17, t + 8, 8, 4, 1, 0xffdc9035);
                    c.rect(17, t + 10, 15, 10, 2, 0xffffba4e);
                    let name = path
                        .file_name()
                        .unwrap_or(path.as_os_str())
                        .to_string_lossy();
                    c.left(40, t, w - 53, 27, &name, 13, INK);
                }
            } else if i == 2 {
                c.left(
                    133,
                    9,
                    164,
                    24,
                    f.temp.as_deref().unwrap_or("温度暂不可用"),
                    12,
                    0xffa26122,
                );
                c.left(
                    16,
                    41,
                    140,
                    23,
                    &format!("CPU     {}%", f.cpu.last().unwrap_or(&0)),
                    14,
                    INK,
                );
                for (index, pair) in f.cpu.windows(2).enumerate() {
                    let v = |p: u32| 106 - (p * 40 / 100) as i32;
                    let x = 16 + (29 - f.cpu.len() as i32 + 1 + index as i32) * 9;
                    c.line(x, v(pair[0]), x + 9, v(pair[1]), 2, accent);
                }
                c.left(16, 115, 120, 24, &format!("内存   {}%", f.ram), 14, INK);
                c.left(150, 115, 153, 24, &f.ram_used, 12, GRAY);
                c.rect(17, 148, w - 34, 9, 4, 0xffd6e4ee);
                c.rect(
                    17,
                    148,
                    ((w - 34) * f.ram as i32 / 100).max(8),
                    9,
                    4,
                    accent,
                );
            } else {
                let chats = &self.model.conversations[CLIENT[i - 3]];
                if chats.is_empty() {
                    c.text(0, 72, w, 50, "暂无最近对话", 13, GRAY)
                }
                for (index, chat) in chats.iter().take(5).enumerate() {
                    let y = 38 + index as i32 * 35;
                    c.left(14, y, w - 133, 33, &chat.title, 13, INK);
                    c.left(w - 114, y, 104, 33, &chat.detail, 11, GRAY);
                    if index < 4 {
                        c.rect(16, y + 34, w - 32, 1, 0, 0x14748393)
                    }
                }
            }
        }
        c.show(h, x, y)
    }
    fn island(&self, h: HWND, screen: &Screen, scale: f32, bar: bool) -> Result<i32, String> {
        let m = &self.model;
        let mut parts = m.weekly.clone();
        let alert = self.last_alert.as_ref().map(|p| p.1.as_str());
        if let Some(alert) = alert {
            parts = vec![alert.into()]
        }
        if parts.is_empty() {
            parts.push("清桌 · AI".into());
        }
        let count = if m.running == 0 {
            "就绪".to_string()
        } else {
            format!("{} 项运行中", m.running)
        };
        let mut rows = m.details.clone();
        rows.extend(self.monitor.recent().iter().take(3).cloned());
        if rows.is_empty() {
            rows.push("暂无本地额度或任务记录".into())
        }
        let cap = (screen.width as f32 / scale) as i32 - 16;
        let w = (if self.expanded {
            448
        } else if alert.is_some() {
            380
        } else {
            (parts.len() as i32 * 128 + 138).min(455)
        })
        .min(cap)
        .max(160);
        let music_y = 55 + rows.len() as i32 * 26;
        let height = if self.expanded {
            music_y + if m.music.is_some() { 61 } else { 12 }
        } else {
            43
        };
        let c = Canvas::new(w, height, scale)?;
        c.rect(0, 0, w, height, 21, 0x82ffffff);
        c.rect(1, 1, w - 2, height - 2, 20, 0xf910121b);
        c.text(9, 0, 31, 43, "✦", 20, MINT);
        let cell = (w - 135) / parts.len() as i32;
        for (i, p) in parts.iter().enumerate() {
            c.left(
                43 + i as i32 * cell,
                0,
                cell,
                43,
                p,
                13,
                if i == 0 { MINT } else { 0xffc5b1ff },
            );
        }
        c.text(w - 99, 0, 78, 43, &count, 12, WHITE);
        c.text(
            w - 28,
            0,
            22,
            43,
            if self.expanded { "⌃" } else { "⌄" },
            15,
            0xffced9ed,
        );
        if self.expanded {
            c.rect(18, 43, w - 36, 1, 0, 0x39ffffff);
            for (i, line) in rows.iter().enumerate() {
                c.left(19, 52 + i as i32 * 26, w - 38, 26, line, 12, 0xffe6e9f4)
            }
            if let Some(track) = &m.music {
                if let Some(cover) = self.monitor.cover() {
                    c.cover(cover, 18, music_y + 5, 38)
                } else {
                    c.text(16, music_y, 42, 46, "♫", 20, MINT)
                }
                c.left(64, music_y, w - 209, 46, track, 12, WHITE);
                for (i, key) in ["|◀", "▶Ⅱ", "▶|"].iter().enumerate() {
                    c.text(w - 128 + 39 * i as i32, music_y, 39, 46, key, 14, MINT);
                }
            }
        }
        c.show(
            h,
            (screen.width - (w as f32 * scale) as i32) / 2,
            ((if bar { 36. } else { 6. }) * scale) as i32,
        )?;
        Ok(if self.expanded && m.music.is_some() {
            music_y
        } else {
            -1
        })
    }
    pub fn refresh(&mut self) {
        self.dirty.fill(true);
        self.monitor.refresh();
        self.feeds.refresh()
    }
    pub fn resume(&mut self) {
        self.dirty.fill(true);
        self.monitor.refresh();
        self.feeds.resume();
    }
    pub fn city(&mut self) {
        if let Some(name) = dialogs::input(self.owner, "搜索城市", "") {
            self.feeds.find(name);
        }
    }
    pub fn options(&mut self, owner: HWND, s: &mut Settings) {
        let mut names: Vec<_> = KEYS
            .iter()
            .zip(LABELS)
            .map(|(k, l)| crate::checked(l, s.data["Widgets"][*k]["Visible"] != false))
            .collect();
        names.extend([
            crate::checked("锁定位置", s.flag("LockWidgets")),
            "重置默认排布".into(),
            "更换天气城市…".into(),
        ]);
        match choose(owner, names.iter().map(String::as_str)) {
            Some(i @ 0..=5) => {
                s.save(|d| {
                    let item = &mut d["Widgets"][KEYS[i]];
                    item["Visible"] = json!(item["Visible"] == false);
                });
            }
            Some(6) => {
                s.toggle("LockWidgets");
            }
            Some(7) => {
                s.save(|d| d["Widgets"] = json!({}));
            }
            Some(8) => self.city(),
            _ => {}
        }
        self.dirty.fill(true);
    }

    pub fn owns(&self, h: HWND) -> bool {
        self.windows.contains(&h)
    }
    pub fn handle(&mut self, msg: &MSG, s: &mut Settings, scale: f32) {
        let h = msg.hwnd;
        let Some(i) = self.windows.iter().position(|item| *item == h) else {
            return;
        };
        let (x, y) = point(msg.lParam, scale);
        let right = msg.message == WM_RBUTTONUP;
        if i != ISLAND && msg.message == WM_LBUTTONDOWN && y < 37 && !s.flag("LockWidgets") {
            let mut r = RECT::default();
            unsafe {
                if GetWindowRect(h, &mut r).is_ok() {
                    SetCapture(h);
                    self.drag = Some((i, msg.pt, r));
                }
            }
            return;
        }
        if let Some((id, p, r)) = self.drag {
            if unsafe { GetCapture() } != h || id != i {
                self.drag = None;
                self.dirty[id] = true;
                return;
            }
            let dx = msg.pt.x - p.x;
            let dy = msg.pt.y - p.y;
            let moving = dx.abs() + dy.abs() > 5;
            if msg.message == WM_MOUSEMOVE && moving {
                unsafe {
                    let _ = SetWindowPos(
                        h,
                        None,
                        r.left + dx,
                        r.top + dy,
                        0,
                        0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE,
                    );
                }
            }
            if msg.message == WM_LBUTTONUP || right {
                self.drag = None;
                unsafe {
                    let _ = ReleaseCapture();
                }
                self.dirty[i] = true;
                if moving {
                    let top = if s.flag("ReplaceTaskbar") { 32 } else { 0 };
                    let snap = |v: i32| ((v as f32 / scale / 12.).round() as i32 * 12).max(8);
                    s.save(|d| {
                        let pos = &mut d["Widgets"][KEYS[i]];
                        pos["Left"] = json!(snap(r.left + dx));
                        pos["Top"] = json!((snap(r.top + dy) - top).max(0));
                    });
                    return;
                }
            }
        }
        if !right && msg.message != WM_LBUTTONUP {
            return;
        }
        if i == ISLAND {
            if right {
                match choose(
                    h,
                    ["收起或展开", "切换始终置顶", "切换完成提醒", "隐藏灵动岛"],
                ) {
                    Some(0) => self.expanded = !self.expanded,
                    Some(1) => {
                        s.toggle("IslandOnTop");
                    }
                    Some(2) => {
                        s.toggle("NotifyAiFinished");
                    }
                    Some(3) => {
                        s.toggle("ShowIsland");
                        self.expanded = false;
                    }
                    _ => {}
                }
            } else if self.island_music_y >= 0 && y >= self.island_music_y {
                let mut r = RECT::default();
                unsafe {
                    let _ = GetWindowRect(h, &mut r);
                }
                let rel = x - ((r.right - r.left) as f32 / scale) as i32 + 128;
                if (0..117).contains(&rel) {
                    self.monitor.music_command(rel / 39 - 1);
                }
            } else {
                self.expanded = !self.expanded
            }
            self.dirty[ISLAND] = true;
        } else if right && i == 1 && y >= 38 {
            if let Some(path) = row(y, 38, 27).and_then(|idx| self.feeds.folders.get(idx)) {
                match choose(h, ["打开文件夹", "复制路径", "小组件设置…"]) {
                    Some(0) => {
                        shell::launch(&path.to_string_lossy());
                    }
                    Some(1) => {
                        if !crate::dialogs::copy(h, &path.to_string_lossy()) {
                            warn("剪贴板暂不可用。")
                        }
                    }
                    Some(2) => self.options(h, s),
                    _ => {}
                }
            }
        } else if right && i >= 3 && y >= 38 {
            let client = CLIENT[i - 3];
            if let Some(chat) =
                row(y, 38, 35).and_then(|index| self.model.conversations[client].get(index))
            {
                match choose(
                    h,
                    ["打开应用", "打开工作目录", "复制对话标题", "小组件设置…"],
                ) {
                    Some(0) => {
                        ai::open(client, chat);
                    }
                    Some(1) => {
                        if !ai::open_folder(chat) {
                            warn("没有可打开的工作目录。")
                        }
                    }
                    Some(2) => {
                        if !crate::dialogs::copy(h, &chat.title) {
                            warn("剪贴板暂不可用。")
                        }
                    }
                    Some(3) => self.options(h, s),
                    _ => {}
                }
            }
        } else if right || (i != 0 && y < 37 && x > dimensions(i).0 - 52) {
            self.options(h, s)
        } else if i == 0 {
            self.city()
        } else if i == 1 {
            if let Some(path) = row(y, 38, 27).and_then(|j| self.feeds.folders.get(j)) {
                shell::launch(&path.to_string_lossy());
            }
        } else if i == 2 {
            shell::launch("taskmgr.exe");
        } else {
            let client = CLIENT[i - 3];
            let chat = row(y, 38, 35).and_then(|index| self.model.conversations[client].get(index));
            if !ai::open(client, chat.unwrap_or(&ai::Chat::default())) {
                warn("未能打开客户端。")
            }
        }
    }
}
impl Drop for Panels {
    fn drop(&mut self) {
        for h in self.windows.drain(..) {
            unsafe {
                let _ = DestroyWindow(h);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ai_updates_leave_unrelated_widgets_clean_and_preserve_pending_draws() {
        let old = ai::Update::default();
        let mut new = old.clone();
        let mut dirty = [false; 7];
        new.conversations[0].push(ai::Chat::default());
        mark_ai_changes(&mut dirty, &old, &new, false);
        assert_eq!(dirty, [false, false, false, false, false, true, false]);
        new.running = 1;
        mark_ai_changes(&mut dirty, &old, &new, false);
        assert!(dirty[ISLAND]);
        dirty.fill(false);
        mark_ai_changes(&mut dirty, &new, &new, true);
        assert_eq!(dirty, [false, false, false, false, false, false, true]);
        new.available[0] = true;
        mark_ai_changes(&mut dirty, &old, &new, false);
        assert_eq!(dirty, [true; 7]);
    }
    fn screen(width: i32, height: i32, dpi: u32) -> Screen {
        Screen {
            work: RECT {
                left: 0,
                top: 0,
                right: width,
                bottom: height,
            },
            width,
            dpi,
            preview: false,
            fullscreen: false,
        }
    }
    #[test]
    fn default_chats_fit_short_wide_and_scaled_work_areas() {
        for work in [
            screen(1280, 720, 96),
            screen(1280, 680, 96),
            screen(1280, 672, 96),
            screen(1536, 672, 96),
            screen(2304, 1008, 144),
            screen(1366, 672, 96),
            screen(1920, 1080, 96),
        ] {
            let scale = work.dpi as f32 / 96.;
            let px = |n: i32| (n as f32 * scale).round() as i32;
            let positions = [3, 4, 5].map(|i| place(i, &json!({}), &work, scale, true, &[true; 3]));
            for (i, &(x, y)) in positions.iter().enumerate() {
                assert!(x >= 0 && x + px(446) <= work.work.right);
                assert!(y >= px(32) && y + px(224) <= work.work.bottom);
                for &(other_x, other_y) in &positions[i + 1..] {
                    assert!((other_x - x).abs() >= px(446) || (other_y - y).abs() >= px(224));
                }
            }
            let (_, upper_y) = place(1, &json!({}), &work, scale, true, &[true; 3]);
            assert!(positions.iter().all(|&(_, y)| y >= upper_y + px(184)));
            if work.work.bottom == px(672) && work.width >= px(1366) {
                assert!(positions.iter().all(|&(_, y)| y == px(258)));
            }
        }
    }
    #[test]
    fn chats_keep_normal_and_custom_positions_and_skip_hidden_clients() {
        let normal = screen(1920, 1080, 96);
        assert_eq!(
            place(5, &json!({}), &normal, 1., true, &[true; 3]),
            (28, 734)
        );
        let small = screen(1536, 672, 96);
        let custom = json!({"Widgets":{"orca":{"Left":67,"Top":175}}});
        assert_eq!(place(5, &custom, &small, 1., true, &[true; 3]), (67, 207));
        let hidden = json!({"Widgets":{"codex":{"Visible":false}}});
        assert_eq!(
            place(5, &hidden, &small, 1., true, &[true, true, false]),
            (28, 258)
        );
    }
    #[test]
    fn rows_exclude_headers() {
        assert_eq!(row(35, 38, 35), None);
        assert_eq!(row(38, 38, 35), Some(0));
        assert_eq!(row(72, 38, 35), Some(0));
        assert_eq!(row(73, 38, 35), Some(1));
    }
}
