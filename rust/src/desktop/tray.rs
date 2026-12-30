use std::sync::{
    atomic::{AtomicBool, Ordering},
    OnceLock,
};
use std::time::{Duration, Instant};
use windows::{
    core::{w, PCWSTR},
    Win32::{
        Foundation::{HINSTANCE, HWND, LPARAM, WPARAM},
        System::LibraryLoader::GetModuleHandleW,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

pub const TRAY_CALLBACK: u32 = WM_APP + 12;
static RECREATE: AtomicBool = AtomicBool::new(false);

pub fn taskbar_created(msg: u32) -> bool {
    static MESSAGE: OnceLock<u32> = OnceLock::new();
    let wanted = *MESSAGE.get_or_init(|| unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) });
    if msg == wanted && wanted != 0 {
        RECREATE.store(true, Ordering::Release);
        return true;
    }
    false
}

fn route(event: u32) -> Option<u32> {
    match event {
        WM_RBUTTONUP | WM_CONTEXTMENU => Some(WM_APP + 10),
        WM_LBUTTONUP => Some(WM_APP + 11),
        _ => None,
    }
}

pub fn tray_callback(hwnd: HWND, l: LPARAM) {
    if let Some(message) = route(l.0 as u32) {
        unsafe {
            let _ = PostMessageW(Some(hwnd), message, WPARAM(0), LPARAM(0));
        }
    }
}

// Preserve the required terminator and never cut a UTF-16 surrogate pair.
fn text<const N: usize>(s: &str) -> [u16; N] {
    let mut buf = [0; N];
    let mut offset = 0;
    for ch in s.chars().take_while(|&ch| ch != '\0') {
        if offset + ch.len_utf16() >= N {
            break;
        }
        offset += ch.encode_utf16(&mut buf[offset..]).len();
    }
    buf
}

pub(super) struct Tray {
    data: NOTIFYICONDATAW,
    shell: Option<HWND>,
    checked: Instant,
}

impl Tray {
    pub fn new(hwnd: HWND) -> Self {
        let icon = unsafe {
            // LoadIcon returns a shared resource. Its lifetime is the containing module's.
            GetModuleHandleW(None)
                .and_then(|h| {
                    LoadIconW(
                        Some(HINSTANCE(h.0)),
                        PCWSTR(std::ptr::without_provenance(1)),
                    )
                })
                .or_else(|_| LoadIconW(None, IDI_APPLICATION))
                .unwrap_or_default()
        };
        let mut tray = Self {
            data: NOTIFYICONDATAW {
                cbSize: size_of::<NOTIFYICONDATAW>() as u32,
                hWnd: hwnd,
                uID: 1,
                uFlags: NIF_ICON | NIF_MESSAGE | NIF_TIP,
                uCallbackMessage: TRAY_CALLBACK,
                hIcon: icon,
                szTip: text("清桌 · 左键打开桌面，右键打开菜单"),
                ..Default::default()
            },
            shell: None,
            checked: Instant::now(),
        };
        tray.refresh();
        tray
    }

    pub fn refresh(&mut self) {
        unsafe {
            let shell = FindWindowW(w!("Shell_TrayWnd"), None).ok();
            if RECREATE.swap(false, Ordering::AcqRel) {
                self.shell = None;
            }
            if self.shell.is_some() && self.checked.elapsed() >= Duration::from_secs(30) {
                self.checked = Instant::now();
                if !Shell_NotifyIconW(NIM_MODIFY, &self.data).as_bool() {
                    self.shell = None;
                }
            }
            if shell.is_none() {
                self.shell = None;
            } else if self.shell != shell
                && (Shell_NotifyIconW(NIM_ADD, &self.data).as_bool()
                    || Shell_NotifyIconW(NIM_MODIFY, &self.data).as_bool())
            {
                self.shell = shell;
                self.checked = Instant::now();
            }
        }
    }

    pub fn notify(&self, title: &str, body: &str) {
        if body.trim().is_empty() {
            return;
        }
        let data = NOTIFYICONDATAW {
            uFlags: NIF_INFO,
            szInfoTitle: text(title),
            szInfo: text(body),
            dwInfoFlags: NIIF_INFO,
            ..self.data
        };
        unsafe {
            let _ = Shell_NotifyIconW(NIM_MODIFY, &data);
        }
    }
}

impl Drop for Tray {
    fn drop(&mut self) {
        unsafe {
            let _ = Shell_NotifyIconW(NIM_DELETE, &self.data);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tray_messages_and_utf16_boundaries() {
        assert_eq!(route(WM_LBUTTONUP), Some(WM_APP + 11));
        assert_eq!(route(WM_RBUTTONUP), Some(WM_APP + 10));
        assert_eq!(route(WM_MOUSEMOVE), None);
        assert_eq!(text::<3>("清💡"), ['清' as u16, 0, 0]);
        assert_eq!(&text::<4>("清💡桌"), &['清' as u16, 0xd83d, 0xdca1, 0]);
        assert_eq!(text::<3>("A\0B"), [65, 0, 0]);
    }
}
