mod startup;
mod tray;

use crate::guard::{self, Guard};
use std::time::{Duration, Instant};
pub use tray::{taskbar_created, tray_callback, TRAY_CALLBACK};
use windows::Win32::{
    Foundation::{HWND, LPARAM, POINT, RECT, WPARAM},
    Graphics::Dwm::{DwmGetWindowAttribute, DWMWA_CLOAKED},
    UI::WindowsAndMessaging::*,
};

pub const GUARD_FAILED: u32 = WM_APP + 13;

pub struct Desktop {
    hwnd: HWND,
    tray: tray::Tray,
    guard: Option<Guard>,
    pending_recovery: bool,
    taskbar: bool,
    icons_hidden: bool,
    peek_until: Option<Instant>,
}

impl Desktop {
    pub fn new(hwnd: HWND) -> Self {
        let pending_recovery = !guard::recover_orphans(None);
        Self {
            hwnd,
            tray: tray::Tray::new(hwnd),
            guard: None,
            pending_recovery,
            taskbar: false,
            icons_hidden: false,
            peek_until: None,
        }
    }

    pub fn set_taskbar(&mut self, enabled: bool) -> Result<(), String> {
        self.taskbar = enabled;
        self.peek_until = None;
        self.sync()
    }

    pub fn set_icons_hidden(&mut self, hidden: bool) -> Result<(), String> {
        self.icons_hidden = hidden;
        self.sync()
    }

    pub fn peek(&mut self) {
        if self.taskbar {
            self.peek_until = (!self.peeking()).then(|| Instant::now() + Duration::from_secs(12));
            let _ = self.sync();
        }
    }

    pub fn peeking(&self) -> bool {
        self.peek_until.is_some()
    }

    fn sync(&mut self) -> Result<(), String> {
        if !self.taskbar && !self.icons_hidden {
            self.pending_recovery |= self.guard.is_some();
            self.guard = None;
            return Ok(());
        }
        if self.guard.is_none() {
            match Guard::start(self.hwnd) {
                Ok(guard) => self.guard = Some(guard),
                Err(e) => {
                    self.taskbar = false;
                    self.icons_hidden = false;
                    return Err(e);
                }
            }
        }
        let replace = self.taskbar && !self.peeking() && !cloaked(self.hwnd);
        if let Some(guard) = &mut self.guard {
            if !guard.sync(replace, self.icons_hidden) {
                self.taskbar = false;
                self.icons_hidden = false;
                self.peek_until = None;
                self.pending_recovery = true;
                self.guard = None;
                unsafe {
                    let _ = PostMessageW(Some(self.hwnd), GUARD_FAILED, WPARAM(0), LPARAM(0));
                }
                return Err("清桌无法安全接管系统界面，已停止隐藏任务栏和桌面图标。".into());
            }
        }
        Ok(())
    }

    pub fn tick(&mut self) {
        self.tray.refresh();
        if self.pending_recovery {
            self.pending_recovery = !guard::recover_orphans(self.guard.as_ref());
        }
        if self.peek_until.is_some_and(|t| Instant::now() >= t) && !over_taskbar() {
            self.peek_until = None;
        }
        unsafe {
            // Win+D may minimize the Dock. Leave deliberate fullscreen hides to the UI.
            if self.taskbar && IsIconic(self.hwnd).as_bool() && !cloaked(self.hwnd) {
                let _ = ShowWindowAsync(self.hwnd, SW_SHOWNOACTIVATE);
            }
        }
        let _ = self.sync();
    }

    pub fn startup(&self) -> bool {
        startup::enabled()
    }

    pub fn set_startup(&self, enable: bool) -> Result<(), String> {
        startup::set(enable)
    }

    pub fn notify(&self, title: &str, body: &str) {
        self.tray.notify(title, body);
    }
}

impl Drop for Desktop {
    fn drop(&mut self) {
        self.guard = None;
        // The tray icon is removed by Tray::drop once the Windows taskbar is available.
    }
}

fn cloaked(hwnd: HWND) -> bool {
    let mut value = 0u32;
    unsafe {
        let _ = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, (&raw mut value).cast(), 4);
    }
    value != 0
}

fn over_taskbar() -> bool {
    let mut pt = POINT::default();
    unsafe {
        GetCursorPos(&mut pt).is_ok()
            && guard::bars().any(|hwnd| {
                let mut rect = RECT::default();
                IsWindowVisible(hwnd).as_bool()
                    && GetWindowRect(hwnd, &mut rect).is_ok()
                    && (rect.left..rect.right).contains(&pt.x)
                    && (rect.top..rect.bottom).contains(&pt.y)
            })
    }
}
