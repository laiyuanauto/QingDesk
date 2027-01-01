//! The helper owns no UI. It waits on both the parent process and an explicit stop event.
use std::{
    os::windows::process::CommandExt,
    process::{Child, Command},
    time::{Duration, Instant},
};
use windows::{
    core::{w, Owned, BOOL, HRESULT, HSTRING, PCWSTR},
    Win32::{
        Foundation::*,
        System::{Com::CoCreateGuid, Threading::*},
        UI::WindowsAndMessaging::*,
    },
};

const PREFIX: &str = "QingDesk.Taskbar.";
const ARG: &str = "--taskbar-guard";

fn valid_token(token: &str) -> bool {
    token.len() == 32 && token.bytes().all(|b| b.is_ascii_hexdigit())
}

fn event_name(marker: &str, suffix: &str) -> HSTRING {
    HSTRING::from(format!("{marker}.{suffix}"))
}

fn event_missing(name: &HSTRING) -> bool {
    unsafe {
        match OpenEventW(SYNCHRONIZATION_SYNCHRONIZE, false, name) {
            Ok(handle) => {
                let _ = CloseHandle(handle);
                false
            }
            // Access denied or an unexpected object type does not prove the owner is gone.
            Err(e) => e.code() == HRESULT::from_win32(ERROR_FILE_NOT_FOUND.0),
        }
    }
}

unsafe extern "system" fn collect_marker(_: HWND, key: PCWSTR, value: HANDLE, data: usize) -> BOOL {
    // EnumPropsEx can pass an integer atom instead of a UTF-16 string.
    if value.0 as usize == 1 && key.0 as usize > u16::MAX as usize {
        if let Ok(name) = key.to_string() {
            if name.strip_prefix(PREFIX).is_some_and(valid_token) {
                (*(data as *mut Vec<String>)).push(name);
            }
        }
    }
    BOOL(1)
}

fn markers(hwnd: HWND) -> Vec<String> {
    let mut names = Vec::<String>::new();
    unsafe {
        EnumPropsExW(
            hwnd,
            Some(collect_marker),
            LPARAM((&raw mut names) as isize),
        );
    }
    names
}

fn active(name: &str) -> bool {
    !event_missing(&event_name(name, "Ready")) || !event_missing(&event_name(name, "Stop"))
}

fn recover_window(hwnd: HWND, current: Option<&HSTRING>) -> bool {
    let mut done = true;
    for name in markers(hwnd) {
        let marker = HSTRING::from(&name);
        if current == Some(&marker) {
            continue;
        }
        if active(&name) {
            // A previous helper can still be finishing. Retry after its events close.
            done = false;
        } else {
            done &= apply(hwnd, &marker, false) == State::Done;
        }
    }
    done
}

fn windows_of_class(class: PCWSTR) -> impl Iterator<Item = HWND> {
    let mut after = None;
    std::iter::from_fn(move || {
        after = unsafe { FindWindowExW(None, after, class, None).ok() };
        after
    })
}

fn pid(hwnd: HWND) -> u32 {
    let mut id = 0;
    unsafe {
        GetWindowThreadProcessId(hwnd, Some(&mut id));
    }
    id
}

fn bar_snapshot(restore: Option<&HSTRING>) -> std::vec::IntoIter<HWND> {
    let shell = unsafe { GetShellWindow() };
    let shell_pid = pid(shell);
    // Never mutate Z order during enumeration. A private desktop without Explorer
    // may only restore windows carrying this helper's exact marker.
    windows_of_class(w!("Shell_TrayWnd"))
        .chain(windows_of_class(w!("Shell_SecondaryTrayWnd")))
        .filter(|&hwnd| {
            (shell_pid != 0 && pid(hwnd) == shell_pid)
                || (shell.is_invalid()
                    && restore
                        .is_some_and(|marker| unsafe { GetPropW(hwnd, marker).0 as usize == 1 }))
        })
        .collect::<Vec<_>>()
        .into_iter()
}

