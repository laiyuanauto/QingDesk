mod config;
mod drop_target;
mod edit;
mod explorer;
mod hook;
mod ring;
mod shape;

use crate::{paint::Canvas, warn};
use config::{Kind, Profile};
use hook::{Event, Listener};
use shape::Point;
use std::{
    cell::{Cell, RefCell},
    rc::{Rc, Weak},
    time::Duration,
};
use windows::{
    core::w,
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            Shell::{DragFinish, HDROP},
            WindowsAndMessaging::*,
        },
    },
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Action {
    DesktopDrawer,
    DockSettings,
}

pub struct Gestures(Rc<UiState>);

thread_local! {static UI:RefCell<Weak<UiState>>=const{RefCell::new(Weak::new())};}

// A modal Win32 menu can dispatch back into the ring, OLE target or timer.
// Move the UI out for the duration of one operation. Reentrant calls see it as busy.
struct UiState(Cell<Option<Box<Ui>>>);

impl UiState {
    fn with<T>(&self, f: impl FnOnce(&mut Ui) -> T) -> Option<T> {
        let mut ui = self.0.take()?;
        let result = f(&mut ui);
        self.0.set(Some(ui));
        Some(result)
    }
}

fn current() -> Option<Rc<UiState>> {
    UI.with(|cell| cell.try_borrow().ok()?.upgrade())
}

struct Ui {
    data: Profile,
    listener: Option<Listener>,
    trail: HWND,
    ring: ring::Panel,
    action: Option<Action>,
    log: Vec<String>,
}

impl Gestures {
    pub fn new() -> Self {
        Self::from_profile(Profile::load())
    }
    fn from_profile(data: Profile) -> Self {
        let ui = Ui {
            data,
            listener: None,
            trail: HWND::default(),
            ring: ring::Panel::default(),
            action: None,
            log: Vec::new(),
        };
        let state = Rc::new(UiState(Cell::new(Some(Box::new(ui)))));
        UI.with(|cell| *cell.borrow_mut() = Rc::downgrade(&state));
        Self(state)
    }
    pub fn preferred(&self) -> bool {
        self.0.with(|ui| ui.data.settings.enabled).unwrap_or(false)
    }
    pub fn enabled(&self) -> bool {
        self.0.with(|ui| ui.enabled()).unwrap_or(false)
    }
    pub fn enable(&mut self, enabled: bool) -> Result<(), String> {
        self.0
            .with(|ui| ui.enable(enabled))
            .unwrap_or_else(|| Err("手势设置正在使用，请稍后重试。".into()))
    }
    pub fn show_ring(&mut self) {
        self.0.with(Ui::show_ring);
    }
    pub fn resume(&mut self) {
        self.0.with(|ui| {
            ui.action = None;
            ui.hide_trail();
            if let Some(listener) = ui.listener.as_ref().filter(|s| s.running()) {
                listener.resume();
            } else if ui.data.settings.enabled && ui.enable(true).is_err() {
                ui.log("唤醒后未能恢复手势，请选择「修复鼠标监听」。");
            }
        });
    }
    pub fn take_action(&mut self) -> Option<Action> {
        self.0.with(|ui| ui.action.take()).flatten()
    }
    pub fn take_warnings(&self) -> Option<String> {
        self.0
            .with(|ui| {
                let warnings = std::mem::take(&mut ui.data.warnings);
                (!warnings.is_empty()).then(|| warnings.join("\n"))
            })
            .flatten()
    }
    pub fn tick(&mut self) {
        self.0.with(|ui| {
            if ui.listener.as_ref().is_some_and(|s| !s.running()) {
                ui.listener = None;
                ui.data
                    .warnings
                    .push("鼠标监听意外停止，请选择「修复鼠标监听」。");
                ui.hide_trail();
            }
            // A nested modal loop may already have consumed the posted OLE notification.
            ui.finish_drop();
            ui.receive();
        });
    }
    pub fn settings(&mut self, owner: HWND) {
        self.0.with(|ui| {
            let previous = ui.enabled();
            let _ = ui.enable(false);
            ui.ring.hide();
            if !ui.data.warnings.is_empty() {
                warn(&ui.data.warnings.join("\n"));
                ui.data.warnings.clear()
            }
            let (enabled, open) = edit::settings(owner, ui, previous);
            if let Err(e) = ui.enable(enabled) {
                warn(&e)
            }
            if open {
                ui.show_ring()
            }
        });
    }
}
impl Drop for Ui {
    fn drop(&mut self) {
        self.listener = None;
        self.ring.hide();
        self.ring.registration = None;
        for window in [self.ring.hwnd, self.trail] {
            if !window.is_invalid() {
                unsafe {
                    let _ = DestroyWindow(window);
                }
            }
        }
    }
}

