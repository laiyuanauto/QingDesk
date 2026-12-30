use windows::{
    core::{w, HSTRING},
    Win32::{
        Foundation::*,
        System::{Com::*, LibraryLoader::GetModuleHandleW},
        UI::{
            Input::KeyboardAndMouse::*,
            Shell::{Common::COMDLG_FILTERSPEC, *},
            WindowsAndMessaging::*,
        },
    },
};

pub fn copy(owner: HWND, text: &str) -> bool {
    use windows::Win32::System::{DataExchange::*, Memory::*};
    let data: Vec<u16> = text.encode_utf16().chain([0]).collect();
    unsafe {
        let Ok(block) = GlobalAlloc(GMEM_MOVEABLE, size_of_val(data.as_slice())) else {
            return false;
        };
        let p = GlobalLock(block);
        if !p.is_null() {
            std::ptr::copy_nonoverlapping(data.as_ptr(), p.cast(), data.len());
            let _ = GlobalUnlock(block);
            if OpenClipboard(Some(owner)).is_ok() {
                let ok =
                    EmptyClipboard().is_ok() && SetClipboardData(13, Some(HANDLE(block.0))).is_ok();
                let _ = CloseClipboard();
                if ok {
                    return true;
                }
            }
        }
        let _ = GlobalFree(Some(block));
        false
    }
}
pub fn pick(owner: HWND, folder: bool, icon: bool) -> Option<String> {
    unsafe {
        let d: IFileOpenDialog =
            CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER).ok()?;
        let mut flags =
            FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_DONTADDTORECENT | FOS_NODEREFERENCELINKS;
        flags |= if folder {
            FOS_PICKFOLDERS
        } else {
            FOS_FILEMUSTEXIST
        };
        d.SetOptions(flags).ok()?;
        if icon {
            d.SetFileTypes(&[COMDLG_FILTERSPEC {
                pszName: w!("图标或图片"),
                pszSpec: w!("*.ico;*.png;*.jpg;*.jpeg;*.bmp"),
            }])
            .ok()?;
        }
        d.Show(Some(owner)).ok()?;
        let s = d.GetResult().ok()?.GetDisplayName(SIGDN_FILESYSPATH).ok()?;
        let name = s.to_string().ok();
        CoTaskMemFree(Some(s.0.cast()));
        name
    }
}

pub fn text(edit: HWND) -> String {
    let mut buf = [0; 512];
    let n = unsafe { GetWindowTextW(edit, &mut buf) };
    String::from_utf16_lossy(&buf[..n as usize])
}

unsafe extern "system" fn dialog_proc(h: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if msg == WM_CLOSE || (msg == WM_COMMAND && (w.0 & 65535) == 1) {
        let _ = PostMessageW(
            Some(h),
            WM_APP + 1,
            WPARAM((msg == WM_COMMAND) as usize),
            LPARAM(0),
        );
        return LRESULT(0);
    }
    DefWindowProcW(h, msg, w, l)
}

pub fn input(owner: HWND, title: &str, initial: &str) -> Option<String> {
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None).ok()?.0);
        let cls = w!("QingDeskRustEdit");
        RegisterClassW(&WNDCLASSW {
            hInstance: instance,
            lpszClassName: cls,
            lpfnWndProc: Some(dialog_proc),
            hCursor: LoadCursorW(None, IDC_ARROW).ok()?,
            hbrBackground: windows::Win32::Graphics::Gdi::HBRUSH(16usize as *mut _),
            ..Default::default()
        });
        let dpi = windows::Win32::UI::HiDpi::GetDpiForWindow(owner).max(96) as i32;
        let px = |v| v * dpi / 96;
        let h = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
            cls,
            &HSTRING::from(title),
            WS_CAPTION | WS_SYSMENU,
            (GetSystemMetrics(SM_CXSCREEN) - px(400)) / 2,
            (GetSystemMetrics(SM_CYSCREEN) - px(112)) / 2,
            px(400),
            px(112),
            Some(owner),
            None,
            Some(instance),
            None,
        )
        .ok()?;
        let edit = CreateWindowExW(
            WS_EX_CLIENTEDGE,
            w!("EDIT"),
            &HSTRING::from(initial),
            WS_CHILD | WS_VISIBLE | WINDOW_STYLE(ES_AUTOHSCROLL as u32),
            px(15),
            px(17),
            px(271),
            px(30),
            Some(h),
            None,
            Some(instance),
            None,
        );
        let button = CreateWindowExW(
            Default::default(),
            w!("BUTTON"),
            w!("确定"),
            WS_CHILD | WS_VISIBLE | WINDOW_STYLE(BS_DEFPUSHBUTTON as u32),
            px(295),
            px(17),
            px(76),
            px(30),
            Some(h),
            Some(HMENU(1usize as _)),
            Some(instance),
            None,
        );
        let mut result = None;
        if let (Ok(edit), Ok(_)) = (edit, button) {
            let _ = EnableWindow(owner, false);
            let _ = ShowWindow(h, SW_SHOW);
            let _ = SetForegroundWindow(h);
            let _ = SetFocus(Some(edit));
            SendMessageW(edit, 0x00b1, Some(WPARAM(0)), Some(LPARAM(-1)));
            let mut m = MSG::default();
            loop {
                let ret = GetMessageW(&mut m, Some(h), 0, 0).0;
                if ret <= 0 {
                    if ret == 0 {
                        PostQuitMessage(m.wParam.0 as i32)
                    }
                    break;
                }
                if m.message == WM_KEYDOWN && m.wParam.0 == 27 {
                    break;
                }
                if (m.hwnd == h && m.message == WM_APP + 1)
                    || (m.message == WM_KEYDOWN && m.wParam.0 == 13)
                {
                    if m.wParam.0 != 0 {
                        result = Some(text(edit).trim().to_string()).filter(|s| !s.is_empty())
                    }
                    break;
                }
                let _ = TranslateMessage(&m);
                DispatchMessageW(&m);
            }
        }
        let _ = EnableWindow(owner, true);
        let _ = DestroyWindow(h);
        result
    }
}
