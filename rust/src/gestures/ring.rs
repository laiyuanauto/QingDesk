use super::{
    config::{Ring, Slot},
    cursor,
    drop_target::{self, Payload, Registration},
    hook, overlay, place, Ui,
};
use crate::{
    choose, dialogs,
    paint::{Canvas, Icons},
    warn,
};
use std::{
    path::Path,
    time::{Duration, Instant},
};
use windows::{
    core::{w, HSTRING},
    Win32::{
        Foundation::*,
        UI::{
            Input::KeyboardAndMouse::*,
            Shell::{DragAcceptFiles, DragQueryPoint, HDROP},
            WindowsAndMessaging::*,
        },
    },
};

const SIZE: i32 = 332;
const MID: i32 = SIZE / 2;
fn center(i: usize) -> (i32, i32) {
    // Preserve GestureFlow's first slot just left of 12 o'clock.
    let angle = (-112.5 + 45. * i as f64).to_radians();
    (
        MID + (112. * angle.cos()).round() as i32,
        MID + (112. * angle.sin()).round() as i32,
    )
}
fn hit(x: i32, y: i32) -> Option<usize> {
    (0..8).find(|&i| {
        let (cx, cy) = center(i);
        (cx - x).abs() <= 36 && (cy - y).abs() <= 36
    })
}

#[derive(Default)]
pub(super) struct Panel {
    pub hwnd: HWND,
    pub(super) visible: bool,
    pub(super) registration: Option<Registration>,
    pub(super) pending: Option<(POINTL, Payload)>,
    origin: (i32, i32),
    scale: f64,
    hover: Option<usize>,
    pressed: Option<usize>,
    icons: Icons,
    paths: Vec<String>,
    armed: Option<Instant>,
}
impl Panel {
    fn index(&self, x: i32, y: i32) -> Option<usize> {
        hit(
            (x as f64 / self.scale) as i32,
            (y as f64 / self.scale) as i32,
        )
    }
    pub(super) fn hide(&mut self) {
        if !self.visible {
            return;
        }
        self.visible = false;
        self.pending = None;
        self.pressed = None;
        self.hover = None;
        self.icons = Icons::default();
        self.paths.clear();
        unsafe {
            if GetCapture() == self.hwnd {
                let _ = ReleaseCapture();
            }
            let _ = KillTimer(Some(self.hwnd), 1);
            let _ = ShowWindow(self.hwnd, SW_HIDE);
        }
    }
    fn arm(&mut self) {
        self.armed = Some(Instant::now() + Duration::from_millis(200));
    }
    fn active(&self) -> bool {
        self.armed.is_some_and(|time| Instant::now() >= time)
    }
    fn render(&mut self, ring: &Ring) -> Result<(), String> {
        let c = Canvas::new(SIZE, SIZE, self.scale as f32)?;
        c.rect(2, 2, SIZE - 4, SIZE - 4, MID - 2, 0x3809111e);
        c.rect(8, 8, SIZE - 16, SIZE - 16, MID - 8, 0xe71a2231);
        c.rect(9, 9, SIZE - 18, SIZE - 18, MID - 9, 0x404b5d73);
        c.rect(10, 10, SIZE - 20, SIZE - 20, MID - 10, 0xe5192131);
        for (i, s) in ring.slots.iter().enumerate() {
            let (cx, cy) = center(i);
            let hover = self.hover == Some(i) || self.pressed == Some(i);
            let r = if hover { 36 } else { 32 };
            let border = if hover { 0xff61e4c9 } else { 0x504f607d };
            c.rect(cx - r, cy - r, 2 * r, 2 * r, 19, border);
            c.rect(
                cx - r + 2,
                cy - r + 2,
                2 * r - 4,
                2 * r - 4,
                17,
                if hover { 0xff33475a } else { 0xff273245 },
            );
            if s.launch_target.is_empty() {
                c.text(
                    cx - 23,
                    cy - 24,
                    46,
                    48,
                    "＋",
                    23,
                    if hover { 0xff97f9d7 } else { 0xffbac7d6 },
                );
            } else {
                let side = if hover { 44 } else { 38 };
                if !c.icon(
                    &mut self.icons,
                    &self.paths[i],
                    cx - side / 2,
                    cy - side / 2,
                    side,
                ) {
                    if s.is_url {
                        c.glyph(cx - 20, cy - 20, 40, 40, "\u{e774}", 26)
                    } else {
                        c.text(
                            cx - 20,
                            cy - 20,
                            40,
                            40,
                            &s.name.chars().take(2).collect::<String>(),
                            15,
                            0xfff1f7fb,
                        )
                    }
                }
            }
        }
        let (title, caption) = if let Some(i) = self.hover {
            let s = &ring.slots[i];
            if self.pressed.is_some() && self.pressed != Some(i) {
                ("交换槽位", "松开鼠标")
            } else if s.launch_target.is_empty() {
                ("添加快捷方式", "点击或拖入文件")
            } else {
                (s.name.as_str(), "单击打开 · 右键设置")
            }
        } else if ring.pin_ring {
            ("已固定", "右键设置 · Esc 关闭")
        } else {
            ("快捷圆环", "拖动交换 · 右键设置")
        };
        let mut title = title.chars().take(9).collect::<String>();
        if title.chars().count() == 9 {
            title.pop();
            title.push('…')
        }
        c.text(MID - 68, MID - 22, 136, 25, &title, 15, 0xfff0f5ff);
        c.text(MID - 65, MID + 6, 130, 19, caption, 11, 0xff92b3cb);
        c.show(self.hwnd, self.origin.0, self.origin.1)
    }
}

