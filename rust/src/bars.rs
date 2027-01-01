use crate::{
    apps::App,
    paint::{Canvas, Icons, INK},
    shell::Status,
    tasks::Group,
};
use std::{path::Path, time::Instant};
use windows::{
    core::w,
    Win32::{
        Foundation::{HWND, POINT, RECT},
        UI::WindowsAndMessaging::*,
    },
};

#[derive(Copy, Clone, Debug, PartialEq)]
pub enum Action {
    Refresh,
    Menu,
    Top,
    Tray,
    Edit(usize),
    Settings,
    ToggleTaskbar,
    Ring,
    Quit,
    Desktop,
    Capture,
    Win(u16),
    Pin(usize),
    Running(usize),
    Quick,
    ShowTasks,
    Scroll(bool, i32),
}

#[derive(Default)]
pub struct Hits(Vec<(i32, i32, Action)>);
impl Hits {
    fn add(&mut self, x: i32, width: i32, action: Action) {
        self.0.push((x, x + width, action))
    }
    pub fn at(&self, x: i32) -> Option<Action> {
        self.0
            .iter()
            .find(|(l, r, _)| (*l..*r).contains(&x))
            .map(|e| e.2)
    }
}

#[allow(clippy::too_many_arguments)]
pub fn top(
    hwnd: HWND,
    screen: i32,
    y: i32,
    scale: f32,
    preview: bool,
    raised: bool,
    peeking: bool,
    s: &Status,
) -> Result<Hits, String> {
    let available = (screen as f32 / scale).ceil() as i32;
    let width = if preview {
        (available - 12).clamp(1, 660)
    } else {
        available
    };
    let c = Canvas::new(width, 32, scale)?;
    let mut hits = Hits::default();
    let mut end = width - 8;
    // The floating preview overlays application text. The edge bar sits on the wallpaper.
    if preview {
        c.rect(0, 0, width, 32, 11, 0xecf7faff);
    } else {
        c.rect(
            0,
            0,
            width,
            32,
            0,
            if raised { 0xeaf6f9fd } else { 0x4dfafcff },
        );
        c.rect(0, 31, width, 1, 0, 0x1822334a);
    }
    for (i, col) in [0xff007aff, 0xff21a963, 0xfff38a15, 0xff475973]
        .into_iter()
        .enumerate()
    {
        c.rect(14 + i as i32 % 2 * 8, 9 + i as i32 / 2 * 8, 7, 7, 2, col);
    }
    c.text(28, 0, 44, 32, "清桌", 13, INK);
    let mut left = 72;
    hits.add(0, left, Action::Menu);
    if width >= 460 {
        for (label, action) in [("桌面", Action::Desktop), ("截图", Action::Capture)] {
            c.text(left, 0, 48, 32, label, 13, INK);
            hits.add(left, 48, action);
            left += 48;
        }
    }
    end -= 55;
    c.text(end, 0, 55, 32, &s.clock, 13, INK);
    if width >= 560 {
        end -= 95;
        c.text(end, 0, 95, 32, &s.date, 12, INK);
    }
    hits.add(end, width - end, Action::Win(0x4e));
    end -= 9;
    c.rect(end, 9, 1, 14, 0, 0x4038495e);
    if let Some(p) = s.battery.filter(|_| width >= 370) {
        end -= 67;
        c.rect(end, 11, 18, 10, 2, 0x99253544);
        c.rect(end + 19, 14, 1, 4, 0, INK);
        c.rect(end + 1, 12, 16, 8, 1, 0xfff3f7fb);
        c.rect(end + 2, 13, (14 * p as i32 + 50) / 100, 6, 1, 0xff187f62);
        c.text(end + 21, 0, 43, 32, &format!("{p}%"), 12, INK);
        hits.add(end, 67, Action::Quick);
    }
    if width >= 280 {
        end -= 60;
        c.glyph(end, 0, 30, 32, "\u{e701}", 15);
        c.glyph(end + 29, 0, 30, 32, "\u{e767}", 15);
        hits.add(end, 60, Action::Quick);
        end -= 38;
        c.text(end, 0, 38, 32, &s.language, 12, INK);
        hits.add(end, 38, Action::Win(0x20));
        if !preview && end > left + 30 {
            end -= 28;
            c.glyph(
                end,
                0,
                28,
                32,
                if peeking { "\u{e70e}" } else { "\u{e70d}" },
                12,
            );
            hits.add(end, 28, Action::Tray);
        }
    }
    c.show(
        hwnd,
        ((screen - (width as f32 * scale).round() as i32) / 2).max(0),
        y,
    )?;
    Ok(hits)
}

