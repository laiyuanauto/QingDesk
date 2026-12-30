//! Alt+A: a frozen, physical-pixel snapshot. Nothing is saved to disk.
use std::sync::atomic::{AtomicBool, Ordering};
use windows::{
    core::{w, Owned},
    Win32::{
        Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
        Graphics::Gdi::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            Input::KeyboardAndMouse::{
                GetAsyncKeyState, GetCapture, ReleaseCapture, SetCapture, VK_ESCAPE,
            },
            WindowsAndMessaging::*,
        },
    },
};

#[link(name = "user32")]
extern "system" {
    fn OpenClipboard(owner: HWND) -> i32;
    fn EmptyClipboard() -> i32;
    fn SetClipboardData(format: u32, bitmap: HBITMAP) -> HBITMAP;
    fn CloseClipboard() -> i32;
}

pub fn capture() -> Result<(), String> {
    static ACTIVE: AtomicBool = AtomicBool::new(false);
    if ACTIVE.swap(true, Ordering::AcqRel) {
        return Ok(());
    }
    // Caller is the per-monitor DPI aware UI thread.
    let result = unsafe { run() };
    ACTIVE.store(false, Ordering::Release);
    result
}

struct Surface {
    dc: HDC,
    bitmap: Owned<HBITMAP>,
    previous: HGDIOBJ,
}

impl Surface {
    unsafe fn new(source: HDC, width: i32, height: i32) -> Result<Self, String> {
        let bitmap = Owned::new(CreateCompatibleBitmap(source, width, height));
        if bitmap.is_invalid() {
            return Err("无法分配截图位图".into());
        }
        let dc = CreateCompatibleDC(Some(source));
        if dc.is_invalid() {
            return Err("无法创建截图绘图环境".into());
        }
        let previous = SelectObject(dc, HGDIOBJ(bitmap.0));
        if previous.is_invalid() {
            let _ = DeleteDC(dc);
            return Err("无法选择截图位图".into());
        }
        Ok(Self {
            dc,
            bitmap,
            previous,
        })
    }

    unsafe fn copy(source: HDC, r: RECT, op: ROP_CODE) -> Result<Self, String> {
        let (width, height) = (r.right - r.left, r.bottom - r.top);
        let target = Self::new(source, width, height)?;
        BitBlt(
            target.dc,
            0,
            0,
            width,
            height,
            Some(source),
            r.left,
            r.top,
            op,
        )
        .map_err(|e| format!("复制截图失败：{e}"))?;
        Ok(target)
    }

    fn into_bitmap(mut self) -> Owned<HBITMAP> {
        // Drop restores the DC before the clipboard receives the bitmap.
        std::mem::take(&mut self.bitmap)
    }
}

impl Drop for Surface {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.previous);
            let _ = DeleteDC(self.dc);
        }
    }
}

unsafe fn publish(owner: HWND, bitmap: Owned<HBITMAP>) -> Result<(), String> {
    const CF_BITMAP: u32 = 2;
    for attempt in 0..5 {
        if OpenClipboard(owner) != 0 {
            let ok = EmptyClipboard() != 0 && !SetClipboardData(CF_BITMAP, *bitmap).is_invalid();
            CloseClipboard();
            if ok {
                std::mem::forget(bitmap); // Windows owns it now.
                return Ok(());
            }
            return Err("截图写入剪贴板失败".into());
        }
        if attempt < 4 {
            std::thread::sleep(std::time::Duration::from_millis(35));
        }
    }
    Err("剪贴板正被占用，请稍后重试".into())
}

fn selection(bounds: RECT, a: POINT, b: POINT) -> Option<RECT> {
    let x = |v: i32| v.clamp(bounds.left, bounds.right) - bounds.left;
    let y = |v: i32| v.clamp(bounds.top, bounds.bottom) - bounds.top;
    let r = RECT {
        left: x(a.x.min(b.x)),
        top: y(a.y.min(b.y)),
        right: x(a.x.max(b.x)),
        bottom: y(a.y.max(b.y)),
    };
    (r.right > r.left && r.bottom > r.top).then_some(r)
}

const CANCEL: u32 = WM_APP + 1;

