use std::path::Path;
use windows::{
    core::{Interface, HSTRING, PWSTR},
    Win32::{
        Foundation::HWND,
        System::{
            Com::{CoCreateInstance, CLSCTX_LOCAL_SERVER},
            Variant::VARIANT,
        },
        UI::{
            Shell::{
                Folder2, IShellFolderViewDual, IShellWindows, IWebBrowser2, PathCreateFromUrlW,
                ShellWindows,
            },
            WindowsAndMessaging::*,
        },
    },
};

fn identity(s: &str) -> Option<String> {
    if s.is_empty() || s.contains('\0') {
        return None;
    }
    // Only decode shell file URLs. A plain path can contain a literal "%20".
    let decoded;
    let local = if s.get(..5).is_some_and(|v| v.eq_ignore_ascii_case("file:")) {
        let mut buf = vec![0u16; 32768];
        let mut len = buf.len() as u32;
        unsafe { PathCreateFromUrlW(&HSTRING::from(s), PWSTR(buf.as_mut_ptr()), &mut len, 0).ok()? }
        decoded = String::from_utf16(buf.get(..len as usize)?).ok()?;
        decoded.trim_end_matches('\0')
    } else {
        s
    };
    let path = Path::new(local);
    if !path.is_absolute() {
        return None;
    }
    let full = std::path::absolute(path).ok()?;
    Some(
        full.to_str()?
            .replace('/', "\\")
            .trim_end_matches('\\')
            .to_lowercase(),
    )
}

unsafe fn folder(browser: &IWebBrowser2) -> Option<String> {
    // ShellFolderView supplies the actual file-system path, even for Unicode names.
    let item_path = || {
        let view = browser
            .Document()
            .ok()?
            .cast::<IShellFolderViewDual>()
            .ok()?;
        let folder = view.Folder().ok()?.cast::<Folder2>().ok()?;
        let item = folder.Self_().ok()?;
        identity(&item.Path().ok()?.to_string())
    };
    item_path().or_else(|| identity(&browser.LocationURL().ok()?.to_string()))
}

unsafe fn locate(expected: &str) -> Option<HWND> {
    let windows: IShellWindows = CoCreateInstance(&ShellWindows, None, CLSCTX_LOCAL_SERVER).ok()?;
    let count = windows.Count().ok()?;
    let mut tabs = Vec::new();
    for i in 0..count {
        let Ok(item) = windows.Item(&VARIANT::from(i)) else {
            continue;
        };
        let Ok(browser) = item.cast::<IWebBrowser2>() else {
            continue;
        };
        let Ok(name) = browser.FullName() else {
            continue;
        };
        if !Path::new(&name.to_string())
            .file_name()
            .is_some_and(|n| n.eq_ignore_ascii_case("explorer.exe"))
        {
            continue;
        }
        let Ok(handle) = browser.HWND() else { continue };
        let hwnd = HWND(handle.0 as _);
        if hwnd.is_invalid() || !IsWindowVisible(hwnd).as_bool() {
            continue;
        }
        let mut buf = [0u16; 64];
        let size = GetClassNameW(hwnd, &mut buf);
        let class = String::from_utf16_lossy(&buf[..size.max(0) as usize]);
        if !matches!(class.as_str(), "CabinetWClass" | "ExploreWClass") {
            continue;
        }
        tabs.push((hwnd, folder(&browser)));
    }
    // Several Explorer tabs can share an HWND. Never activate an unrelated tab.
    tabs.iter().find_map(|(hwnd, path)| {
        if path.as_deref() != Some(expected) || tabs.iter().any(|(h, p)| h == hwnd && p != path) {
            return None;
        }
        Some(*hwnd)
    })
}

pub fn reuse(path: &str) -> bool {
    let Some(expected) = identity(path) else {
        return false;
    };
    unsafe {
        let Some(hwnd) = locate(&expected) else {
            return false;
        };
        if !IsWindow(Some(hwnd)).as_bool() {
            return false;
        }
        if IsIconic(hwnd).as_bool() {
            let _ = ShowWindowAsync(hwnd, SW_RESTORE);
        }
        SetForegroundWindow(hwnd).as_bool() || GetForegroundWindow() == hwnd
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn compare_full_paths_and_decode_only_file_urls() {
        assert_eq!(
            identity("file:///C:/work/My%20folder%23A"),
            identity(r"c:\WORK\My folder#A\")
        );
        assert_ne!(
            identity(r"C:\work\My%20folder"),
            identity("file:///C:/work/My%20folder")
        );
        assert_ne!(identity(r"C:\a\工程"), identity(r"D:\a\工程"));
        assert_eq!(identity("工程"), None);
        assert_eq!(identity("https://example.com/folder"), None);
    }
}