const SLOT: i32 = 44;

// A running window's caption can contain a private conversation or a document title.
fn running_name(path: &str) -> &str {
    let stem = Path::new(path)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    match stem.to_ascii_lowercase().as_str() {
        "" => "运行中的应用",
        "applicationframehost" => "Windows 应用",
        "explorer" => "文件资源管理器",
        "chrome" => "Google Chrome",
        "msedge" => "Microsoft Edge",
        "siemens.automation.portal" => "TIA Portal",
        "winccexplorer" => "西门子 WinCC",
        _ => stem,
    }
}

fn tip_text(name: &str, limit: i32) -> (String, i32) {
    let mut label = String::new();
    let mut width = 22;
    for ch in name.trim().chars().filter(|c| !c.is_control()) {
        let advance = match ch {
            'i' | 'l' | '.' | ' ' => 4,
            'W' | 'M' | 'w' | 'm' => 12,
            c if c.is_ascii() => 8,
            _ => 14,
        };
        if width + advance + 14 > limit {
            label.push('…');
            width += 14;
            break;
        }
        width += advance;
        label.push(ch);
    }
    if label.is_empty() {
        label.push_str("应用");
    }
    (label, width.max(54).min(limit))
}

// A separate click-through popup keeps labels clear of the owner's hit area.
pub(crate) struct Tip(HWND);
impl Tip {
    pub(crate) fn new(owner: HWND) -> Option<Self> {
        unsafe {
            CreateWindowExW(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                w!("STATIC"),
                None,
                WS_POPUP,
                0,
                0,
                1,
                1,
                Some(owner),
                None,
                None,
                None,
            )
            .ok()
            .map(Self)
        }
    }

    pub(crate) fn show(&self, name: &str, anchor: RECT, center: i32, scale: f32, below: bool) {
        let px = |n: i32| (n as f32 * scale).round() as i32;
        let limit = (((anchor.right - anchor.left) as f32 / scale) as i32).min(246);
        let (label, width) = tip_text(name, limit);
        let x = (anchor.left + px(center - width / 2)).clamp(anchor.left, anchor.right - px(width));
        let y = if below {
            anchor.bottom + px(8)
        } else {
            anchor.top - px(36)
        };
        if let Ok(canvas) = Canvas::new(width, 28, scale) {
            canvas.rect(0, 0, width, 28, 9, 0x40ffffff);
            canvas.rect(1, 1, width - 2, 26, 8, 0xeb22252b);
            canvas.text(6, 0, width - 12, 28, &label, 12, 0xffffffff);
            if canvas.show(self.0, x, y).is_ok() {
                unsafe {
                    let _ = ShowWindow(self.0, SW_SHOWNOACTIVATE);
                }
            }
        }
    }
}
impl Drop for Tip {
    fn drop(&mut self) {
        unsafe {
            let _ = DestroyWindow(self.0);
        }
    }
}

#[derive(Default)]
struct Hover {
    target: Option<Action>,
    previous: Option<Action>,
    since: Option<Instant>,
    growth: i32,
    release: i32,
    ready: bool,
}
impl Hover {
    fn update(&mut self, target: Option<Action>, now: Instant) -> bool {
        if self.target != target {
            self.previous = self.target;
            self.release = self.growth;
            self.target = target;
            self.growth = i32::from(target.is_some());
            self.since = Some(now);
            self.ready = false;
            return true;
        }
        let Some(since) = self.since else {
            return false;
        };
        let elapsed = now.saturating_duration_since(since);
        let t = (elapsed.as_secs_f32() / 0.14).min(1.);
        let step = (4. * (1. - (1. - t).powi(3))).round() as i32;
        let before = (self.growth, self.release, self.ready);
        self.growth = if target.is_some() { step.max(1) } else { 0 };
        self.release = self.release.min(4 - step);
        self.ready = target.is_some() && elapsed.as_millis() >= 350;
        if self.ready || (target.is_none() && self.release == 0) {
            self.since = None;
        }
        before != (self.growth, self.release, self.ready)
    }