unsafe extern "system" fn overlay_proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match msg {
        WM_CLOSE | WM_CANCELMODE | WM_KILLFOCUS | WM_CAPTURECHANGED | WM_DISPLAYCHANGE => {
            let _ = PostMessageW(Some(hwnd), CANCEL, WPARAM(0), LPARAM(0));
            LRESULT(0)
        }
        WM_ERASEBKGND => LRESULT(1),
        _ => DefWindowProcW(hwnd, msg, w, l),
    }
}

fn captured_selection(
    bounds: RECT,
    start: Option<POINT>,
    end: POINT,
    owns_capture: bool,
) -> Option<RECT> {
    if !owns_capture {
        return None;
    }
    selection(bounds, start?, end)
}

unsafe fn run() -> Result<(), String> {
    let left = GetSystemMetrics(SM_XVIRTUALSCREEN);
    let top = GetSystemMetrics(SM_YVIRTUALSCREEN);
    let width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
    let height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    if width <= 0 || height <= 0 {
        return Err("无法获取显示器尺寸".into());
    }
    let bounds = RECT {
        left,
        top,
        right: left + width,
        bottom: top + height,
    };
    let screen = GetDC(None);
    if screen.is_invalid() {
        return Err("无法访问屏幕".into());
    }
    let frame = Surface::copy(screen, bounds, SRCCOPY | CAPTUREBLT);
    ReleaseDC(None, screen);
    let frame = frame?;
    let dim = Surface::new(frame.dc, width, height)?;
    let blend = BLENDFUNCTION {
        SourceConstantAlpha: 145,
        ..Default::default()
    };
    if !PatBlt(dim.dc, 0, 0, width, height, BLACKNESS).as_bool()
        || !AlphaBlend(
            dim.dc, 0, 0, width, height, frame.dc, 0, 0, width, height, blend,
        )
        .as_bool()
    {
        return Err("无法绘制截图遮罩".into());
    }

    let class = WNDCLASSW {
        hInstance: GetModuleHandleW(None).map_err(|e| e.to_string())?.into(),
        hCursor: LoadCursorW(None, IDC_CROSS).map_err(|e| e.to_string())?,
        lpfnWndProc: Some(overlay_proc),
        lpszClassName: w!("QingDesk.Rust.Capture"),
        ..Default::default()
    };
    if RegisterClassW(&class) == 0 {
        return Err("无法注册截图窗口".into());
    }
    let result = CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
        class.lpszClassName,
        w!("清桌 · 区域截图"),
        WS_POPUP,
        left,
        top,
        width,
        height,
        None,
        None,
        Some(class.hInstance),
        None,
    )
    .map_err(|e| e.to_string())
    .and_then(|hwnd| {
        let result = choose(hwnd, bounds, frame.dc, dim.dc);
        let _ = KillTimer(Some(hwnd), 1);
        if GetCapture() == hwnd {
            let _ = ReleaseCapture();
        }
        let _ = DestroyWindow(hwnd);
        result
    });
    let _ = UnregisterClassW(class.lpszClassName, Some(class.hInstance));
    result
}

