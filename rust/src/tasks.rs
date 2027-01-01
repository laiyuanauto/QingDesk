use std::{
    collections::HashMap,
    mem::size_of,
    path::Path,
    sync::mpsc::{sync_channel, Receiver, SyncSender},
    time::{Duration, Instant},
};
use windows::{
    core::{w, Owned, BOOL, HRESULT, PWSTR},
    Win32::{
        Foundation::{
            GetLastError, CO_E_OBJNOTCONNECTED, ERROR_ACCESS_DENIED, HWND, LPARAM,
            RPC_E_DISCONNECTED, RPC_E_SERVER_DIED, RPC_E_SERVER_DIED_DNE, WIN32_ERROR, WPARAM,
        },
        Graphics::Dwm::{DwmGetWindowAttribute, DWMWA_CLOAKED},
        System::{
            Com::{
                CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_INPROC_SERVER,
                COINIT_APARTMENTTHREADED,
            },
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
    hwnd: usize,
    pid: u32,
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

// The COM proxy never leaves its worker. Only window IDs and owned data cross threads.
#[derive(Default)]
struct Snapshot {
    desktops: Option<IVirtualDesktopManager>,
}

fn disconnected(hr: HRESULT) -> bool {
    matches!(hr, RPC_E_DISCONNECTED | RPC_E_SERVER_DIED | RPC_E_SERVER_DIED_DNE | CO_E_OBJNOTCONNECTED)
        || hr==HRESULT::from_win32(1722) // RPC_S_SERVER_UNAVAILABLE
        || hr==HRESULT::from_win32(1726) // RPC_S_CALL_FAILED
}

impl Snapshot {
    fn snapshot(&mut self, previous: &[Group], use_com: bool) -> Vec<Group> {
        let mut handles: Vec<HWND> = Vec::new();
        if unsafe { EnumWindows(Some(collect), LPARAM(&mut handles as *mut _ as isize)) }.is_err() {
            return previous.to_vec();
        }
        // DWM still excludes cloaked windows while Explorer's COM service is unavailable.
        if use_com && self.desktops.is_none() {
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
                hwnd: hwnd.0 as usize,
                pid,
                title: title.to_owned(),
                path: path.clone(),
                minimized: unsafe { IsIconic(hwnd).as_bool() },
            })
        });
        group_tasks(tasks, foreground.0 as usize, previous)
    }
}

struct Worker {
    request: SyncSender<bool>,
    result: Receiver<Vec<Group>>,
}

impl Worker {
    fn start(mut previous: Vec<Group>, use_com: bool) -> std::io::Result<Self> {
        let (request, work) = sync_channel::<bool>(1);
        let (send, result) = sync_channel(1);
        std::thread::Builder::new()
            .name("dock-windows".into())
            .spawn(move || {
                let initialized =
                    use_com && unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok() };
                let mut source = Snapshot::default();
                while let Ok(reset) = work.recv() {
                    if reset {
                        source.desktops = None;
                    }
                    previous = source.snapshot(&previous, initialized);
                    if send.send(previous.clone()).is_err() {
                        break;
                    }
                }
                drop(source);
                if initialized {
                    unsafe { CoUninitialize() }
                }
            })?;
        Ok(Self { request, result })
    }
}

pub struct Tracker {
    worker: Worker,
    dock: HWND,
    shell_message: u32,
    last: Option<Instant>,
    busy: bool,
    changed: bool,
    reset: bool,
    fallback: bool,
}

impl Tracker {
    pub fn new(dock: HWND) -> Result<Self, String> {
        let worker = Worker::start(Vec::new(), true).map_err(|e| e.to_string())?;
        let message = unsafe { RegisterWindowMessageW(w!("SHELLHOOK")) };
        let hooked = message != 0
            && unsafe { !GetShellWindow().is_invalid() && RegisterShellHookWindow(dock).as_bool() };
        Ok(Self {
            worker,
            dock,
            shell_message: if hooked { message } else { 0 },
            last: None,
            busy: false,
            changed: true,
            reset: false,
            fallback: false,
        })
    }

    pub fn shell_event(&mut self, msg: &MSG) -> bool {
        if self.shell_message == 0 || msg.message != self.shell_message || msg.hwnd != self.dock {
            return false;
        }
        // Ignore title redraws and coalesce bursts of creation / focus messages.
        self.changed |= matches!(
            msg.wParam.0 as u32 & 0x7fff,
            HSHELL_WINDOWCREATED
                | HSHELL_WINDOWDESTROYED
                | HSHELL_WINDOWACTIVATED
                | HSHELL_WINDOWREPLACED
                | HSHELL_WINDOWREPLACING
                | HSHELL_GETMINRECT
        );
        true
    }

    pub fn resume(&mut self) {
        if self.busy {
            // Give an outstanding call a fresh deadline after suspend.
            self.last = Some(Instant::now());
        }
        self.reset = true;
    }

