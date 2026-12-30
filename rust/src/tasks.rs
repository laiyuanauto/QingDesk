use std::{collections::HashMap, mem::size_of, path::Path};
use windows::{
    core::{Owned, BOOL, HRESULT, PWSTR},
    Win32::{
        Foundation::{
            CO_E_OBJNOTCONNECTED, HWND, LPARAM, RPC_E_DISCONNECTED, RPC_E_SERVER_DIED,
            RPC_E_SERVER_DIED_DNE,
        },
        Graphics::Dwm::{DwmGetWindowAttribute, DWMWA_CLOAKED},
        System::{
            Com::{CoCreateInstance, CLSCTX_INPROC_SERVER},
            Threading::{
                OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
                PROCESS_QUERY_LIMITED_INFORMATION,
            },
        },
        UI::{
            Input::KeyboardAndMouse::IsWindowEnabled,
            Shell::{IVirtualDesktopManager, VirtualDesktopManager},
            WindowsAndMessaging::*,
        },
    },
};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Task {
    pub hwnd: HWND,
    pub title: String,
    pub path: String,
    pub minimized: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Group {
    pub key: String,
    pub windows: Vec<Task>,
    pub active: bool,
}

fn task_window(class: &str, style: u32, owned: bool) -> bool {
    !matches!(
        class,
        "" | "Progman"
            | "WorkerW"
            | "Shell_TrayWnd"
            | "Shell_SecondaryTrayWnd"
            | "Shell_TrayOverflowWnd"
            | "NotifyIconOverflowWindow"
            | "Windows.UI.Core.CoreWindow"
            | "Windows.UI.Composition.DesktopWindowContentBridge"
            | "XamlExplorerHostIslandWindow"
    ) && style & WS_EX_TOOLWINDOW.0 == 0
        && (style & WS_EX_APPWINDOW.0 != 0 || (!owned && style & WS_EX_NOACTIVATE.0 == 0))
}

fn candidate(hwnd: HWND) -> Option<(u32, u32)> {
    unsafe {
        let mut pid = 0;
        if !IsWindowVisible(hwnd).as_bool()
            || GetWindowThreadProcessId(hwnd, Some(&mut pid)) == 0
            || pid == 0
            || pid == std::process::id()
        {
            return None;
        }
        let mut class = [0; 256];
        let len = GetClassNameW(hwnd, &mut class) as usize;
        let style = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
        if !task_window(
            &String::from_utf16_lossy(&class[..len]),
            style,
            GetWindow(hwnd, GW_OWNER).is_ok(),
        ) {
            return None;
        }
        let mut cloaked = 0u32;
        let _ = DwmGetWindowAttribute(
            hwnd,
            DWMWA_CLOAKED,
            (&mut cloaked as *mut u32).cast(),
            size_of::<u32>() as u32,
        );
        (cloaked == 0).then_some((pid, style))
    }
}

fn image_path(pid: u32) -> Option<String> {
    unsafe {
        let process = Owned::new(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?);
        let mut path = [0u16; 1024];
        let mut len = path.len() as u32;
        QueryFullProcessImageNameW(
            *process,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut len,
        )
        .ok()?;
        Some(String::from_utf16_lossy(&path[..len as usize]))
    }
}

unsafe extern "system" fn collect(hwnd: HWND, data: LPARAM) -> BOOL {
    // EnumWindows calls this synchronously with the vector supplied by snapshot.
    unsafe { (*(data.0 as *mut Vec<HWND>)).push(hwnd) };
    BOOL(1)
}

// The proxy belongs to the UI apartment. Keep it in the run loop's state so it
// drops before CoUninitialize, including on early return.
#[derive(Default)]
pub struct Snapshot {
    desktops: Option<IVirtualDesktopManager>,
}

fn disconnected(hr: HRESULT) -> bool {
    matches!(hr, RPC_E_DISCONNECTED | RPC_E_SERVER_DIED | RPC_E_SERVER_DIED_DNE | CO_E_OBJNOTCONNECTED)
        || hr==HRESULT::from_win32(1722) // RPC_S_SERVER_UNAVAILABLE
        || hr==HRESULT::from_win32(1726) // RPC_S_CALL_FAILED
}

impl Snapshot {
    pub fn snapshot(&mut self, previous: &[Group]) -> Vec<Group> {
        let mut handles: Vec<HWND> = Vec::new();
        if unsafe { EnumWindows(Some(collect), LPARAM(&mut handles as *mut _ as isize)) }.is_err() {
            return previous.to_vec();
        }
        // DWM still excludes cloaked windows while Explorer's COM service is unavailable.
        if self.desktops.is_none() {
            self.desktops =
                unsafe { CoCreateInstance(&VirtualDesktopManager, None, CLSCTX_INPROC_SERVER) }
                    .ok();
        }
        let foreground = unsafe { GetForegroundWindow() };
        let mut paths = HashMap::new();
        let tasks = handles.into_iter().filter_map(|hwnd| {
            let (pid, style) = candidate(hwnd)?;
            if let Some(manager) = &self.desktops {
                match unsafe { manager.IsWindowOnCurrentVirtualDesktop(hwnd) } {
                    Ok(on_desktop) if !on_desktop.as_bool() => return None,
                    Err(error) if disconnected(error.code()) => self.desktops = None,
                    _ => {}
                }
            }
            let mut buf = [0u16; 512];
            let len = unsafe { GetWindowTextW(hwnd, &mut buf) } as usize;
            let caption = String::from_utf16_lossy(&buf[..len]);
            let caption = caption.trim();
            if caption.is_empty() && style & WS_EX_APPWINDOW.0 == 0 {
                return None;
            }
            let path = paths
                .entry(pid)
                .or_insert_with(|| image_path(pid).unwrap_or_default());
            let title = match caption {
                "" => Path::new(path)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("应用窗口"),
                title => title,
            };
            Some(Task {
                hwnd,
                title: title.to_owned(),
                path: path.clone(),
                minimized: unsafe { IsIconic(hwnd).as_bool() },
            })
        });
        group_tasks(tasks, foreground, previous)
    }
}

fn group_tasks(
    tasks: impl IntoIterator<Item = Task>,
    foreground: HWND,
    previous: &[Group],
) -> Vec<Group> {
    let mut groups = Vec::<Group>::new();
    for task in tasks {
        // ApplicationFrameHost hosts unrelated apps. Unknown paths must not collapse into a single slot either.
        let key = if task.path.is_empty()
            || Path::new(&task.path)
                .file_name()
                .is_some_and(|name| name.eq_ignore_ascii_case("ApplicationFrameHost.exe"))
        {
            format!("hwnd:{:x}", task.hwnd.0 as usize)
        } else {
            task.path.to_lowercase()
        };
        let active = !task.minimized && task.hwnd == foreground;
        if let Some(group) = groups.iter_mut().find(|g| g.key == key) {
            group.active |= active;
            group.windows.push(task);
        } else {
            groups.push(Group {
                key,
                windows: vec![task],
                active,
            });
        }
    }
    // Preserve existing slots across focus changes; append new apps in enumeration order.
    groups.sort_by_key(|group| {
        previous
            .iter()
            .position(|g| g.key == group.key)
            .unwrap_or(usize::MAX)
    });
    groups
}

pub fn select(task: &Task) {
    let Some((pid, _)) = candidate(task.hwnd) else {
        return;
    };
    // A window may have closed and its HWND been recycled while a selection menu was open.
    if !task.path.is_empty() && image_path(pid).as_ref() != Some(&task.path) {
        return;
    }
    unsafe {
        let mut hwnd = task.hwnd;
        if IsIconic(hwnd).as_bool() {
            if !ShowWindowAsync(hwnd, SW_RESTORE).as_bool() {
                return;
            }
        } else if GetForegroundWindow() == hwnd {
            let _ = ShowWindowAsync(hwnd, SW_MINIMIZE);
            return;
        }
        if !IsWindowEnabled(hwnd).as_bool() {
            let popup = GetLastActivePopup(hwnd);
            if IsWindowVisible(popup).as_bool() {
                hwnd = popup;
            }
        }
        let _ = SetForegroundWindow(hwnd);
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn only_discard_desktop_proxy_on_rpc_failure() {
        assert!(disconnected(RPC_E_DISCONNECTED));
        assert!(disconnected(HRESULT::from_win32(1722)));
        assert!(!disconnected(windows::Win32::Foundation::E_INVALIDARG));
        assert!(!disconnected(windows::Win32::Foundation::E_ACCESSDENIED));
    }
    use super::*;

    fn task(id: usize, path: &str) -> Task {
        Task {
            hwnd: HWND(id as _),
            title: format!("Demo {id}"),
            path: path.to_owned(),
            minimized: false,
        }
    }

    #[test]
    fn filters_shell_tools_and_owned_windows() {
        assert!(task_window("CabinetWClass", 0, false));
        assert!(task_window("Demo", WS_EX_APPWINDOW.0, true));
        assert!(!task_window("Popup", 0, true));
        assert!(!task_window("Tool", WS_EX_TOOLWINDOW.0, false));
        assert!(!task_window("Overlay", WS_EX_NOACTIVATE.0, false));
        assert!(!task_window("Shell_TrayWnd", WS_EX_APPWINDOW.0, false));
    }

    #[test]
    fn groups_windows_preserves_slots_and_removes_closed_tasks() {
        let mut a = task(1, r"C:\Demo.exe");
        a.minimized = true;
        let b = task(2, r"C:\Other.exe");
        let c = task(3, r"c:\DEMO.EXE");
        let old = group_tasks([a.clone(), b.clone(), c.clone()], c.hwnd, &[]);
        assert_eq!(old.len(), 2);
        assert_eq!(old[0].key, r"c:\demo.exe");
        assert!(old[0].active && old[0].windows.len() == 2);
        let next = group_tasks([task(4, ""), b.clone(), a], b.hwnd, &old);
        assert!(next[0].windows[0].minimized && !next[0].active);
        assert!(next[1].active && next[2].key.starts_with("hwnd:"));
        assert!(group_tasks([], b.hwnd, &next).is_empty());
    }

    #[test]
    fn separates_unrelated_hosted_and_inaccessible_windows() {
        let host = r"C:\Windows\System32\ApplicationFrameHost.exe";
        let groups = group_tasks(
            [task(1, host), task(2, host), task(3, ""), task(4, "")],
            HWND::default(),
            &[],
        );
        assert_eq!(groups.len(), 4);
    }
}