unsafe fn choose(hwnd: HWND, bounds: RECT, frame: HDC, dim: HDC) -> Result<(), String> {
    let (width, height) = (bounds.right - bounds.left, bounds.bottom - bounds.top);
    let border = Owned::new(CreateSolidBrush(COLORREF(0x00dfdc54)));
    SetWindowPos(
        hwnd,
        Some(HWND_TOPMOST),
        bounds.left,
        bounds.top,
        width,
        height,
        SWP_SHOWWINDOW,
    )
    .map_err(|e| e.to_string())?;
    // Windows can deny activation over an elevated app. Leave the topmost
    // overlay clickable and allow Escape even before it gets keyboard focus.
    let _ = SetForegroundWindow(hwnd);
    SetTimer(Some(hwnd), 1, 50, None);
    let _ = InvalidateRect(Some(hwnd), None, false);

    let mut start = None;
    let mut area: Option<RECT> = None;
    let mut msg = MSG::default();
    loop {
        // Filter to the overlay. Never dispatch the main window's timers or hotkeys here.
        match GetMessageW(&mut msg, Some(hwnd), 0, 0).0 {
            -1 => return Err("截图消息循环异常".into()),
            0 => {
                PostQuitMessage(msg.wParam.0 as i32);
                return Ok(());
            }
            _ => {}
        }
        match msg.message {
            CANCEL | WM_CLOSE | WM_RBUTTONDOWN => return Ok(()),
            WM_KEYDOWN | WM_SYSKEYDOWN if msg.wParam.0 == VK_ESCAPE.0 as usize => return Ok(()),
            WM_TIMER if msg.wParam.0 == 1 && GetAsyncKeyState(VK_ESCAPE.0.into()) < 0 => {
                return Ok(())
            }
            WM_LBUTTONDOWN => {
                SetCapture(hwnd);
                if GetCapture() != hwnd {
                    return Ok(());
                }
                start = Some(msg.pt);
            }
            WM_MOUSEMOVE => {
                if let Some(a) = start {
                    area = selection(bounds, a, msg.pt);
                    let _ = InvalidateRect(Some(hwnd), None, false);
                }
            }
            WM_LBUTTONUP => {
                if let Some(r) = captured_selection(bounds, start, msg.pt, GetCapture() == hwnd) {
                    return publish(hwnd, Surface::copy(frame, r, SRCCOPY)?.into_bitmap());
                }
                return Ok(());
            }
            WM_PAINT => {
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(hwnd, &mut ps);
                let _ = BitBlt(dc, 0, 0, width, height, Some(dim), 0, 0, SRCCOPY);
                let (x, y, text) = if let Some(r) = area {
                    let (w, h) = (r.right - r.left, r.bottom - r.top);
                    let _ = BitBlt(dc, r.left, r.top, w, h, Some(frame), r.left, r.top, SRCCOPY);
                    FrameRect(dc, &r, *border);
                    (
                        r.left.min((width - 150).max(0)),
                        (r.top - 24).max(0),
                        format!("  {w} × {h}  "),
                    )
                } else {
                    (
                        28 - bounds.left,
                        28 - bounds.top,
                        "  拖动选择区域 · 松开复制 · Esc 取消  ".into(),
                    )
                };
                SetBkColor(dc, COLORREF(0x002d231c));
                SetTextColor(dc, COLORREF(0x00ffffff));
                let _ = TextOutW(dc, x, y, &text.encode_utf16().collect::<Vec<_>>());
                let _ = EndPaint(hwnd, &ps);
            }
            _ => {
                DispatchMessageW(&msg);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn drag_completion_requires_mouse_capture_and_a_real_start() {
        let bounds = RECT {
            left: 0,
            top: 0,
            right: 80,
            bottom: 80,
        };
        let begin = POINT { x: 5, y: 6 };
        let end = POINT { x: 70, y: 74 };
        assert_eq!(
            captured_selection(bounds, Some(begin), end, true),
            selection(bounds, begin, end)
        );
        assert_eq!(captured_selection(bounds, Some(begin), end, false), None);
        assert_eq!(captured_selection(bounds, None, end, true), None);
    }

    #[test]
    fn reversed_drag_clamps_and_translates_negative_monitors() {
        let b = RECT {
            left: -100,
            top: -20,
            right: 200,
            bottom: 100,
        };
        let a = POINT { x: 30, y: 120 };
        let z = POINT { x: -110, y: -10 };
        let r = RECT {
            left: 0,
            top: 10,
            right: 130,
            bottom: 120,
        };
        assert_eq!(selection(b, a, z), Some(r));
        assert_eq!(selection(b, z, a), Some(r));
        assert!(selection(b, a, a).is_none());
        assert!(selection(b, z, POINT { x: -130, y: 50 }).is_none());
    }

    #[test]
    fn crop_preserves_only_selected_synthetic_pixels() {
        unsafe {
            // Memory DC only. No desktop capture or clipboard access.
            let seed = CreateCompatibleDC(None);
            let src = Surface::new(seed, 4, 3);
            let _ = DeleteDC(seed);
            let src = src.unwrap();
            assert!(PatBlt(src.dc, 0, 0, 4, 3, BLACKNESS).as_bool());
            assert!(SetPixelV(src.dc, 1, 1, COLORREF(0xffffff)).as_bool());
            let r = RECT {
                left: 1,
                top: 1,
                right: 3,
                bottom: 3,
            };
            let crop = Surface::copy(src.dc, r, SRCCOPY).unwrap();
            assert_eq!(GetPixel(crop.dc, 0, 0).0, 0xffffff);
            assert_eq!(GetPixel(crop.dc, 1, 1).0, 0);
        }
    }
}