pub(super) fn confirm(owner: HWND, message: &str) -> bool {
    unsafe {
        MessageBoxW(
            Some(owner),
            &HSTRING::from(message),
            w!("清桌 · 手势与圆环"),
            MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2,
        ) == IDYES
    }
}
impl Ui {
    pub(super) fn show_ring(&mut self) {
        self.hide_trail();
        if self.ring.hwnd.is_invalid() {
            self.ring.hwnd = match overlay(false) {
                Ok(h) => h,
                Err(e) => {
                    warn(&e);
                    return;
                }
            };
            self.ring.registration = Registration::register(self.ring.hwnd);
            if self.ring.registration.is_none() {
                unsafe { DragAcceptFiles(self.ring.hwnd, true) }
            }
        }
        let p = cursor();
        let Some((work, dpi)) = hook::display(p) else {
            return;
        };
        let scale = dpi
            .min((work.right - work.left).min(work.bottom - work.top) as f64 / SIZE as f64)
            .max(0.25);
        let center = if self.data.ring.popup_at_cursor {
            p
        } else {
            POINT {
                x: work.left + (work.right - work.left) / 2,
                y: work.top + (work.bottom - work.top) / 2,
            }
        };
        let side = (SIZE as f64 * scale).round() as i32;
        self.ring.scale = scale;
        self.ring.origin = place(work, center, side, side);
        self.ring.hover = None;
        self.ring.pressed = None;
        self.ring.visible = true;
        self.ring.arm();
        self.refresh_ring();
        if !self.ring.visible {
            return;
        }
        unsafe {
            let hwnd = self.ring.hwnd;
            let _ = ShowWindow(hwnd, SW_SHOW);
            let _ = SetForegroundWindow(hwnd);
            SetTimer(Some(hwnd), 1, 55, None);
        }
    }
    fn refresh_ring(&mut self) {
        if !self.ring.visible {
            return;
        }
        self.ring.paths = self
            .data
            .ring
            .slots
            .iter()
            .map(|s| self.data.icon(s))
            .collect();
        self.ring
            .icons
            .retain(|p| self.ring.paths.iter().any(|path| path == p));
        if let Err(e) = self.ring.render(&self.data.ring) {
            self.ring.hide();
            warn(&e)
        }
    }
    pub(super) fn store_ring(&mut self, ring: Ring) {
        if let Err(e) = self.data.update_ring(ring) {
            warn(&format!("圆环设置保存失败，已保留原设置。\n{e}"))
        }
        self.refresh_ring();
    }
    pub(super) fn toggle_ring(&mut self, pin: bool) {
        let mut config = self.data.ring.clone();
        if pin {
            config.pin_ring = !config.pin_ring
        } else {
            config.popup_at_cursor = !config.popup_at_cursor
        }
        self.store_ring(config);
    }
    fn open_slot(&mut self, i: usize) {
        let slot = &self.data.ring.slots[i];
        let target = self.data.slot_target(slot);
        if !self.data.ring.pin_ring {
            self.ring.hide()
        }
        if !target.is_some_and(|s| super::config::launch(&s, "", &slot.working_directory)) {
            self.log(&format!("圆环打开失败 · {}", slot.name));
            warn("圆环目标不存在或无法打开，请右键重新绑定。")
        } else {
            self.log(&format!("圆环启动 · {}", slot.name));
        }
    }
    pub(super) fn slot_menu(&mut self, owner: HWND, i: usize) {
        let mut ring = self.data.ring.clone();
        let slot = &mut ring.slots[i];
        let mut choices = vec!["选择应用或文件…", "选择文件夹…", "绑定网站…"];
        if !slot.launch_target.is_empty() {
            choices.extend(["打开", "重命名…", "清空槽位"]);
            if !slot.is_url {
                choices.push("打开所在文件夹")
            }
        }
        let count = choices.len();
        choices.extend([
            if ring.pin_ring {
                "取消固定圆环"
            } else {
                "固定圆环"
            },
            if ring.popup_at_cursor {
                "在屏幕中心显示"
            } else {
                "在鼠标位置显示"
            },
            "关闭圆环",
        ]);
        let Some(action) = choose(owner, choices) else {
            return;
        };
        match action {
            0..=2 => {
                let target = if action == 2 {
                    let address = dialogs::input(
                        owner,
                        "网站地址（http 或 https）",
                        if slot.is_url {
                            &slot.launch_target
                        } else {
                            "https://"
                        },
                    );
                    if address
                        .as_ref()
                        .is_some_and(|url| !super::config::website(url))
                    {
                        warn("请填写完整的 http 或 https 网站地址。");
                        return;
                    }
                    address
                } else {
                    dialogs::pick(owner, action == 1, false)
                };
                let Some(target) = target else { return };
                match self.data.bind(i, &target) {
                    Ok(value) => *slot = value,
                    Err(e) => {
                        warn(&format!("无法绑定此目标。\n{e}"));
                        return;
                    }
                }
            }
            3 if action < count => {
                self.open_slot(i);
                return;
            }
            4 if action < count => {
                let Some(name) = dialogs::input(owner, "圆环图标名称", &slot.name) else {
                    return;
                };
                slot.name = name;
            }
            5 if action < count => {
                if !confirm(owner, &format!("清空「{}」？原文件会保留。", slot.name)) {
                    return;
                }
                *slot = Slot {
                    index: i,
                    ..Default::default()
                };
            }
            6 if action < count => {
                if !Path::new(&slot.original_path)
                    .parent()
                    .and_then(|p| p.is_dir().then(|| p.to_str()).flatten())
                    .is_some_and(|p| super::config::launch(p, "", ""))
                {
                    warn("找不到原始文件夹。")
                }
                return;
            }
            a if a == count => ring.pin_ring = !ring.pin_ring,
            a if a == count + 1 => ring.popup_at_cursor = !ring.popup_at_cursor,
            _ => {
                self.ring.hide();
                return;
            }
        }
        self.store_ring(ring);
    }
    fn bind_items(&mut self, x: i32, y: i32, payload: Payload) {
        let mut ring = self.data.ring.clone();
        let Some(index) = self
            .ring
            .index(x, y)
            .or_else(|| ring.slots.iter().position(|s| s.launch_target.is_empty()))
        else {
            return;
        };
        let n = payload.count;
        if n == 0 {
            return;
        }
        if !ring.slots[index].launch_target.is_empty()
            && !confirm(
                self.ring.hwnd,
                &format!("替换第 {} 个槽位的快捷方式？", index + 1),
            )
        {
            return;
        }
        let mut changed = 0;
        for target in payload.items {
            let Some(dest) = (0..8)
                .map(|k| (index + k) % 8)
                .find(|&k| ring.slots[k].launch_target.is_empty() || (k == index && changed == 0))
            else {
                break;
            };
            if let Ok(slot) = self.data.bind(dest, &target) {
                ring.slots[dest] = slot;
                changed += 1
            }
        }
        if changed > 0 {
            self.store_ring(ring)
        }
        if changed < n {
            warn(&format!(
                "共拖入 {n} 项，已绑定 {changed} 项。请检查槽位和文件是否可用。"
            ))
        }
    }
    pub(super) fn finish_drop(&mut self) {
        if let Some((pt, payload)) = self.ring.pending.take() {
            if self.ring.visible {
                self.bind_items(
                    pt.x - self.ring.origin.0,
                    pt.y - self.ring.origin.1,
                    payload,
                );
            }
        }
    }
    pub(super) unsafe fn ring_message(&mut self, msg: u32, w: WPARAM, l: LPARAM) -> bool {
        if !self.ring.visible {
            return false;
        }
        let hwnd = self.ring.hwnd;
        let slot = || ((l.0 as i16 as i32), ((l.0 >> 16) as i16 as i32));
        match msg {
            WM_CLOSE | WM_DISPLAYCHANGE => self.ring.hide(),
            WM_ACTIVATE
                if (w.0 & 0xffff) == WA_INACTIVE as usize
                    && !self.data.ring.pin_ring
                    && self.ring.active()
                    && self.ring.pressed.is_none() =>
            {
                self.ring.hide()
            }
            WM_TIMER => {
                let p = cursor();
                if !self.data.ring.pin_ring
                    && self.ring.active()
                    && self.ring.pressed.is_none()
                    && WindowFromPoint(p) != hwnd
                    && [VK_LBUTTON, VK_RBUTTON, VK_MBUTTON]
                        .into_iter()
                        .any(|k| GetAsyncKeyState(k.0 as i32) < 0)
                {
                    self.ring.hide();
                } else {
                    let hover = self
                        .ring
                        .index(p.x - self.ring.origin.0, p.y - self.ring.origin.1);
                    if hover != self.ring.hover {
                        self.ring.hover = hover;
                        let _ = self.ring.render(&self.data.ring);
                    }
                }
            }
            WM_LBUTTONDOWN => {
                let (x, y) = slot();
                self.ring.pressed = self.ring.index(x, y);
                if self.ring.pressed.is_some() {
                    SetCapture(hwnd);
                }
            }
            WM_CAPTURECHANGED => {
                self.ring.pressed = None;
            }
            WM_LBUTTONUP => {
                let (x, y) = slot();
                let src = self.ring.pressed.take();
                if GetCapture() == hwnd {
                    let _ = ReleaseCapture();
                }
                match (src, self.ring.index(x, y)) {
                    (Some(i), Some(j)) if i != j => {
                        let mut ring = self.data.ring.clone();
                        ring.swap(i, j);
                        self.store_ring(ring);
                    }
                    (Some(i), Some(_)) if self.data.ring.slots[i].launch_target.is_empty() => {
                        self.slot_menu(hwnd, i)
                    }
                    (Some(i), Some(_)) => self.open_slot(i),
                    (None, None) => self.ring.hide(),
                    _ => {}
                }
            }
            WM_RBUTTONUP => {
                let (x, y) = slot();
                if let Some(i) = self.ring.index(x, y) {
                    self.slot_menu(hwnd, i)
                } else {
                    match choose(
                        hwnd,
                        [
                            if self.data.ring.pin_ring {
                                "取消固定圆环"
                            } else {
                                "固定圆环"
                            },
                            if self.data.ring.popup_at_cursor {
                                "在屏幕中心显示"
                            } else {
                                "在鼠标位置显示"
                            },
                            "关闭圆环",
                        ],
                    ) {
                        Some(0) => self.toggle_ring(true),
                        Some(1) => self.toggle_ring(false),
                        Some(2) => self.ring.hide(),
                        _ => {}
                    }
                }
                self.ring.arm();
            }
            WM_KEYDOWN if w.0 == VK_ESCAPE.0 as usize => self.ring.hide(),
            WM_KEYDOWN if (49..=56).contains(&w.0) && l.0 & (1 << 30) == 0 => {
                let index = w.0 - 49;
                if self.data.ring.slots[index].launch_target.is_empty() {
                    self.slot_menu(hwnd, index)
                } else {
                    self.open_slot(index)
                }
            }
            WM_DROPFILES => {
                let files = HDROP(w.0 as _);
                let mut p = POINT::default();
                if DragQueryPoint(files, &mut p).as_bool() {
                    self.bind_items(p.x, p.y, Payload::files(files))
                }
            }
            drop_target::DROPPED => self.finish_drop(),
            _ => return false,
        }
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn slot_hit_testing_matches_legacy_order_and_dpi() {
        assert!(center(0).0 < MID && center(1).0 > MID);
        for scale in [1.0, 1.25, 1.5, 2.0] {
            let p = Panel {
                scale,
                ..Default::default()
            };
            for i in 0..8 {
                let (x, y) = center(i);
                assert_eq!(
                    p.index((x as f64 * scale) as i32, (y as f64 * scale) as i32),
                    Some(i)
                )
            }
        }
        assert_eq!(hit(MID, MID), None);
    }
}