pub(crate) fn bars() -> impl Iterator<Item = HWND> {
    bar_snapshot(None)
}

fn icon_view() -> Option<HWND> {
    unsafe {
        let shell = GetShellWindow();
        let shell_pid = pid(shell);
        if shell_pid == 0 {
            return None;
        }
        std::iter::once(shell)
            .chain(windows_of_class(w!("WorkerW")))
            .find_map(|owner| {
                let view = FindWindowExW(Some(owner), None, w!("SHELLDLL_DefView"), None).ok()?;
                let list = FindWindowExW(Some(view), None, w!("SysListView32"), None).ok()?;
                (pid(list) == shell_pid).then_some(list)
            })
    }
}

pub(crate) fn recover_orphans(current: Option<&Guard>) -> bool {
    let mut done = !unsafe { GetShellWindow() }.is_invalid();
    for hwnd in bars().chain(icon_view()) {
        done &= recover_window(hwnd, current.map(|g| &g.marker));
    }
    done
}

fn retry_restore(mut pass: impl FnMut() -> bool) {
    let start = Instant::now();
    while !pass() && start.elapsed() < Duration::from_secs(15) {
        let delay = if start.elapsed() < Duration::from_secs(1) {
            75
        } else {
            400
        };
        std::thread::sleep(Duration::from_millis(delay));
    }
}

#[derive(Debug, PartialEq, Eq)]
enum State {
    Done,
    Pending,
    Failed,
}

fn failed_if_alive(hwnd: HWND) -> State {
    if unsafe { IsWindow(Some(hwnd)) }.as_bool() {
        State::Failed
    } else {
        State::Done
    }
}

fn release(hwnd: HWND, marker: &HSTRING) -> State {
    unsafe {
        if RemovePropW(hwnd, marker).is_ok() || GetPropW(hwnd, marker).is_invalid() {
            State::Done
        } else {
            failed_if_alive(hwnd)
        }
    }
}

// Only hide the list control, leaving Explorer's persisted icon preference intact.
fn apply(hwnd: HWND, marker: &HSTRING, hide: bool) -> State {
    unsafe {
        let owned = GetPropW(hwnd, marker).0 as usize == 1;
        if hide {
            let visible = IsWindowVisible(hwnd).as_bool();
            if !visible && (owned || markers(hwnd).is_empty()) {
                return State::Done;
            }
            // A previous QingDesk instance's marker proves the window was not
            // pre-hidden. Take ownership even if its helper is still running.
            if !owned
                && SetPropW(
                    hwnd,
                    marker,
                    Some(HANDLE(std::ptr::without_provenance_mut(1))),
                )
                .is_err()
            {
                return failed_if_alive(hwnd);
            }
            if visible && !ShowWindowAsync(hwnd, SW_HIDE).as_bool() {
                if !owned {
                    let _ = RemovePropW(hwnd, marker);
                }
                return failed_if_alive(hwnd);
            }
            return State::Done;
        }
        if !owned {
            return State::Done;
        }
        if markers(hwnd)
            .iter()
            .any(|name| marker != name.as_str() && active(name))
        {
            return release(hwnd, marker);
        }
        // Queue a show even when a just-queued asynchronous hide hasn't completed yet.
        if !ShowWindowAsync(hwnd, SW_SHOWNA).as_bool() {
            return failed_if_alive(hwnd);
        }
        // IsWindowVisible also inspects parents, which may legitimately stay hidden.
        if GetWindowLongW(hwnd, GWL_STYLE) as u32 & WS_VISIBLE.0 != 0 {
            release(hwnd, marker)
        } else if IsWindow(Some(hwnd)).as_bool() {
            State::Pending
        } else {
            State::Done
        }
    }
}

fn restore(marker: &HSTRING) -> bool {
    let mut done = true;
    for hwnd in bar_snapshot(Some(marker)).chain(icon_view()) {
        done &= apply(hwnd, marker, false) == State::Done;
    }
    done
}