    fn amount(&self, action: Action) -> i32 {
        if self.target == Some(action) {
            self.growth
        } else if self.previous == Some(action) {
            self.release
        } else {
            0
        }
    }
}

fn hover_target(hits: &Hits, r: RECT, p: POINT, scale: f32) -> Option<Action> {
    if !(r.left..r.right).contains(&p.x) || !(r.top..r.bottom).contains(&p.y) {
        return None;
    }
    hits.at(((p.x - r.left) as f32 / scale) as i32)
        .filter(|a| matches!(a, Action::Running(_) | Action::Pin(_) | Action::Desktop))
}
// Reserve visible space for both lists before distributing unused slots.
fn slots(pins: usize, running: usize, limit: usize) -> (usize, usize) {
    let mut p = pins.min(limit / 2);
    let t = running.min(limit - p);
    p = pins.min(limit - t);
    (p, t)
}

#[derive(Default)]
pub struct Dock {
    first: [usize; 2],
    icons: Icons,
    motion: Hover,
    tip: Option<Tip>,
}
impl Dock {
    pub fn hover(&mut self, hwnd: HWND, hits: &Hits, scale: f32) -> bool {
        let mut point = POINT::default();
        let mut rect = RECT::default();
        let target = unsafe {
            if GetCursorPos(&mut point).is_ok() && GetWindowRect(hwnd, &mut rect).is_ok() {
                hover_target(hits, rect, point, scale).filter(|_| WindowFromPoint(point) == hwnd)
            } else {
                None
            }
        };
        self.motion.update(target, Instant::now())
    }

    pub fn clear_hover(&mut self) {
        self.tip = None;
        self.motion.update(None, Instant::now());
    }