unsafe extern "system" fn window_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let handled = current()
        .and_then(|state| {
            state.with(|ui| {
                if hwnd == ui.trail {
                    match msg {
                        hook::NOTIFY => ui.receive(),
                        WM_TIMER | WM_CLOSE => ui.hide_trail(),
                        _ => return false,
                    }
                    true
                } else if hwnd == ui.ring.hwnd {
                    ui.ring_message(msg, wparam, lparam)
                } else {
                    false
                }
            })
        })
        .unwrap_or(false);
    if msg == WM_DROPFILES {
        DragFinish(HDROP(wparam.0 as _));
        return LRESULT(0);
    }
    if handled || msg == WM_CLOSE {
        LRESULT(0)
    } else {
        DefWindowProcW(hwnd, msg, wparam, lparam)
    }
}

fn overlay(transparent: bool) -> Result<HWND, String> {
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None).map_err(|e| e.to_string())?.0);
        let class = w!("QingDeskRustGestures");
        RegisterClassW(&WNDCLASSW {
            hInstance: instance,
            lpszClassName: class,
            lpfnWndProc: Some(window_proc),
            hCursor: LoadCursorW(None, IDC_HAND).map_err(|e| e.to_string())?,
            ..Default::default()
        });
        let mut style = WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TOPMOST;
        if transparent {
            style |= WS_EX_NOACTIVATE | WS_EX_TRANSPARENT
        }
        let title = if transparent {
            w!("清桌 · 手势轨迹")
        } else {
            w!("清桌 · 圆环快捷面板")
        };
        let hwnd = CreateWindowExW(
            style,
            class,
            title,
            WS_POPUP,
            0,
            0,
            1,
            1,
            None,
            None,
            Some(instance),
            None,
        )
        .map_err(|e| e.to_string())?;
        Ok(hwnd)
    }
}
fn cursor() -> POINT {
    let mut p = POINT::default();
    unsafe {
        let _ = GetCursorPos(&mut p);
    }
    p
}

fn place(bounds: RECT, center: POINT, w: i32, h: i32) -> (i32, i32) {
    (
        (center.x - w / 2).clamp(bounds.left, (bounds.right - w).max(bounds.left)),
        (center.y - h / 2).clamp(bounds.top, (bounds.bottom - h).max(bounds.top)),
    )
}
fn draw_path(canvas: &Canvas, points: &[Point], left: i32, top: i32, width: i32) {
    for pair in points.windows(2) {
        let a = pair[0];
        let b = pair[1];
        canvas.line(
            a.x as i32 - left,
            a.y as i32 - top,
            b.x as i32 - left,
            b.y as i32 - top,
            width,
            0xff46dfc5,
        )
    }
}