pub(crate) struct Guard {
    marker: HSTRING,
    child: Child,
    stop: Owned<HANDLE>,
    ready: Owned<HANDLE>,
    started: Instant,
    armed: bool,
}

impl Guard {
    pub(crate) fn start(dock: HWND) -> Result<Self, String> {
        unsafe {
            let token = format!(
                "{:032x}",
                CoCreateGuid().map_err(|e| e.to_string())?.to_u128()
            );
            let marker = format!("{PREFIX}{token}");
            let event = |suffix| {
                CreateEventW(None, true, false, &event_name(&marker, suffix))
                    .map(|h| Owned::new(h))
                    .map_err(|e| e.to_string())
            };
            let ready = event("Ready")?;
            let stop = event("Stop")?;
            let child = Command::new(std::env::current_exe().map_err(|e| e.to_string())?)
                .arg(ARG)
                .arg(std::process::id().to_string())
                .arg(token)
                .arg((dock.0 as usize).to_string())
                .creation_flags(CREATE_NO_WINDOW.0)
                .spawn()
                .map_err(|e| e.to_string())?;
            Ok(Self {
                marker: HSTRING::from(marker),
                child,
                stop,
                ready,
                started: Instant::now(),
                armed: false,
            })
        }
    }

    pub(crate) fn sync(&mut self, hide_bars: bool, hide_icons: bool) -> bool {
        if !matches!(self.child.try_wait(), Ok(None))
            || unsafe { WaitForSingleObject(*self.stop, 0) } != WAIT_TIMEOUT
        {
            return false;
        }
        if !self.armed {
            // The UI checks readiness on each tick. Never hide until the helper has acknowledged us.
            match unsafe { WaitForSingleObject(*self.ready, 0) } {
                WAIT_OBJECT_0 => self.armed = true,
                WAIT_TIMEOUT => return self.started.elapsed() < Duration::from_secs(12),
                _ => return false,
            }
        }
        // A successful async request may still be pending. Keep the marker for the next tick.
        for hwnd in bars() {
            if apply(hwnd, &self.marker, hide_bars) == State::Failed {
                return false;
            }
        }
        if let Some(hwnd) = icon_view() {
            if apply(hwnd, &self.marker, hide_icons) == State::Failed {
                return false;
            }
        }
        true
    }
}

impl Drop for Guard {
    fn drop(&mut self) {
        if self.armed {
            restore(&self.marker);
        }
        // An unarmed helper cannot have changed Explorer. Signal stop even on timeout.
        unsafe {
            let _ = SetEvent(*self.stop);
        }
    }
}

fn responds(dock: HWND) -> bool {
    unsafe {
        SendMessageTimeoutW(
            dock,
            WM_NULL,
            WPARAM(0),
            LPARAM(0),
            SMTO_ABORTIFHUNG | SMTO_BLOCK | SMTO_ERRORONEXIT,
            800,
            None,
        )
        .0 != 0
    }
}

fn stalled(misses: &mut u8, responsive: bool) -> bool {
    // Count real failed probes, never time spent asleep or a single slow frame.
    *misses = if responsive {
        0
    } else {
        misses.saturating_add(1)
    };
    *misses >= 5
}

unsafe fn watch(owner_pid: u32, token: &str, dock: HWND) -> windows::core::Result<()> {
    let marker = format!("{PREFIX}{}", token.to_ascii_lowercase());
    let owner = Owned::new(OpenProcess(PROCESS_SYNCHRONIZE, false, owner_pid)?);
    let stop = Owned::new(OpenEventW(
        SYNCHRONIZATION_SYNCHRONIZE | EVENT_MODIFY_STATE,
        false,
        &event_name(&marker, "Stop"),
    )?);
    let ready = Owned::new(OpenEventW(
        EVENT_MODIFY_STATE,
        false,
        &event_name(&marker, "Ready"),
    )?);
    let handles = [*owner, *stop];
    if WaitForMultipleObjects(&handles, false, 0) != WAIT_TIMEOUT || pid(dock) != owner_pid {
        return Ok(());
    }
    SetEvent(*ready)?;
    let mut misses = 0;
    while WaitForMultipleObjects(&handles, false, 2000) == WAIT_TIMEOUT {
        if pid(dock) != owner_pid || stalled(&mut misses, responds(dock)) {
            // Disarm the UI before restoring, even if it resumes during cleanup.
            let _ = SetEvent(*stop);
            break;
        }
    }
    // Keep Ready and Stop alive through cleanup. The parent may already be gone.
    let marker = HSTRING::from(marker);
    retry_restore(|| restore(&marker));
    Ok(())
}