    pub fn scroll(&mut self, running: bool, step: i32) {
        self.clear_hover();
        let offset = &mut self.first[running as usize];
        *offset = offset.saturating_add_signed(step as isize)
    }
    pub fn refresh_icons(&mut self) {
        self.clear_hover();
        self.icons = Icons::default()
    }
    pub fn draw(
        &mut self,
        hwnd: HWND,
        area: (i32, i32, i32),
        scale: f32,
        pins: &[App],
        running: &[Group],
    ) -> Result<Hits, String> {
        let (left, right, bottom) = area;
        let available = ((right - left) as f32 / scale) as i32 - 12;
        let expanded = available >= 468;
        let prefix = if expanded { 112 } else { 42 };
        let label = if running.is_empty() {
            0
        } else if expanded {
            60
        } else {
            12
        };
        let fixed = prefix + label + 88;
        // 32 DIP per overflowing list for the two paging controls.
        let limit = ((available - fixed) / SLOT).max(2) as usize;
        let (mut p, mut t) = slots(pins.len(), running.len(), limit);
        if p + t < pins.len() + running.len() {
            let room = available
                - fixed
                - if pins.is_empty() || running.is_empty() {
                    32
                } else {
                    64
                };
            (p, t) = slots(pins.len(), running.len(), (room / SLOT).max(2) as usize);
        }
        let widths = |n: usize, count: usize| n as i32 * SLOT + if n < count { 32 } else { 0 };
        let width = fixed + widths(p, pins.len()) + widths(t, running.len());
        let c = Canvas::new(width, 50, scale)?;
        c.rect(0, 0, width, 50, 17, 0x60526276);
        c.rect(1, 1, width - 2, 48, 16, 0xf4f1f5fa);
        let mut hits = Hits::default();
        for (i, (symbol, vk)) in [("", 0), ("\u{e721}", 0x53), ("\u{e7c4}", 9)]
            .into_iter()
            .enumerate()
        {
            if !expanded && i > 0 {
                break;
            }
            let x = 6 + 34 * i as i32;
            if vk == 0 {
                for j in 0..4 {
                    c.rect(x + 8 + j % 2 * 10, 16 + j / 2 * 10, 9, 9, 0, 0xff007af5);
                }
            } else {
                c.glyph(x, 0, 34, 50, symbol, 17);
            }
            hits.add(x, 34, Action::Win(vk));
        }
        c.rect(prefix - 2, 12, 1, 26, 0, 0x38344962);
        self.icons.retain(|path| {
            pins.iter().any(|a| a.icon == path || a.path == path)
                || running.iter().any(|g| g.windows[0].path == path)
        });
        let mut x = prefix;
        let mut hint = None;
        for (list, (count, n)) in [(pins.len(), p), (running.len(), t)]
            .into_iter()
            .enumerate()
        {
            if count == 0 {
                self.first[list] = 0;
                continue;
            }
            let live = list == 1;
            if live {
                c.rect(x + 2, 4, label + widths(n, count) - 2, 42, 12, 0xffdfeeff);
                if expanded {
                    c.text(x + 4, 0, label - 4, 50, "运行中", 11, 0xff215b94)
                }
                hits.add(x, label, Action::ShowTasks);
                x += label;
            }
            let first = self.first[list].min(count - n);
            self.first[list] = first;
            if n < count {
                c.glyph(x, 0, 16, 50, "\u{e76b}", 10);
                hits.add(x, 16, Action::Scroll(live, -1));
                x += 16;
            }
            for i in first..first + n {
                let (path, name, action) = if live {
                    let group = &running[i];
                    let task = &group.windows[0];
                    if group.active {
                        c.rect(x + 3, 6, 38, 38, 10, 0xdfffffff)
                    }
                    (&task.path, running_name(&task.path), Action::Running(i))
                } else {
                    (&pins[i].icon, pins[i].name.as_str(), Action::Pin(i))
                };
                hits.add(x, SLOT, action);
                let growth = self.motion.amount(action);
                let size = 30 + growth;
                let ix = x + (SLOT - size) / 2;
                let iy = (50 - size) / 2 - (growth * 3 + 2) / 4;
                if self.motion.ready && self.motion.target == Some(action) {
                    hint = Some((x + SLOT / 2, name));
                }
                if !(c.icon(&mut self.icons, path, ix, iy, size)
                    || (!live
                        && &pins[i].path != path
                        && c.icon(&mut self.icons, &pins[i].path, ix, iy, size)))
                {
                    c.rect(ix, iy, size, size, 7, 0xff426497);
                    let initial = name.chars().next().unwrap_or('?').to_string();
                    c.text(ix, iy, size, size, &initial, size / 2, 0xffffffff);
                }
                if live {
                    let g = &running[i];
                    let count = g.windows.len();
                    if g.active {
                        c.rect(x + 14, 43, 16, 3, 1, 0xff007aff)
                    } else {
                        c.rect(x + 20, 43, 4, 3, 1, 0xff65778e)
                    }
                    if count > 1 {
                        c.rect(x + 26, 4, 18, 14, 6, 0xff2264ae);
                        c.text(x + 26, 4, 18, 14, &count.min(99).to_string(), 9, 0xffffffff);
                    }
                }
                x += SLOT;
            }
            if n < count {
                c.glyph(x, 0, 16, 50, "\u{e76c}", 10);
                hits.add(x, 16, Action::Scroll(live, 1));
                x += 16;
            }
        }
        c.rect(x + 6, 12, 1, 26, 0, 0x38344962);
        let growth = self.motion.amount(Action::Desktop);
        c.glyph(
            x + 9,
            -(growth * 3 + 2) / 4,
            36,
            50,
            "\u{e80a}",
            17 + growth,
        );
        if self.motion.ready && self.motion.target == Some(Action::Desktop) {
            hint = Some((x + 27, "桌面图标"));
        }
        c.glyph(x + 45, 0, 28, 50, "\u{e713}", 17);
        c.rect(x + 77, 12, 3, 26, 1, 0x59344962);
        hits.add(x + 8, 37, Action::Desktop);
        hits.add(x + 45, 28, Action::Top);
        hits.add(x + 73, 15, Action::Win(0x44));
        let pixels = (width as f32 * scale).round() as i32;
        let left = left + (right - left - pixels) / 2;
        let top = bottom - (50.0 * scale).round() as i32;
        c.show(hwnd, left, top)?;
        if let Some((center, name)) = hint {
            if self.tip.is_none() {
                self.tip = Tip::new(hwnd);
            }
            if let Some(tip) = &self.tip {
                tip.show(
                    name,
                    RECT {
                        left,
                        top,
                        right: left + pixels,
                        bottom,
                    },
                    center,
                    scale,
                    false,
                );
            }
        } else {
            self.tip = None;
        }
        Ok(hits)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hover_uses_the_same_dpi_scaled_slots_and_ignores_edges() {
        let mut hits = Hits::default();
        hits.add(0, 44, Action::Pin(0));
        hits.add(44, 44, Action::Running(0));
        hits.add(88, 16, Action::Scroll(true, 1));
        let r = RECT {
            left: -300,
            top: -70,
            right: -144,
            bottom: 5,
        };
        let at = |x, y| hover_target(&hits, r, POINT { x, y }, 1.5);
        assert_eq!(at(-235, -1), Some(Action::Pin(0)));
        assert_eq!(at(-234, -1), Some(Action::Running(0)));
        assert_eq!(at(-168, -1), None);
        assert_eq!(at(-299, -71), None);
        assert_eq!(at(-299, 5), None);
        assert_eq!(at(-301, -20), None);
    }

    #[test]
    fn hover_delays_the_tip_and_releases_after_exit() {
        let now = Instant::now();
        let at = |ms| now + std::time::Duration::from_millis(ms);
        let mut motion = Hover::default();
        let pin = Action::Pin(0);
        let task = Action::Running(2);
        assert!(!motion.update(None, at(0)));
        assert!(motion.update(Some(pin), at(0)));
        assert!(motion.update(Some(pin), at(65)));
        assert!((2..4).contains(&motion.amount(pin)));
        motion.update(Some(pin), at(150));
        assert_eq!(motion.amount(pin), 4);
        assert!(!motion.ready);
        assert!(motion.update(Some(pin), at(350)) && motion.ready);
        assert!(!motion.update(Some(pin), at(420)));
        assert!(motion.update(Some(task), at(450)) && !motion.ready);
        assert!(motion.amount(pin) > motion.amount(task));
        motion.update(Some(task), at(640));
        assert_eq!(motion.amount(pin), 0);
        assert!(motion.update(None, at(650)));
        assert!(motion.update(None, at(790)));
        assert_eq!(motion.amount(task), 0);
        assert!(!motion.update(None, at(880)));
    }

    #[test]
    fn hints_only_use_program_names_and_shorten_long_labels() {
        assert_eq!(running_name(r"C:\Program Files\Orca\Orca.exe"), "Orca");
        assert_eq!(running_name(r"C:\Chrome\CHROME.exe"), "Google Chrome");
        assert_eq!(running_name(""), "运行中的应用");
        let (label, width) = tip_text(&"清桌💡\n".repeat(50), 174);
        assert!(label.ends_with('…') && !label.contains('\n') && width <= 174);
        assert_eq!(tip_text("  Orca  ", 174).0, "Orca");
    }

    #[test]
    fn hint_window_is_click_through_and_never_activates() {
        unsafe {
            // Neither the owner nor its tooltip is shown by this test.
            let owner = CreateWindowExW(
                WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                w!("STATIC"),
                None,
                WS_POPUP,
                -32000,
                -32000,
                1,
                1,
                None,
                None,
                None,
                None,
            )
            .unwrap();
            let tip = Tip::new(owner).unwrap();
            let hwnd = tip.0;
            let flags = WINDOW_EX_STYLE(GetWindowLongW(hwnd, GWL_EXSTYLE) as u32);
            assert!(flags
                .contains(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW));
            assert_eq!(GetWindow(hwnd, GW_OWNER).unwrap(), owner);
            assert!(!IsWindowVisible(hwnd).as_bool());
            drop(tip);
            assert!(!IsWindow(Some(hwnd)).as_bool());
            DestroyWindow(owner).unwrap();
        }
    }
    #[test]
    fn panes_share_extra_slots_without_losing_apps() {
        assert_eq!(slots(0, 8, 5), (0, 5));
        assert_eq!(slots(10, 1, 6), (5, 1));
        assert_eq!(slots(1, 10, 6), (1, 5));
        assert_eq!(slots(99, 99, 5), (2, 3));
        assert_eq!(slots(2, 3, 6), (2, 3));
        let mut hits = Hits::default();
        hits.add(0, 44, Action::Pin(0));
        hits.add(44, 44, Action::Running(0));
        assert_eq!(hits.at(43), Some(Action::Pin(0)));
        assert_eq!(hits.at(44), Some(Action::Running(0)));
        assert_eq!(hits.at(88), None);
    }
}