// Keep the most recent part of a very large multi-monitor stroke in a 4 MiB DIB.
fn trail_bounds(points: &[Point], margin: i32) -> Option<(&[Point], RECT)> {
    let last = points.last()?;
    let (mut left, mut top, mut right, mut bottom) = (last.x, last.y, last.x, last.y);
    let mut result = None;
    for (i, p) in points.iter().enumerate().rev().skip(1) {
        left = left.min(p.x);
        top = top.min(p.y);
        right = right.max(p.x);
        bottom = bottom.max(p.y);
        let w = (right - left) as i64 + 2 * i64::from(margin);
        let h = (bottom - top) as i64 + 2 * i64::from(margin);
        if w > 32768 || h > 32768 || w * h > 1024 * 1024 {
            break;
        }
        result = Some((
            &points[i..],
            RECT {
                left: (left as i32).checked_sub(margin)?,
                top: (top as i32).checked_sub(margin)?,
                right: (right as i32).checked_add(margin)?,
                bottom: (bottom as i32).checked_add(margin)?,
            },
        ));
    }
    result
}
impl Ui {
    fn enabled(&self) -> bool {
        self.listener.as_ref().is_some_and(Listener::running)
    }
    fn enable(&mut self, enabled: bool) -> Result<(), String> {
        if !enabled {
            self.listener = None;
            self.hide_trail();
        } else if !self.enabled() {
            if self.trail.is_invalid() {
                self.trail = overlay(true)?
            }
            self.listener = Some(Listener::start(self.trail, &self.data.settings)?);
        }
        Ok(())
    }
    fn receive(&mut self) {
        let mut preview = None;
        while let Some((timestamp, event)) = self.listener.as_ref().and_then(Listener::next_event) {
            // A release or cancellation in the queue supersedes the pending preview.
            preview = None;
            // Modal dialogs can run nested message loops. Never execute a stale gesture.
            if timestamp.elapsed() > Duration::from_secs(1) {
                self.hide_trail();
                continue;
            }
            match event {
                Event::Preview(points, scale) => preview = Some((points, scale)),
                Event::Complete(points, scale) => self.complete(&points, scale),
                Event::Cancel => self.hide_trail(),
                Event::ReplayFailed => self.feedback("无法恢复右键菜单", false),
            }
        }
        if let Some((points, scale)) = preview {
            self.preview(&points, scale);
        }
    }
    fn hide_trail(&self) {
        if self.trail.is_invalid() {
            return;
        }
        unsafe {
            let _ = KillTimer(Some(self.trail), 1);
            let _ = ShowWindow(self.trail, SW_HIDE);
        }
    }
    fn render_trail(&self, canvas: Canvas, x: i32, y: i32, duration: u32) {
        if canvas.show(self.trail, x, y).is_err() {
            return;
        }
        unsafe {
            let _ = ShowWindow(self.trail, SW_SHOWNOACTIVATE);
            SetTimer(Some(self.trail), 1, duration, None);
        }
    }
    fn preview(&self, points: &[Point], scale: f64) {
        let Some((points, bounds)) = trail_bounds(points, (6. * scale) as i32) else {
            self.hide_trail();
            return;
        };
        let RECT {
            left,
            top,
            right,
            bottom,
        } = bounds;
        if let Ok(canvas) = Canvas::new(right - left, bottom - top, 1.) {
            draw_path(&canvas, points, left, top, (4. * scale) as i32);
            self.render_trail(canvas, left, top, 16000);
        }
    }
    fn log(&mut self, text: &str) {
        if self.log.len() >= 30 {
            self.log.remove(0);
        }
        let t = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() };
        self.log.push(format!(
            "{:02}:{:02}:{:02}　{text}",
            t.wHour, t.wMinute, t.wSecond
        ));
    }
    fn feedback(&mut self, text: &str, ok: bool) {
        self.log(text);
        if !self.data.settings.show_trail {
            if !ok {
                warn(text)
            }
            return;
        }
        let p = cursor();
        if let Some((work, scale)) = hook::display(p) {
            if let Ok(c) = Canvas::new(240, 42, scale as f32) {
                c.rect(0, 0, 240, 42, 21, 0xf0202736);
                c.text(
                    10,
                    0,
                    220,
                    42,
                    text,
                    14,
                    if ok { 0xff80ecd1 } else { 0xffffbf94 },
                );
                let (x, y) = place(
                    work,
                    POINT {
                        x: p.x,
                        y: p.y + (42. * scale) as i32,
                    },
                    (240. * scale) as i32,
                    (42. * scale) as i32,
                );
                self.render_trail(c, x, y, 950);
            }
        }
    }
    fn complete(&mut self, points: &[Point], scale: f64) {
        self.hide_trail();
        let prefs = &self.data.settings;
        let result = shape::recognize(
            points,
            prefs
                .rules
                .iter()
                .enumerate()
                .filter(|(_, r)| r.enabled)
                .map(|(i, r)| (i, r.points.as_slice())),
            prefs.minimum_length * scale,
            prefs.threshold,
        );
        let i = match result {
            Ok(i) => i,
            Err(reason) => {
                if prefs.show_trail {
                    self.feedback(reason, false)
                } else {
                    self.log(reason)
                }
                return;
            }
        };
        let rule = &prefs.rules[i];
        let name = rule.name.clone();
        let ok = match rule.kind {
            Kind::RingLauncher => {
                self.log(&name);
                self.show_ring();
                return;
            }
            Kind::DesktopDrawer => {
                self.action = Some(Action::DesktopDrawer);
                true
            }
            Kind::DockSettings => {
                self.action = Some(Action::DockSettings);
                true
            }
            kind => config::target(rule).is_some_and(|p| {
                config::launch(
                    &p,
                    if kind == Kind::Application {
                        &rule.arguments
                    } else {
                        ""
                    },
                    "",
                )
            }),
        };
        if ok {
            self.feedback(&name, true)
        } else {
            self.feedback(&format!("无法打开「{name}」"), false)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn oversized_trails_show_the_recent_segment_within_budget() {
        let points = [
            Point::at(-3000, -3000),
            Point::at(-200, 0),
            Point::at(800, 900),
        ];
        let (visible, bounds) = trail_bounds(&points, 6).unwrap();
        assert_eq!(visible.len(), 2);
        assert_eq!((bounds.left, bounds.top), (-206, -6));
        assert_eq!((bounds.right, bounds.bottom), (806, 906));
        assert!(trail_bounds(&points[..2], 6).is_none());
        assert!(trail_bounds(&[Point::at(i32::MAX, 0); 2], 6).is_none());
    }

    #[test]
    fn resume_clears_stale_action_and_respects_disabled_gestures() {
        let mut profile = Profile::default();
        profile.settings.enabled = false;
        let mut gestures = Gestures::from_profile(profile);
        gestures
            .0
            .with(|ui| ui.action = Some(Action::DesktopDrawer));
        gestures.resume();
        assert_eq!(gestures.take_action(), None);
        assert!(!gestures.enabled());
        assert!(gestures.0.with(|ui| ui.trail.is_invalid()).unwrap());
    }

    #[test]
    fn nested_modal_callbacks_leave_pending_actions_intact() {
        let mut gestures = Gestures::from_profile(Profile::default());
        let state = current().unwrap();
        state
            .with(|ui| {
                ui.action = Some(Action::DesktopDrawer);
                ui.ring.pending = Some((
                    POINTL::default(),
                    drop_target::Payload {
                        count: 0,
                        items: vec![],
                    },
                ));
                ui.data.warnings.push("test");
                assert!(!gestures.enabled());
                assert!(!gestures.preferred());
                assert!(gestures.enable(false).is_err());
                gestures.settings(HWND::default());
                gestures.show_ring();
                gestures.tick();
                assert!(ui.ring.pending.is_some());
                assert_eq!(gestures.take_warnings(), None);
                assert!(gestures.take_action().is_none());
                assert!(current().unwrap().with(|_| ()).is_none());
                assert!(ui.ring.hwnd.is_invalid());
            })
            .unwrap();
        assert!(gestures.preferred());
        gestures.tick();
        assert!(state.with(|ui| ui.ring.pending.is_none()).unwrap());
        assert_eq!(gestures.take_warnings().as_deref(), Some("test"));
        assert_eq!(gestures.take_warnings(), None);
        assert_eq!(gestures.take_action(), Some(Action::DesktopDrawer));
        assert_eq!(gestures.take_action(), None);
    }
}