/// Call before initializing the UI or checking the main application's singleton.
pub fn try_run(args: &[String]) -> bool {
    if args.get(1).map(String::as_str) != Some(ARG) {
        return false;
    }
    if let [_, _, pid, token, handle] = args {
        if let (Ok(pid), Ok(handle)) = (pid.parse::<u32>(), handle.parse::<usize>()) {
            if pid != 0 && handle != 0 && valid_token(token) {
                unsafe {
                    let _ = watch(pid, token, HWND(handle as _));
                }
            }
        }
    }
    // A malformed guard command must never start a second desktop application.
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn watchdog_requires_consecutive_failed_pings() {
        let mut misses = 0;
        for _ in 0..4 {
            assert!(!stalled(&mut misses, false));
        }
        assert!(!stalled(&mut misses, true));
        for _ in 0..4 {
            assert!(!stalled(&mut misses, false));
        }
        assert!(stalled(&mut misses, false));
    }

    #[test]
    fn hung_window_probe_returns_without_waiting_for_a_message_loop() {
        unsafe {
            let window = fixture(None);
            assert!(responds(window));
            let handle = window.0 as usize;
            let probe = std::thread::spawn(move || responds(HWND(handle as _)));
            assert!(!probe.join().unwrap());
            DestroyWindow(window).unwrap();
        }
    }

    unsafe fn fixture(parent: Option<HWND>) -> HWND {
        CreateWindowExW(
            if parent.is_some() {
                WINDOW_EX_STYLE(0)
            } else {
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED
            },
            w!("STATIC"),
            None,
            if parent.is_some() { WS_CHILD } else { WS_POPUP },
            -32000,
            -32000,
            1,
            1,
            parent,
            None,
            None,
            None,
        )
        .unwrap()
    }

    unsafe fn pump(hwnd: HWND) {
        let mut msg = MSG::default();
        while PeekMessageW(&mut msg, Some(hwnd), 0, 0, PM_REMOVE).as_bool() {
            DispatchMessageW(&msg);
        }
    }

    #[test]
    fn new_owner_inherits_a_hidden_window_and_releases_behind_hidden_parent() {
        unsafe {
            let parent = fixture(None);
            let child = fixture(Some(parent));
            let _ = ShowWindow(parent, SW_SHOWNA);
            let _ = ShowWindow(child, SW_SHOWNA);
            let old = HSTRING::from(format!(
                "{PREFIX}{:032x}",
                CoCreateGuid().unwrap().to_u128()
            ));
            let name = format!("{PREFIX}{:032x}", CoCreateGuid().unwrap().to_u128());
            let current = HSTRING::from(&name);
            let _live =
                Owned::new(CreateEventW(None, true, true, &event_name(&name, "Ready")).unwrap());
            assert_eq!(apply(child, &old, true), State::Done);
            pump(child);
            assert!(!IsWindowVisible(child).as_bool());
            assert_eq!(apply(child, &current, true), State::Done);
            assert_eq!(GetPropW(child, &current).0 as usize, 1);
            assert_eq!(apply(child, &old, false), State::Done);
            pump(child);
            assert!(GetPropW(child, &old).is_invalid());
            assert!(
                !IsWindowVisible(child).as_bool(),
                "the old guard must not displace its successor"
            );
            let _ = ShowWindow(parent, SW_HIDE);
            apply(child, &current, false);
            pump(child);
            assert_eq!(apply(child, &current, false), State::Done);
            assert!(GetPropW(child, &current).is_invalid());
            assert!(!IsWindowVisible(child).as_bool());
            assert_ne!(GetWindowLongW(child, GWL_STYLE) as u32 & WS_VISIBLE.0, 0);
            DestroyWindow(parent).unwrap();
            assert_eq!(apply(child, &current, false), State::Done);
        }
    }

    #[test]
    fn helper_retries_while_a_private_window_is_blocked() {
        let marker = HSTRING::from(format!(
            "{PREFIX}{:032x}",
            unsafe { CoCreateGuid().unwrap() }.to_u128()
        ));
        let (send, receive) = std::sync::mpsc::channel();
        let (finish, exit) = std::sync::mpsc::channel();
        let name = marker.clone();
        let worker = std::thread::spawn(move || unsafe {
            let hwnd = fixture(None);
            let _ = ShowWindow(hwnd, SW_SHOWNA);
            assert_eq!(apply(hwnd, &name, true), State::Done);
            pump(hwnd);
            assert!(!IsWindowVisible(hwnd).as_bool());
            send.send(hwnd.0 as usize).unwrap();
            std::thread::sleep(Duration::from_millis(500));
            while matches!(
                exit.recv_timeout(Duration::from_millis(5)),
                Err(std::sync::mpsc::RecvTimeoutError::Timeout)
            ) {
                pump(hwnd);
            }
            DestroyWindow(hwnd).unwrap();
        });
        let hwnd = HWND(receive.recv().unwrap() as *mut _);
        assert_eq!(apply(hwnd, &marker, false), State::Pending);
        retry_restore(|| apply(hwnd, &marker, false) == State::Done);
        assert!(unsafe { IsWindowVisible(hwnd).as_bool() && GetPropW(hwnd, &marker).is_invalid() });
        finish.send(()).unwrap();
        worker.join().unwrap();
    }

    #[test]
    fn test_window_recovers_only_when_ownership_is_proven() {
        unsafe {
            // Exercise Win32 against a private, unpainted layered window, never Explorer.
            let hwnd = fixture(None);
            let visible = || {
                pump(hwnd);
                IsWindowVisible(hwnd).as_bool()
            };
            let name = format!("{PREFIX}{:032x}", CoCreateGuid().unwrap().to_u128());
            let marker = HSTRING::from(&name);
            assert_eq!(apply(hwnd, &marker, true), State::Done);
            assert_eq!(apply(hwnd, &marker, false), State::Done);
            assert!(!visible(), "do not claim a pre-hidden window");
            let _ = ShowWindow(hwnd, SW_SHOWNA);
            assert!(visible());
            let active =
                Owned::new(CreateEventW(None, true, false, &event_name(&name, "Stop")).unwrap());
            assert!(apply(hwnd, &marker, true) == State::Done && !visible());
            assert!(apply(hwnd, &HSTRING::from("unrelated"), false) == State::Done && !visible());
            assert!(
                !recover_window(hwnd, None) && !visible(),
                "the Stop event protects a live owner"
            );
            drop(active);
            recover_window(hwnd, None);
            assert!(visible(), "an orphaned marker restores its window");
            assert!(recover_window(hwnd, None) && visible());
            assert!(GetPropW(hwnd, &marker).is_invalid());
            let _ = ShowWindow(hwnd, SW_HIDE);
            assert!(
                recover_window(hwnd, None) && !visible(),
                "a later user hide survives recovery"
            );
            DestroyWindow(hwnd).unwrap();
        }
    }

    #[test]
    fn malformed_guard_args_never_start_the_desktop() {
        let mut args = vec!["QingDesk.exe".to_string()];
        assert!(!try_run(&args));
        args.push("--taskbar-guard".into());
        assert!(try_run(&args));
        args.extend(["0".into(), "invalid".into()]);
        assert!(try_run(&args));
        assert!(valid_token("d0852594b1aa44418a795d107b058d07"));
        assert!(!valid_token("d0852594b1aa44418a795d107b058d0z"));
    }
}