    pub fn poll(&mut self, groups: &mut Vec<Group>) -> bool {
        let mut redraw = false;
        let elapsed = self.last.map_or(Duration::MAX, |t| t.elapsed());
        if self.busy {
            match self.worker.result.try_recv() {
                Ok(next) => {
                    if !self.reset && *groups != next {
                        *groups = next;
                        redraw = true;
                    }
                }
                Err(_) if elapsed < Duration::from_secs(5) => return false,
                Err(_) => {
                    // Abandon a stuck Explorer proxy once. Never join it or spawn a retry loop.
                    if self.fallback {
                        return false;
                    }
                    let Ok(worker) = Worker::start(groups.clone(), false) else {
                        self.last = Some(Instant::now());
                        return false;
                    };
                    self.fallback = true;
                    self.worker = worker;
                    self.reset = true;
                }
            }
            self.busy = false;
        }
        let interval = if self.changed {
            Duration::from_millis(200)
        } else if self.shell_message != 0 {
            Duration::from_secs(5)
        } else {
            Duration::from_secs(1)
        };
        if (self.reset || elapsed >= interval) && self.worker.request.try_send(self.reset).is_ok() {
            self.last = Some(Instant::now());
            self.busy = true;
            self.changed = false;
            self.reset = false;
        }
        redraw
    }
}

impl Drop for Tracker {
    fn drop(&mut self) {
        if self.shell_message != 0 {
            unsafe {
                let _ = DeregisterShellHookWindow(self.dock);
            }
        }
    }
}

fn group_tasks(
    tasks: impl IntoIterator<Item = Task>,
    foreground: usize,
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
            format!("hwnd:{:x}", task.hwnd)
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

fn system_command(mode: SHOW_WINDOW_CMD, error: WIN32_ERROR) -> Option<u32> {
    match (mode, error) {
        (SW_RESTORE, ERROR_ACCESS_DENIED) => Some(SC_RESTORE),
        (SW_MINIMIZE, ERROR_ACCESS_DENIED) => Some(SC_MINIMIZE),
        _ => None,
    }
}

fn change_window_state(hwnd: HWND, pid: u32, mode: SHOW_WINDOW_CMD) -> bool {
    unsafe {
        if ShowWindowAsync(hwnd, mode).as_bool() {
            return true;
        }
        // An elevated window may still accept its standard system menu command.
        let Some(command) = system_command(mode, GetLastError()) else {
            return false;
        };
        let mut current = 0;
        if GetWindowThreadProcessId(hwnd, Some(&mut current)) == 0 || current != pid {
            return false;
        }
        if PostMessageW(
            Some(hwnd),
            WM_SYSCOMMAND,
            WPARAM(command as usize),
            LPARAM(0),
        )
        .is_err()
        {
            crate::warn("Windows 未接受窗口操作。请尝试用 Alt+Tab 切换到该应用。");
            return false;
        }
        true
    }
}

pub fn select(task: &Task) {
    let mut hwnd = HWND(task.hwnd as _);
    let Some((pid, _)) = candidate(hwnd) else {
        return;
    };
    // A window may have closed and its HWND been recycled while a selection menu was open.
    if pid != task.pid || (!task.path.is_empty() && image_path(pid).as_ref() != Some(&task.path)) {
        return;
    }
    unsafe {
        if IsIconic(hwnd).as_bool() {
            if !change_window_state(hwnd, pid, SW_RESTORE) {
                return;
            }
        } else if GetForegroundWindow() == hwnd {
            change_window_state(hwnd, pid, SW_MINIMIZE);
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
    fn only_retry_denied_restore_and_minimize_as_system_commands() {
        assert_eq!(
            system_command(SW_RESTORE, ERROR_ACCESS_DENIED),
            Some(SC_RESTORE)
        );
        assert_eq!(
            system_command(SW_MINIMIZE, ERROR_ACCESS_DENIED),
            Some(SC_MINIMIZE)
        );
        assert_eq!(system_command(SW_HIDE, ERROR_ACCESS_DENIED), None);
        assert_eq!(
            system_command(
                SW_RESTORE,
                windows::Win32::Foundation::ERROR_INVALID_WINDOW_HANDLE
            ),
            None
        );
    }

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
            hwnd: id,
            pid: 1,
            title: format!("Demo {id}"),
            path: path.to_owned(),
            minimized: false,
        }
    }

    #[test]
    fn stalled_scan_never_queues_duplicates_or_overwrites_a_resumed_dock() {
        let (request, work) = sync_channel(1);
        let (send, result) = sync_channel(1);
        let mut tracker = Tracker {
            worker: Worker { request, result },
            dock: HWND::default(),
            shell_message: 0,
            last: None,
            busy: false,
            changed: true,
            reset: false,
            fallback: false,
        };
        let mut groups = group_tasks([task(1, "demo")], 1, &[]);
        assert!(!tracker.poll(&mut groups));
        assert_eq!(work.try_recv(), Ok(false));
        tracker.last = Some(Instant::now() - Duration::from_secs(60));
        tracker.resume();
        for _ in 0..100 {
            assert!(!tracker.poll(&mut groups));
        }
        assert!(work.try_recv().is_err());
        assert!(!tracker.fallback);
        send.try_send(vec![]).unwrap();
        assert!(!tracker.poll(&mut groups));
        assert_eq!(groups.len(), 1);
        assert_eq!(work.try_recv(), Ok(true));
        tracker.last = Some(Instant::now() - Duration::from_secs(6));
        assert!(!tracker.poll(&mut groups));
        assert!(tracker.fallback && tracker.busy);
        assert_eq!(groups.len(), 1);
        assert!(send.try_send(vec![]).is_err());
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
            0,
            &[],
        );
        assert_eq!(groups.len(), 4);
    }
}
