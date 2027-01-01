#![windows_subsystem = "windows"]

mod ai;
mod apps;
mod drawer;
mod gestures;
mod panels;
use settings::Settings;
use std::time::{Duration, Instant};
use windows::{
    core::Owned,
    Win32::UI::Shell::{DragAcceptFiles, DragFinish, DragQueryFileW, FOLDERID_Desktop, HDROP},
};
mod bars;
mod capture;
mod desktop;
mod dialogs;
mod feeds;
mod guard;
mod paint;
mod settings;
mod shell;
mod tasks;

use bars::{Action, Dock, Hits};
use windows::{
    core::{w, HSTRING, PCWSTR},
    Win32::{
        Foundation::*,
        System::{Com::*, LibraryLoader::GetModuleHandleW, Threading::CreateMutexW},
        UI::{HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

const CLASS: PCWSTR = w!("QingDeskRustBar");
const DOCK: PCWSTR = w!("清桌 · Dock");
const STATUS: PCWSTR = w!("清桌 · 顶栏");

fn warn(message: &str) {
    unsafe {
        MessageBoxW(
            None,
            &HSTRING::from(message),
            w!("清桌"),
            MB_OK | MB_ICONWARNING,
        );
    }
}

unsafe fn raise_existing(hwnd: HWND) {
    if IsWindowVisible(hwnd).as_bool() {
        let _ = SetWindowPos(
            hwnd,
            Some(HWND_TOP),
            0,
            0,
            0,
            0,
            SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE,
        );
    }
}

fn main() {
    if guard::try_run(&std::env::args().collect::<Vec<_>>()) {
        return;
    }
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        if let Ok(existing) = FindWindowW(CLASS, DOCK) {
            raise_existing(existing);
            if let Ok(top) = FindWindowW(CLASS, STATUS) {
                raise_existing(top);
            }
            return;
        }
        if CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_err() {
            warn("无法初始化桌面组件");
            return;
        }
        if let Err(error) = run() {
            warn(&error)
        }
        CoUninitialize();
    }
}

// Native file pickers and menus dispatch the owning window's messages in a nested loop.
// Coalesce notifications there without borrowing any of the UI's mutable state.
#[derive(Default)]
struct Pending {
    failed: bool,
    resume: bool,
    display: bool,
    restore: bool,
    capture: bool,
    menu: bool,
    drawer: bool,
    drops: Vec<String>,
}
thread_local! {static PENDING:std::cell::RefCell<Pending>=std::cell::RefCell::new(Pending::default());}
fn pending_message() -> Option<(u32, usize)> {
    PENDING.with_borrow_mut(|p| {
        if std::mem::take(&mut p.failed) {
            return Some((desktop::GUARD_FAILED, 0));
        }
        if std::mem::take(&mut p.restore) {
            return Some((WM_HOTKEY, 2));
        }
        if std::mem::take(&mut p.capture) {
            return Some((WM_HOTKEY, 1));
        }
        if std::mem::take(&mut p.menu) {
            return Some((WM_APP + 10, 0));
        }
        if std::mem::take(&mut p.drawer) {
            return Some((WM_APP + 11, 0));
        }
        None
    })
}

unsafe fn drain_capture_hotkeys(dock: HWND) {
    let mut msg = MSG::default();
    while PeekMessageW(&mut msg, Some(dock), WM_HOTKEY, WM_HOTKEY, PM_REMOVE).as_bool() {
        // WM_QUIT bypasses the hotkey filter, even when a window is specified.
        if msg.message == WM_QUIT {
            PostQuitMessage(msg.wParam.0 as i32);
            break;
        }
        if msg.wParam.0 == 2 {
            PENDING.with_borrow_mut(|p| p.restore = true);
        }
    }
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match msg {
        WM_POWERBROADCAST
            if matches!(
                w.0 as u32,
                PBT_APMRESUMEAUTOMATIC
                    | PBT_APMRESUMESUSPEND
                    | PBT_APMRESUMECRITICAL
                    | PBT_APMRESUMESTANDBY
            ) =>
        {
            PENDING.with_borrow_mut(|p| p.resume = true);
            LRESULT(1)
        }
        WM_DISPLAYCHANGE => {
            PENDING.with_borrow_mut(|p| p.display = true);
            DefWindowProcW(hwnd, msg, w, l)
        }
        WM_DROPFILES => {
            let paths = drop_paths(w);
            PENDING.with_borrow_mut(|p| {
                p.drops.extend(
                    paths
                        .into_iter()
                        .take(128usize.saturating_sub(p.drops.len())),
                )
            });
            LRESULT(0)
        }
        WM_HOTKEY | desktop::GUARD_FAILED => {
            PENDING.with_borrow_mut(|p| {
                if msg == desktop::GUARD_FAILED {
                    p.failed = true
                } else if w.0 == 2 {
                    p.restore = true
                } else if w.0 == 1 {
                    p.capture = true
                }
            });
            LRESULT(0)
        }
        n if n == WM_APP + 10 || n == WM_APP + 11 => {
            PENDING.with_borrow_mut(|p| {
                if n == WM_APP + 10 {
                    p.menu = true
                } else {
                    p.drawer = true
                }
            });
            LRESULT(0)
        }
        WM_SYSCOMMAND if w.0 & 0xfff0 == SC_CLOSE as usize => LRESULT(0),
        n if n >= 0xc000 && desktop::taskbar_created(n) => LRESULT(0),
        desktop::TRAY_CALLBACK => {
            desktop::tray_callback(hwnd, l);
            LRESULT(0)
        }
        WM_ENDSESSION if w.0 != 0 => {
            PostQuitMessage(0);
            LRESULT(0)
        }
        WM_CLOSE => {
            if FindWindowW(CLASS, DOCK).ok() == Some(hwnd) {
                PostQuitMessage(0);
            }
            LRESULT(0)
        }
        WM_MOUSEACTIVATE => LRESULT(MA_NOACTIVATE as isize),
        _ => DefWindowProcW(hwnd, msg, w, l),
    }
}

unsafe fn create() -> windows::core::Result<(HWND, HWND)> {
    let instance = HINSTANCE(GetModuleHandleW(None)?.0);
    if RegisterClassW(&WNDCLASSW {
        hInstance: instance,
        lpszClassName: CLASS,
        lpfnWndProc: Some(proc),
        hCursor: LoadCursorW(None, IDC_ARROW)?,
        ..Default::default()
    }) == 0
    {
        return Err(windows::core::Error::from_thread());
    }
    Ok((window(DOCK)?, window(STATUS)?))
}

unsafe fn window(title: impl windows::core::Param<PCWSTR>) -> windows::core::Result<HWND> {
    let instance = HINSTANCE(GetModuleHandleW(None)?.0);
    CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
        CLASS,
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
}

fn choose<'a>(hwnd: HWND, items: impl IntoIterator<Item = &'a str>) -> Option<usize> {
    unsafe {
        let menu = CreatePopupMenu().ok()?;
        for (i, item) in items.into_iter().enumerate() {
            let label = item.replace('&', "&&").replace(['\n', '\r', '\t'], " ");
            let _ = AppendMenuW(menu, MF_STRING, i + 1, &HSTRING::from(label));
        }
        let mut pt = POINT::default();
        let _ = GetCursorPos(&mut pt);
        let _ = SetForegroundWindow(hwnd);
        let id = TrackPopupMenu(
            menu,
            TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
            pt.x,
            pt.y,
            None,
            hwnd,
            None,
        )
        .0;
        let _ = PostMessageW(Some(hwnd), WM_NULL, WPARAM(0), LPARAM(0));
        let _ = DestroyMenu(menu);
        (id > 0).then(|| id as usize - 1)
    }
}

fn open(app: &apps::App) {
    if !shell::launch(&app.path) {
        warn(&format!(
            "无法打开「{}」。请确认文件或快捷方式仍然存在。",
            app.name
        ))
    }
}

fn select(hwnd: HWND, tasks: Vec<&tasks::Task>) {
    if let [task] = tasks.as_slice() {
        tasks::select(task)
    } else if !tasks.is_empty() {
        if let Some(i) = choose(hwnd, tasks.iter().map(|t| t.title.as_str())) {
            if let Some(task) = tasks.get(i) {
                tasks::select(task)
            }
        }
    }
}

#[derive(PartialEq)]
struct Screen {
    work: RECT,
    width: i32,
    dpi: u32,
    preview: bool,
    fullscreen: bool,
}

unsafe fn fullscreen(width: i32) -> bool {
    let h = GetForegroundWindow();
    let mut pid = 0;
    GetWindowThreadProcessId(h, Some(&mut pid));
    let mut buf = [0; 128];
    let n = GetClassNameW(h, &mut buf) as usize;
    let class = String::from_utf16_lossy(&buf[..n]);
    if pid == 0
        || pid == std::process::id()
        || matches!(class.as_str(), "Progman" | "WorkerW" | "Shell_TrayWnd")
        || GetWindowLongW(h, GWL_STYLE) as u32 & WS_CAPTION.0 != 0
    {
        return false;
    }
    let mut r = RECT::default();
    GetWindowRect(h, &mut r).is_ok()
        && r.left <= 0
        && r.top <= 0
        && r.right >= width
        && r.bottom >= GetSystemMetrics(SM_CYSCREEN)
}

fn screen(dock: HWND, preview: bool) -> Screen {
    unsafe {
        let width = GetSystemMetrics(SM_CXSCREEN);
        let dpi = GetDpiForWindow(dock).max(96);
        let mut work = RECT {
            left: 0,
            top: 0,
            right: width,
            bottom: GetSystemMetrics(SM_CYSCREEN),
        };
        let _ = SystemParametersInfoW(
            SPI_GETWORKAREA,
            0,
            Some((&raw mut work).cast()),
            SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
        );
        if preview && FindWindowW(None, w!("清桌 · 系统顶栏")).is_err() {
            work.bottom -= (dpi as i32 * 80) / 96;
        }
        Screen {
            fullscreen: !preview && fullscreen(width),
            work,
            width,
            dpi,
            preview,
        }
    }
}

unsafe fn run() -> Result<(), String> {
    let _instance = Owned::new(
        CreateMutexW(None, false, w!("Local\\QingDeskRust_v2")).map_err(|e| e.to_string())?,
    );
    if GetLastError() == ERROR_ALREADY_EXISTS {
        return Ok(());
    }
    let legacy = CreateMutexW(None, false, w!("QingDesk_SingleInstance_Mutex_v1"))
        .map_err(|e| e.to_string())?;
    let preview = GetLastError() == ERROR_ALREADY_EXISTS;
    let _desktop_lock = Owned::new(legacy);
    let _graphics = paint::Graphics::init()?;
    let (dock, top) = create().map_err(|e| e.to_string())?;
    if SetTimer(Some(dock), 1, 950, None) == 0 {
        return Err("无法启动窗口刷新".into());
    }
    let _ = SetTimer(Some(dock), 2, 65, None);
    let result = running(dock, top, preview);
    let _ = KillTimer(Some(dock), 2);
    for id in [1, 2] {
        let _ = UnregisterHotKey(Some(dock), id);
    }
    let _ = KillTimer(Some(dock), 1);
    let _ = DestroyWindow(top);
    let _ = DestroyWindow(dock);
    result
}

fn checked(label: &str, yes: bool) -> String {
    format!("{}  {label}", if yes { "✓" } else { "  " })
}

fn menu(
    owner: HWND,
    desk: &mut Option<desktop::Desktop>,
    panels: &mut Option<panels::Panels>,
    gestures: &mut Option<gestures::Gestures>,
    s: &mut Settings,
    hotkey: bool,
    restore: bool,
) -> Option<Action> {
    let Some(d) = desk.as_mut() else {
        return match choose(owner, ["桌面抽屉", "区域截图", "运行中的窗口", "退出预览"])
        {
            Some(0) => Some(Action::Desktop),
            Some(1) => Some(Action::Capture),
            Some(2) => Some(Action::ShowTasks),
            Some(3) => Some(Action::Quit),
            _ => None,
        };
    };
    let items = [
        "桌面抽屉".to_string(),
        "配置 Dock 图标…".into(),
        "打开桌面文件夹".into(),
        if hotkey {
            "区域截图       Alt + A"
        } else {
            "区域截图（热键已占用）"
        }
        .into(),
        "运行中的窗口".into(),
        "显示桌面".into(),
        checked(
            if restore {
                "替代 Windows 任务栏    Ctrl + Alt + Shift + T"
            } else {
                "替代 Windows 任务栏"
            },
            s.flag("ReplaceTaskbar"),
        ),
        checked("隐藏系统桌面图标", s.flag("HideDesktopIconsOnStart")),
        checked("显示灵动岛", s.flag("ShowIsland")),
        checked("灵动岛始终置顶", s.flag("IslandOnTop")),
        checked("AI 任务结束提醒", s.flag("NotifyAiFinished")),
        "小组件与排布…".into(),
        "打开快捷圆环".into(),
        checked(
            "鼠标手势与圆环设置…",
            gestures.as_ref().is_some_and(|g| g.enabled()),
        ),
        "立即刷新全部数据".into(),
        checked("开机自动启动", d.startup()),
        "退出（恢复任务栏和桌面图标）".into(),
    ];
    match choose(owner, items.iter().map(String::as_str)) {
        Some(0) => return Some(Action::Desktop),
        Some(1) => return Some(Action::Settings),
        Some(2) => {
            if let Some(path) = apps::folder(FOLDERID_Desktop) {
                shell::launch(&path.to_string_lossy());
            }
        }
        Some(3) => return Some(Action::Capture),
        Some(4) => return Some(Action::ShowTasks),
        Some(5) => return Some(Action::Win(0x44)),
        Some(6) => return Some(Action::ToggleTaskbar),
        Some(7) => {
            let key = "HideDesktopIconsOnStart";
            let prev = s.flag(key);
            match d.set_icons_hidden(!prev) {
                Ok(()) => {
                    if !s.commit_hidden(key, !prev) {
                        let _ = d.set_icons_hidden(false);
                    }
                }
                Err(err) => warn(&err),
            }
        }
        Some(8) => {
            s.toggle("ShowIsland");
        }
        Some(9) => {
            s.toggle("IslandOnTop");
        }
        Some(10) => {
            s.toggle("NotifyAiFinished");
        }
        Some(11) => {
            if let Some(p) = panels {
                p.options(owner, s)
            }
        }
        Some(12) => return Some(Action::Ring),
        Some(13) => {
            if let Some(g) = gestures {
                g.settings(owner)
            }
        }
        Some(14) => {
            if let Some(p) = panels {
                p.refresh()
            }
            return Some(Action::Refresh);
        }
        Some(15) => {
            if let Err(e) = d.set_startup(!d.startup()) {
                warn(&e)
            }
        }
        Some(16) => return Some(Action::Quit),
        _ => {}
    }
    None
}

unsafe fn drop_paths(w: WPARAM) -> Vec<String> {
    let handle = HDROP(w.0 as _);
    let count = DragQueryFileW(handle, u32::MAX, None);
    let mut paths = vec![];
    for i in 0..count.min(128) {
        let n = DragQueryFileW(handle, i, None);
        if !(1..=32767).contains(&n) {
            continue;
        }
        let mut buffer = vec![0; n as usize + 1];
        if DragQueryFileW(handle, i, Some(&mut buffer)) == n {
            if let Ok(path) = String::from_utf16(&buffer[..n as usize]) {
                paths.push(path);
            }
        }
    }
    DragFinish(handle);
    paths
}

#[derive(Default)]
struct Hotkey {
    registered: bool,
    retry_at: Option<Instant>,
}

impl Hotkey {
    unsafe fn sync(
        &mut self,
        dock: HWND,
        id: i32,
        enabled: bool,
        modifiers: HOT_KEY_MODIFIERS,
        key: u32,
    ) -> bool {
        if !enabled {
            if self.registered {
                let _ = UnregisterHotKey(Some(dock), id);
            }
            *self = Self::default();
        } else if !self.registered && self.retry_at.is_none_or(|at| Instant::now() >= at) {
            self.registered = RegisterHotKey(Some(dock), id, modifiers | MOD_NOREPEAT, key).is_ok();
            self.retry_at = Some(Instant::now() + Duration::from_secs(10));
        }
        self.registered
    }
}

unsafe fn running(dock: HWND, top: HWND, preview: bool) -> Result<(), String> {
    let mut s = Settings::load(preview);
    if !preview {
        s.repair(dock);
        s.import_once();
    }
    let mut desk = (!preview).then(|| desktop::Desktop::new(dock));
    let mut panels = if preview {
        None
    } else {
        Some(panels::Panels::new(dock)?)
    };
    let mut gestures = (!preview).then(gestures::Gestures::new);
    if let Some(g) = &mut gestures {
        if let (Some(d), Some(w)) = (&desk, g.take_warnings()) {
            d.notify("清桌 · 手势", &w);
        }
        if let Err(e) = g.enable(g.preferred()) {
            if let Some(d) = &desk {
                d.notify("清桌 · 手势未启用", &e)
            }
        }
    }
    let mut capture_key = Hotkey::default();
    let mut restore_key = Hotkey::default();
    if let Some(d) = &mut desk {
        if let Err(error) = d
            .set_taskbar(s.flag("ReplaceTaskbar"))
            .and_then(|_| d.set_icons_hidden(s.flag("HideDesktopIconsOnStart")))
        {
            s.data["ReplaceTaskbar"] = false.into();
            s.data["HideDesktopIconsOnStart"] = false.into();
            d.notify("清桌 · 保留系统桌面", &error);
        }
        DragAcceptFiles(dock, true);
    }
    let mut pins = apps::pins(&s.data);
    let mut panel = Dock::default();
    let mut groups = Vec::new();
    let mut tracker = tasks::Tracker::new(dock)?;
    let mut tasks_dirty = false;
    let mut last_resume: Option<Instant> = None;
    let mut layout = None;
    let mut status = None;
    let (mut h_top, mut h_dock) = (Hits::default(), Hits::default());
    let mut dirty = true;
    let mut msg = MSG::default();
    let mut raise_until = None;
    let mut last_layers = None;
    let mut render_failures = 0u32;
    let mut wheel = (None, 0i32);
    loop {
        let (resume, display) = PENDING.with_borrow_mut(|p| {
            (
                std::mem::take(&mut p.resume),
                std::mem::take(&mut p.display),
            )
        });
        let resume =
            resume && last_resume.is_none_or(|last| last.elapsed() >= Duration::from_secs(2));
        if resume {
            last_resume = Some(Instant::now());
            if let Some(p) = &mut panels {
                p.resume();
            }
            if let Some(g) = &mut gestures {
                g.resume();
            }
        }
        if resume || display {
            layout = None;
            raise_until = None;
            panel.clear_hover();
            tracker.resume();
        }
        tasks_dirty |= tracker.poll(&mut groups);
        let pending = PENDING.with_borrow_mut(|p| std::mem::take(&mut p.drops));
        if !preview && !pending.is_empty() && s.add(pending) {
            pins = apps::pins(&s.data);
            dirty = true;
        }
        if let Some(d) = &mut desk {
            d.tick();
        }
        if let Some(g) = &mut gestures {
            g.tick();
        }
        let next = screen(dock, preview);
        let replace = !preview && s.flag("ReplaceTaskbar");
        let hotkey = capture_key.sync(dock, 1, !preview, MOD_ALT, 0x41);
        let emergency = restore_key.sync(dock, 2, replace, MOD_CONTROL | MOD_ALT | MOD_SHIFT, 0x54);
        let peek = desk.as_ref().is_some_and(|d| d.peeking());
        let scale = next.dpi as f32 / 96.;
        let px = |x: i32| (x as f32 * scale).round() as i32;
        let end = if preview {
            next.work.bottom - px(20)
        } else if replace && !peek {
            GetSystemMetrics(SM_CYSCREEN) - px(1)
        } else {
            next.work.bottom - px(6)
        };
        if raise_until.is_some_and(|t| Instant::now() >= t) {
            let mut cur = POINT::default();
            if GetCursorPos(&mut cur).is_err() || WindowFromPoint(cur) != top {
                raise_until = None
            }
        }
        let raised = raise_until.is_some();
        let layers = (raised, replace, peek);
        let changed =
            render_failures != 0 || layout.as_ref() != Some(&next) || last_layers != Some(layers);
        let draw = (|| -> Result<(), String> {
            let next_status = shell::status();
            if changed || status.as_ref() != Some(&next_status) {
                h_top = bars::top(
                    top,
                    next.width,
                    if preview { end - px(89) } else { 0 },
                    scale,
                    preview,
                    raised,
                    peek,
                    &next_status,
                )?;
                status = Some(next_status);
            }
            if changed || dirty || tasks_dirty {
                if tasks_dirty {
                    panel.clear_hover();
                }
                h_dock = panel.draw(
                    dock,
                    (next.work.left, next.work.right, end),
                    scale,
                    &pins,
                    &groups,
                )?;
                tasks_dirty = false;
            }
            if let (Some(p), Some(d)) = (&mut panels, &desk) {
                p.tick(&next, &mut s, d, changed || dirty)?;
            }
            dirty = false;
            if changed
                || (!next.fullscreen
                    && (IsIconic(dock).as_bool()
                        || !IsWindowVisible(dock).as_bool()
                        || (replace || preview)
                            && (!IsWindowVisible(top).as_bool() || IsIconic(top).as_bool())))
            {
                for (h, front) in [(top, raised), (dock, replace && !peek)] {
                    if next.fullscreen || (h == top && !replace && !preview) {
                        panel.clear_hover();
                        let _ = ShowWindow(h, SW_HIDE);
                        continue;
                    }
                    let flags = SWP_SHOWWINDOW | SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE;
                    if IsIconic(h).as_bool() {
                        let _ = ShowWindow(h, SW_SHOWNOACTIVATE);
                    }
                    if !front {
                        let _ = SetWindowPos(h, Some(HWND_NOTOPMOST), 0, 0, 0, 0, flags);
                    }
                    let z = if preview {
                        HWND_TOP
                    } else if front {
                        HWND_TOPMOST
                    } else {
                        HWND_BOTTOM
                    };
                    SetWindowPos(h, Some(z), 0, 0, 0, 0, flags).map_err(|e| e.to_string())?;
                }
            }
            Ok(())
        })();
        if let Err(error) = draw {
            render_failures = render_failures.saturating_add(1);
            if render_failures == 2 {
                if let Some(d) = &mut desk {
                    let _ = d.set_taskbar(false);
                    let _ = d.set_icons_hidden(false);
                    s.data["ReplaceTaskbar"] = false.into();
                    s.data["HideDesktopIconsOnStart"] = false.into();
                    d.notify("清桌 · 显示设备暂不可用，已恢复系统界面", &error);
                }
            }
        } else {
            render_failures = 0
        }
        last_layers = Some(layers);
        layout = Some(next);
        let mut action = if let Some(a) = gestures.as_mut().and_then(|g| g.take_action()) {
            Some(match a {
                gestures::Action::DesktopDrawer => Action::Desktop,
                gestures::Action::DockSettings => Action::Settings,
            })
        } else {
            loop {
                let ret = if let Some((message, wp)) = pending_message() {
                    msg = MSG {
                        hwnd: dock,
                        message,
                        wParam: WPARAM(wp),
                        ..Default::default()
                    };
                    1
                } else {
                    GetMessageW(&mut msg, None, 0, 0).0
                };
                if ret <= 0 {
                    return if ret == 0 {
                        Ok(())
                    } else {
                        Err("消息循环异常退出".into())
                    };
                }
                if tracker.shell_event(&msg) {
                    continue;
                }
                if let Some(p) = &mut panels {
                    if p.owns(msg.hwnd)
                        && matches!(
                            msg.message,
                            WM_LBUTTONUP | WM_LBUTTONDOWN | WM_RBUTTONUP | WM_MOUSEMOVE
                        )
                    {
                        p.handle(&msg, &mut s, scale);
                        if matches!(msg.message, WM_LBUTTONUP | WM_RBUTTONUP) {
                            break None;
                        }
                        continue;
                    }
                }
                if msg.hwnd == top || msg.hwnd == dock {
                    if matches!(msg.message, WM_LBUTTONUP | WM_RBUTTONUP | WM_HOTKEY) {
                        panel.clear_hover();
                    }
                    if msg.hwnd == dock
                        && (msg.message == WM_MOUSEMOVE
                            || (msg.message == WM_TIMER && msg.wParam.0 == 2))
                    {
                        if msg.message == WM_TIMER && tracker.poll(&mut groups) {
                            tasks_dirty = true;
                            break None;
                        }
                        if IsWindowVisible(dock).as_bool() && panel.hover(dock, &h_dock, scale) {
                            let screen = layout.as_ref().unwrap();
                            if let Ok(hits) = panel.draw(
                                dock,
                                (screen.work.left, screen.work.right, end),
                                scale,
                                &pins,
                                &groups,
                            ) {
                                h_dock = hits
                            } else {
                                dirty = true;
                            }
                        }
                        continue;
                    }
                    match msg.message {
                        WM_TIMER if msg.wParam.0 == 1 => break None,
                        WM_HOTKEY if hotkey && msg.wParam.0 == 1 => break Some(Action::Capture),
                        WM_HOTKEY if emergency && replace && msg.wParam.0 == 2 => {
                            break Some(Action::ToggleTaskbar)
                        }
                        WM_HOTKEY => continue,
                        desktop::GUARD_FAILED => {
                            s.data["ReplaceTaskbar"] = false.into();
                            s.data["HideDesktopIconsOnStart"] = false.into();
                            if let Some(d) = &desk {
                                d.notify("清桌 · 系统栏已恢复", "守护进程停止，请从菜单重新开启。");
                            }
                            break None;
                        }
                        n if n == WM_APP + 10 => break Some(Action::Menu),
                        n if n == WM_APP + 11 => break Some(Action::Desktop),
                        WM_DROPFILES if !preview => {
                            if s.add(drop_paths(msg.wParam)) {
                                pins = apps::pins(&s.data);
                                dirty = true;
                            }
                            break None;
                        }
                        WM_LBUTTONUP | WM_RBUTTONUP | WM_MOUSEWHEEL => {
                            let mut r = RECT::default();
                            if GetWindowRect(msg.hwnd, &mut r).is_err() {
                                continue;
                            }
                            let x = if msg.message == WM_MOUSEWHEEL {
                                msg.pt.x - r.left
                            } else {
                                msg.lParam.0 as i16 as i32
                            };
                            let hits = if msg.hwnd == top { &h_top } else { &h_dock };
                            let target = hits.at((x as f32 / scale) as i32);
                            if msg.message == WM_RBUTTONUP {
                                break Some(match target {
                                    Some(Action::Pin(i)) if !preview => Action::Edit(i),
                                    Some(Action::Win(0)) => Action::Win(0x58),
                                    Some(Action::Running(i)) => {
                                        if let Some(g) = groups.get(i) {
                                            if let Some(idx) = choose(
                                                dock,
                                                g.windows.iter().map(|v| v.title.as_str()),
                                            ) {
                                                if let Some(task) = g.windows.get(idx) {
                                                    tasks::select(task)
                                                }
                                            }
                                        }
                                        break None;
                                    }
                                    _ => Action::Menu,
                                });
                            }
                            if msg.message == WM_LBUTTONUP {
                                break target;
                            }
                            if wheel.0 != target {
                                wheel = (target, 0);
                            }
                            wheel.1 += (msg.wParam.0 >> 16) as i16 as i32;
                            if wheel.1.abs() < 120 {
                                continue;
                            }
                            let up = wheel.1 > 0;
                            wheel.1 %= 120;
                            let active = match target {
                                Some(Action::Quick) => {
                                    shell::volume(up);
                                    continue;
                                }
                                Some(Action::Pin(_)) => false,
                                Some(Action::Running(_) | Action::ShowTasks) => true,
                                Some(Action::Scroll(live, _)) => live,
                                _ => continue,
                            };
                            break Some(Action::Scroll(active, if up { -1 } else { 1 }));
                        }
                        _ => {}
                    }
                }
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        };
        if action == Some(Action::Top) {
            if replace {
                raise_until = if raised {
                    None
                } else {
                    Some(Instant::now() + Duration::from_secs(5))
                };
                continue;
            }
            action = Some(Action::Menu);
        }
        if action == Some(Action::Menu) {
            action = menu(
                dock,
                &mut desk,
                &mut panels,
                &mut gestures,
                &mut s,
                hotkey,
                emergency,
            );
            dirty = true;
        }
        match action {
            Some(Action::Desktop) => {
                if let Err(e) = drawer::show(dock, &mut s) {
                    warn(&e)
                }
                dirty = true;
            }
            Some(Action::Settings) => dirty |= s.configure(dock),
            Some(Action::Edit(i)) => {
                if let Some(app) = pins.get(i) {
                    dirty |= s.edit(dock, app, false)
                }
            }
            Some(Action::Ring) => {
                if let Some(g) = &mut gestures {
                    g.show_ring()
                }
            }
            Some(Action::Tray) => {
                if let Some(d) = &mut desk {
                    if replace {
                        d.peek()
                    } else {
                        shell::win_key(0x42);
                    }
                }
            }
            Some(Action::ToggleTaskbar) => {
                if let Some(d) = &mut desk {
                    match d.set_taskbar(!replace) {
                        Ok(()) => {
                            if !s.commit_hidden("ReplaceTaskbar", !replace) {
                                let _ = d.set_taskbar(false);
                            }
                        }
                        Err(err) => {
                            s.data["ReplaceTaskbar"] = false.into();
                            s.data["HideDesktopIconsOnStart"] = false.into();
                            warn(&err)
                        }
                    }
                }
            }
            Some(Action::Capture) => {
                if let Err(err) = capture::capture() {
                    warn(&err)
                }
                drain_capture_hotkeys(dock);
            }
            Some(cmd @ (Action::Win(_) | Action::Quick)) => {
                let vk = if let Action::Win(key) = cmd {
                    key
                } else {
                    0x41
                };
                if !shell::win_key(vk) && replace && !peek {
                    if let Some(d) = &mut desk {
                        d.peek();
                    }
                }
            }
            Some(Action::Pin(i)) => {
                if let Some(app) = pins.get(i) {
                    open(app)
                }
            }
            Some(Action::Running(i)) => {
                if let Some(g) = groups.get(i) {
                    select(dock, g.windows.iter().collect())
                }
            }
            Some(Action::ShowTasks) => {
                select(dock, groups.iter().flat_map(|g| &g.windows).collect())
            }
            Some(Action::Scroll(live, step)) => {
                panel.scroll(live, step);
                dirty = true;
                continue;
            }
            Some(Action::Quit) => return Ok(()),
            _ => {}
        }
        // Avoid resolving every shortcut again after an unrelated menu or window action.
        if dirty
            && matches!(
                action,
                Some(Action::Desktop | Action::Edit(_) | Action::Settings | Action::Refresh)
            )
        {
            let updated = apps::pins(&s.data);
            if updated != pins {
                pins = updated;
                panel.refresh_icons();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    unsafe fn private_window() -> HWND {
        CreateWindowExW(
            WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            w!("STATIC"),
            None,
            WS_POPUP,
            -32000,
            -32000,
            1,
            1,
            None,
            None,
            None,
            None,
        )
        .unwrap()
    }

    #[test]
    fn second_launch_preserves_hidden_and_visible_bars() {
        unsafe {
            let hwnd = private_window();
            raise_existing(hwnd);
            assert!(!IsWindowVisible(hwnd).as_bool());
            let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            raise_existing(hwnd);
            assert!(IsWindowVisible(hwnd).as_bool());
            DestroyWindow(hwnd).unwrap();
        }
    }

    #[test]
    fn resume_broadcasts_coalesce_across_both_bar_windows() {
        unsafe {
            for event in [PBT_APMRESUMEAUTOMATIC, PBT_APMRESUMESUSPEND] {
                assert_eq!(
                    proc(
                        HWND::default(),
                        WM_POWERBROADCAST,
                        WPARAM(event as usize),
                        LPARAM(0)
                    ),
                    LRESULT(1)
                );
            }
        }
        PENDING.with_borrow_mut(|p| {
            assert!(std::mem::take(&mut p.resume));
            assert!(!p.resume);
        });
    }

    #[test]
    fn capture_cleanup_preserves_quit_and_coalesces_restore() {
        unsafe {
            let hwnd = private_window();
            for id in [1, 2, 1, 2] {
                PostMessageW(Some(hwnd), WM_HOTKEY, WPARAM(id), LPARAM(0)).unwrap();
            }
            drain_capture_hotkeys(hwnd);
            assert_eq!(pending_message(), Some((WM_HOTKEY, 2)));
            assert_eq!(pending_message(), None);
            for code in [0, 2] {
                PostQuitMessage(code);
                drain_capture_hotkeys(hwnd);
                let mut msg = MSG::default();
                assert!(PeekMessageW(&mut msg, None, WM_QUIT, WM_QUIT, PM_REMOVE).as_bool());
                assert_eq!((msg.message, msg.wParam.0), (WM_QUIT, code as usize));
                assert_eq!(pending_message(), None);
            }
            DestroyWindow(hwnd).unwrap();
        }
    }

    #[test]
    fn restore_key_retries_conflicts_and_releases_when_disabled() {
        unsafe {
            let hwnd = private_window();
            let mods = MOD_CONTROL | MOD_SHIFT | MOD_ALT;
            // Use a free test combination and never send a keystroke.
            let key = (VK_F20.0..=VK_F24.0)
                .map(u32::from)
                .find(|&key| RegisterHotKey(Some(hwnd), 3, mods, key).is_ok())
                .unwrap();
            let mut shortcut = Hotkey::default();
            assert!(!shortcut.sync(hwnd, 2, true, mods, key));
            UnregisterHotKey(Some(hwnd), 3).unwrap();
            assert!(!shortcut.sync(hwnd, 2, true, mods, key));
            shortcut.retry_at = Some(Instant::now());
            assert!(shortcut.sync(hwnd, 2, true, mods, key));
            assert!(!shortcut.sync(hwnd, 2, false, mods, key));
            RegisterHotKey(Some(hwnd), 3, mods, key).unwrap();
            UnregisterHotKey(Some(hwnd), 3).unwrap();
            assert!(shortcut.sync(hwnd, 2, true, mods, key));
            assert!(!shortcut.sync(hwnd, 2, false, mods, key));
            DestroyWindow(hwnd).unwrap();
        }
    }

    #[test]
    fn nested_modal_loop_does_not_lose_restore_or_duplicate_capture() {
        unsafe {
            for _ in 0..2 {
                proc(HWND::default(), WM_HOTKEY, WPARAM(1), LPARAM(0));
            }
            proc(HWND::default(), WM_HOTKEY, WPARAM(2), LPARAM(0));
            proc(HWND::default(), desktop::GUARD_FAILED, WPARAM(0), LPARAM(0));
        }
        assert_eq!(pending_message(), Some((desktop::GUARD_FAILED, 0)));
        assert_eq!(pending_message(), Some((WM_HOTKEY, 2)));
        assert_eq!(pending_message(), Some((WM_HOTKEY, 1)));
        assert_eq!(pending_message(), None);
    }
}
