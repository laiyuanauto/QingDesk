use super::{config::Settings, shape::Point};
use std::{
    cell::RefCell,
    mem::size_of,
    path::Path,
    sync::{
        atomic::{AtomicBool, AtomicU32, Ordering},
        mpsc::{sync_channel, Receiver, SyncSender},
        Arc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::{
    core::{w, Owned, PWSTR},
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        Security::*,
        System::{LibraryLoader::GetModuleHandleW, Threading::*},
        UI::{HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

pub const NOTIFY: u32 = WM_APP + 0x82;
const PREVIEW_MS: u32 = 33;
const PREVIEW_POINTS: usize = 256;
pub enum Event {
    Preview(Vec<Point>, f64),
    Complete(Vec<Point>, f64),
    Cancel,
    ReplayFailed,
}

#[derive(Default)]
struct Stroke {
    points: Vec<Point>,
    started: bool,
    cancelled: bool,
    scale: f64,
    down: u32,
    preview: u32,
}
#[derive(Debug, PartialEq, Eq)]
enum Step {
    Pass,
    Preview,
    Cancel,
    Replay,
    Execute,
}
impl Stroke {
    fn new(point: Point, time: u32, scale: f64) -> Self {
        Self {
            points: vec![point],
            scale,
            down: time,
            preview: time.wrapping_sub(PREVIEW_MS),
            ..Default::default()
        }
    }
    fn next(&mut self, msg: u32, p: Point, now: u32, minimum: f64, abort: bool) -> Step {
        if self.cancelled
            || abort
            || now.wrapping_sub(self.down) > 15000
            || matches!(msg, WM_LBUTTONDOWN | WM_MBUTTONDOWN | WM_XBUTTONDOWN)
        {
            self.cancelled = true;
            return Step::Cancel;
        }
        if msg == WM_MOUSEMOVE || msg == WM_RBUTTONUP {
            if self.points.last().is_some_and(|a| a.dist(p) >= 2.) {
                if self.points.len() >= 10000 {
                    self.cancelled = true;
                    return Step::Cancel;
                }
                self.points.push(p);
            }
            if !self.started {
                self.started = self.points[0].dist(p) >= (minimum.min(22.) * self.scale).max(18.);
            }
        }
        if msg == WM_RBUTTONUP {
            return if self.started {
                Step::Execute
            } else {
                Step::Replay
            };
        }
        if self.started && now.wrapping_sub(self.preview) >= PREVIEW_MS {
            self.preview = now;
            Step::Preview
        } else {
            Step::Pass
        }
    }

    // Only decimate the visual feedback. Recognition still gets every recorded point.
    fn preview_points(&self) -> Vec<Point> {
        let last = self.points.len() - 1;
        let stride = last.div_ceil(PREVIEW_POINTS - 1).max(1);
        self.points[..last]
            .iter()
            .step_by(stride)
            .chain(&self.points[last..])
            .copied()
            .collect()
    }
}

fn desktop(root: &str, child: &str, shell: u32, target: u32) -> bool {
    shell != 0
        && target == shell
        && matches!(root, "Progman" | "WorkerW")
        && matches!(
            child,
            "Progman" | "WorkerW" | "SHELLDLL_DefView" | "SysListView32"
        )
}
unsafe fn class(hwnd: HWND) -> String {
    let mut buf = [0; 64];
    let n = GetClassNameW(hwnd, &mut buf);
    String::from_utf16_lossy(&buf[..n.max(0) as usize])
}
unsafe fn pid(hwnd: HWND) -> u32 {
    let mut pid = 0;
    GetWindowThreadProcessId(hwnd, Some(&mut pid));
    pid
}
unsafe fn integrity(process: HANDLE) -> Option<u32> {
    let mut token = HANDLE::default();
    OpenProcessToken(process, TOKEN_QUERY, &mut token).ok()?;
    let token = Owned::new(token);
    let mut buffer = [0usize; 32];
    let mut length = 0;
    GetTokenInformation(
        *token,
        TokenIntegrityLevel,
        Some(buffer.as_mut_ptr().cast()),
        size_of::<[usize; 32]>() as u32,
        &mut length,
    )
    .ok()?;
    if (length as usize) < size_of::<TOKEN_MANDATORY_LABEL>() {
        return None;
    }
    let sid = (*buffer.as_ptr().cast::<TOKEN_MANDATORY_LABEL>()).Label.Sid;
    if !IsValidSid(sid).as_bool() {
        return None;
    }
    let last = (*GetSidSubAuthorityCount(sid)).checked_sub(1)?;
    Some(*GetSidSubAuthority(sid, last as u32))
}
pub fn display(point: POINT) -> Option<(RECT, f64)> {
    unsafe {
        let monitor = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
        let mut info = MONITORINFO {
            cbSize: size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            return None;
        }
        let (mut x, mut y) = (96, 96);
        let _ = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut x, &mut y);
        Some((info.rcWork, (x as f64 / 96.).clamp(1., 6.)))
    }
}
unsafe fn fullscreen(root: HWND) -> bool {
    let mut rect = RECT::default();
    let style = GetWindowLongW(root, GWL_STYLE) as u32;
    if style & (WS_CAPTION | WS_THICKFRAME).0 != 0 || GetWindowRect(root, &mut rect).is_err() {
        return false;
    }
    let mut info = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    if !GetMonitorInfoW(MonitorFromWindow(root, MONITOR_DEFAULTTONEAREST), &mut info).as_bool() {
        return false;
    }
    let b = info.rcMonitor;
    rect.left <= b.left && rect.top <= b.top && rect.right >= b.right && rect.bottom >= b.bottom
}
fn held(key: VIRTUAL_KEY) -> bool {
    unsafe { GetAsyncKeyState(key.0 as i32) < 0 }
}

#[derive(Default)]
struct Control {
    stop: AtomicBool,
    generation: AtomicU32,
    preview_pending: AtomicBool,
}

struct Mouse {
    owner: usize,
    tx: SyncSender<(u32, Instant, Event)>,
    desktop_only: bool,
    bypass: bool,
    show: bool,
    minimum: f64,
    excluded: Vec<String>,
    level: u32,
    stroke: Option<Stroke>,
    observed: Instant,
    down_at: Instant,
    timer: usize,
    discard_up: bool,
    generation: u32,
    control: Arc<Control>,
}
impl Mouse {
    fn active(&self) -> bool {
        !self.control.stop.load(Ordering::Relaxed)
            && self.generation == self.control.generation.load(Ordering::Relaxed)
    }
    unsafe fn eligible(&self, point: POINT) -> Option<f64> {
        if [VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN, VK_ESCAPE]
            .into_iter()
            .any(held)
        {
            return None;
        }
        let target = WindowFromPoint(point);
        let root = GetAncestor(target, GA_ROOT);
        let id = pid(target);
        if root.is_invalid() || id == 0 || id == std::process::id() {
            return None;
        }
        let is_desktop = desktop(&class(root), &class(target), pid(GetShellWindow()), id);
        if !is_desktop && (self.desktop_only || (self.bypass && fullscreen(root))) {
            return None;
        }
        let process = Owned::new(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, id).ok()?);
        if integrity(*process)? > self.level {
            return None;
        }
        if !self.excluded.is_empty() {
            let mut buf = [0u16; 1024];
            let mut len = buf.len() as u32;
            QueryFullProcessImageNameW(
                *process,
                PROCESS_NAME_WIN32,
                PWSTR(buf.as_mut_ptr()),
                &mut len,
            )
            .ok()?;
            let path = String::from_utf16_lossy(&buf[..len as usize]);
            let name = Path::new(&path).file_name()?.to_str()?.to_lowercase();
            if self.excluded.contains(&name) {
                return None;
            }
        }
        Some(display(point)?.1)
    }
    fn send(&self, e: Event) {
        let preview = matches!(e, Event::Preview(..));
        if self
            .tx
            .try_send((self.generation, Instant::now(), e))
            .is_err()
        {
            if preview {
                self.control.preview_pending.store(false, Ordering::Relaxed);
            }
            return;
        }
        unsafe {
            let _ = PostMessageW(Some(HWND(self.owner as _)), NOTIFY, WPARAM(0), LPARAM(0));
        }
    }
    unsafe fn finish(&mut self) {
        self.stroke = None;
        if self.timer != 0 {
            let _ = KillTimer(None, self.timer);
            self.timer = 0;
        }
    }
    unsafe fn handle(&mut self, msg: u32, data: &MSLLHOOKSTRUCT) -> bool {
        let p = Point::at(data.pt.x, data.pt.y);
        if msg == WM_RBUTTONDOWN {
            self.discard_up = false;
            if self.stroke.is_some() {
                self.finish();
                self.send(Event::Cancel)
            }
            let Some(scale) = self.eligible(data.pt) else {
                return false;
            };
            // Window/process queries can outlive a settings change or suspend.
            if !self.active() {
                return false;
            }
            self.stroke = Some(Stroke::new(p, data.time, scale));
            self.down_at = self.observed;
            self.timer = SetTimer(None, 0, 20, None);
            return true;
        }
        if msg == WM_RBUTTONUP && std::mem::take(&mut self.discard_up) {
            return true;
        }
        let Some(s) = &mut self.stroke else {
            return false;
        };
        let cancelled = s.cancelled;
        let step = s.next(msg, p, data.time, self.minimum, held(VK_ESCAPE));
        let event = match step {
            Step::Preview
                if self.show && !self.control.preview_pending.swap(true, Ordering::Relaxed) =>
            {
                Some(Event::Preview(s.preview_points(), s.scale))
            }
            Step::Execute => Some(Event::Complete(std::mem::take(&mut s.points), s.scale)),
            Step::Cancel if !cancelled => Some(Event::Cancel),
            Step::Replay if !replay() => Some(Event::ReplayFailed),
            _ => None,
        };
        if msg == WM_RBUTTONUP {
            self.finish()
        }
        if let Some(e) = event {
            self.send(e)
        }
        msg == WM_RBUTTONUP
    }
    unsafe fn poll(&mut self) {
        if let Some(s) = &mut self.stroke {
            // The hook suppressed the down event, so asynchronous right-button state
            // cannot tell a pause from a release. Wait for WM_RBUTTONUP or the timeout.
            if self.down_at.elapsed() > Duration::from_secs(15) {
                self.finish();
                self.discard_up = true;
                self.send(Event::Cancel)
            } else if !s.cancelled && held(VK_ESCAPE) {
                s.cancelled = true;
                self.send(Event::Cancel)
            }
        }
    }
}

unsafe fn replay() -> bool {
    replay_with(GetSystemMetrics(SM_SWAPBUTTON) != 0, |inputs| {
        SendInput(inputs, size_of::<INPUT>() as i32)
    })
}

fn replay_with(swapped: bool, mut send: impl FnMut(&[INPUT]) -> u32) -> bool {
    // The hook handles a logical secondary click. SendInput takes physical buttons.
    let (down, up) = if swapped {
        (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
    } else {
        (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP)
    };
    let mouse = |flags| INPUT {
        r#type: INPUT_MOUSE,
        Anonymous: INPUT_0 {
            mi: MOUSEINPUT {
                dwFlags: flags,
                ..Default::default()
            },
        },
    };
    let up = mouse(up);
    match send(&[mouse(down), up]) {
        2 => true,
        1 => send(&[up]) == 1,
        _ => false,
    }
}

fn observe(last: &mut Instant, flags: u32) -> bool {
    // Injected movement still proves the hook is alive, even when ignored as a gesture.
    *last = Instant::now();
    flags & LLMHF_INJECTED == 0
}

thread_local! {static STATE:RefCell<Option<Mouse>>=const{RefCell::new(None)};}
unsafe extern "system" fn callback(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
    if code >= 0
        && l.0 != 0
        && matches!(
            w.0 as u32,
            WM_MOUSEMOVE
                | WM_RBUTTONDOWN
                | WM_RBUTTONUP
                | WM_MBUTTONDOWN
                | WM_XBUTTONDOWN
                | WM_LBUTTONDOWN
        )
    {
        let data = &*(l.0 as *const MSLLHOOKSTRUCT);
        if STATE.with(|cell| {
            cell.try_borrow_mut().ok().is_some_and(|mut state| {
                state.as_mut().is_some_and(|s| {
                    observe(&mut s.observed, data.flags)
                        && (s.stroke.is_some()
                            || matches!(w.0 as u32, WM_RBUTTONDOWN | WM_RBUTTONUP))
                        && s.active()
                        && s.handle(w.0 as u32, data)
                })
            })
        }) {
            return LRESULT(1);
        }
    }
    CallNextHookEx(None, code, w, l)
}

// A timed-out or stopping thread still owns its slot until it actually returns.
// The named mutex in listen() separately protects against other processes.
static LISTENING: AtomicBool = AtomicBool::new(false);
struct ListenerSlot;
impl ListenerSlot {
    fn acquire() -> Result<Self, String> {
        if LISTENING.swap(true, Ordering::AcqRel) {
            return Err("上一次鼠标监听尚未退出，请稍后重试。".into());
        }
        Ok(Self)
    }
}
impl Drop for ListenerSlot {
    fn drop(&mut self) {
        LISTENING.store(false, Ordering::Release);
    }
}

pub struct Listener {
    thread: JoinHandle<()>,
    tid: u32,
    control: Arc<Control>,
    rx: Receiver<(u32, Instant, Event)>,
}
impl Listener {
    pub fn start(hwnd: HWND, prefs: &Settings) -> Result<Self, String> {
        let slot = ListenerSlot::acquire()?;
        let (tx, rx) = sync_channel(16);
        let (ready, started) = sync_channel(1);
        let control = Arc::new(Control::default());
        let mouse = Mouse {
            owner: hwnd.0 as usize,
            tx,
            desktop_only: prefs.desktop_only,
            bypass: prefs.bypass_fullscreen,
            show: prefs.show_trail,
            minimum: prefs.minimum_length,
            excluded: prefs.excluded_processes.clone(),
            level: 0,
            stroke: None,
            observed: Instant::now(),
            down_at: Instant::now(),
            timer: 0,
            discard_up: false,
            generation: 0,
            control: control.clone(),
        };
        let thread = thread::Builder::new()
            .name("QingDesk gestures".into())
            .spawn(move || {
                let _slot = slot;
                if let Err(e) = unsafe { listen(mouse, &ready) } {
                    let _ = ready.try_send(Err(e));
                }
            })
            .map_err(|e| e.to_string())?;
        let tid = started
            .recv_timeout(Duration::from_millis(300))
            .map_err(|_| {
                control.stop.store(true, Ordering::Relaxed);
                "手势线程未能及时初始化，请稍后修复鼠标监听。".to_string()
            })??;
        Ok(Self {
            thread,
            tid,
            control,
            rx,
        })
    }
    pub fn next_event(&self) -> Option<(Instant, Event)> {
        while let Ok((generation, at, event)) = self.rx.try_recv() {
            if matches!(event, Event::Preview(..)) {
                self.control.preview_pending.store(false, Ordering::Relaxed)
            }
            if generation == self.control.generation.load(Ordering::Relaxed) {
                return Some((at, event));
            }
        }
        None
    }
    pub fn running(&self) -> bool {
        !self.thread.is_finished()
    }
    pub fn resume(&self) {
        self.control.generation.fetch_add(1, Ordering::Relaxed);
        self.wake();
    }
    fn wake(&self) {
        if self.running() {
            unsafe {
                let _ = PostThreadMessageW(self.tid, NOTIFY, WPARAM(0), LPARAM(0));
            }
        }
    }
}
impl Drop for Listener {
    fn drop(&mut self) {
        self.control.stop.store(true, Ordering::Relaxed);
        self.wake();
        // Never join a hook thread from the window that might be blocking it.
    }
}
unsafe fn listen(mut mouse: Mouse, ready: &SyncSender<Result<u32, String>>) -> Result<(), String> {
    let lock = Owned::new(
        CreateMutexW(None, false, w!("Local\\GestureFlow.Desktop")).map_err(|e| e.to_string())?,
    );
    if !matches!(
        WaitForSingleObject(*lock, 0),
        WAIT_OBJECT_0 | WAIT_ABANDONED
    ) {
        return Err("原版清桌或独立版 GestureFlow 已接管鼠标手势，请先退出该程序。".into());
    }
    mouse.level = integrity(GetCurrentProcess()).ok_or("无法读取进程权限")?;
    let control = mouse.control.clone();
    if control.stop.load(Ordering::Relaxed) {
        return Ok(());
    }
    let instance = HINSTANCE(GetModuleHandleW(None).map_err(|e| e.to_string())?.0);
    let mut msg = MSG::default();
    let _ = PeekMessageW(&mut msg, None, 0, 0, PM_NOREMOVE);
    let mut hook = SetWindowsHookExW(WH_MOUSE_LL, Some(callback), Some(instance), 0)
        .map_err(|e| e.to_string())?;
    let watchdog = SetTimer(None, 0, 1000, None);
    STATE.with(|cell| *cell.borrow_mut() = Some(mouse));
    let mut prev = POINT::default();
    let _ = GetCursorPos(&mut prev);
    let started = ready.send(Ok(GetCurrentThreadId())).is_ok();
    while started
        && !control.stop.load(Ordering::Relaxed)
        && GetMessageW(&mut msg, None, 0, 0).0 > 0
    {
        if control.stop.load(Ordering::Relaxed) {
            break;
        }
        if msg.message != WM_TIMER && msg.message != NOTIFY {
            continue;
        }
        let (resumed, stale) = STATE.with(|cell| {
            let mut state = cell.borrow_mut();
            let Some(mouse) = state.as_mut() else {
                return (false, false);
            };
            let generation = control.generation.load(Ordering::Relaxed);
            if mouse.generation != generation {
                mouse.discard_up |= mouse.stroke.is_some();
                mouse.finish();
                mouse.generation = generation;
                mouse.observed = Instant::now();
                return (true, false);
            }
            mouse.poll();
            (
                false,
                mouse.stroke.is_none() && mouse.observed.elapsed() > Duration::from_secs(2),
            )
        });
        let mut refresh = resumed;
        if msg.wParam.0 == watchdog {
            let mut now = POINT::default();
            if GetCursorPos(&mut now).is_ok() {
                // Windows can drop idle hooks after suspend or a timeout.
                refresh |= stale && now != prev;
                prev = now;
            }
        }
        if refresh {
            if let Ok(new) = SetWindowsHookExW(WH_MOUSE_LL, Some(callback), Some(instance), 0) {
                let _ = UnhookWindowsHookEx(hook);
                hook = new;
            }
        }
    }
    let _ = UnhookWindowsHookEx(hook);
    if watchdog != 0 {
        let _ = KillTimer(None, watchdog);
    }
    STATE.with(|cell| {
        if let Some(mut m) = cell.borrow_mut().take() {
            m.finish()
        }
    });
    let _ = ReleaseMutex(*lock);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fast_strokes_limit_preview_rate_and_size_without_losing_recognition_data() {
        let mut stroke = Stroke::new(Point::at(0, 0), 0, 1.);
        let mut frames = 0;
        for i in 1..10000 {
            if stroke.next(WM_MOUSEMOVE, Point::at(i * 2, 0), i as u32 / 10, 45., false)
                == Step::Preview
            {
                frames += 1;
            }
        }
        assert!((29..=31).contains(&frames));
        let points = stroke.preview_points();
        assert!(points.len() <= PREVIEW_POINTS);
        assert_eq!(points[0].x, 0.);
        assert_eq!(points.last().unwrap().x, 19998.);
        assert_eq!(
            stroke.next(WM_RBUTTONUP, Point::at(19998, 0), 1001, 45., false),
            Step::Execute
        );
        assert_eq!(stroke.points.len(), 10000);
    }
    #[test]
    fn stopping_worker_prevents_duplicate_threads_until_it_returns() {
        let slot = ListenerSlot::acquire().unwrap();
        assert!(ListenerSlot::acquire().is_err());
        drop(slot);
        assert!(ListenerSlot::acquire().is_ok());
    }
    #[test]
    fn resume_discards_old_previews_and_actions_without_starting_a_new_thread() {
        let (tx, rx) = sync_channel(3);
        let control = Arc::new(Control::default());
        control.preview_pending.store(true, Ordering::Relaxed);
        let thread = thread::spawn(|| {});
        while !thread.is_finished() {
            thread::yield_now();
        }
        let listener = Listener {
            thread,
            tid: 0,
            control,
            rx,
        };
        tx.send((0, Instant::now(), Event::Preview(vec![], 1.)))
            .unwrap();
        listener.resume();
        tx.send((0, Instant::now(), Event::Complete(vec![], 1.)))
            .unwrap();
        tx.send((1, Instant::now(), Event::Cancel)).unwrap();
        assert!(matches!(listener.next_event(), Some((_, Event::Cancel))));
        assert!(!listener.control.preview_pending.load(Ordering::Relaxed));
        assert!(listener.next_event().is_none());
    }
    #[test]
    fn injected_movement_refreshes_watchdog_without_becoming_a_gesture() {
        let stale = Instant::now() - Duration::from_secs(3);
        let mut seen = stale;
        assert!(!observe(&mut seen, LLMHF_INJECTED));
        assert!(seen > stale);
        assert!(observe(&mut seen, 0));
    }
    #[test]
    fn secondary_click_uses_the_configured_physical_button_and_retries_only_release() {
        for (swapped, down, up) in [
            (false, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            (true, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        ] {
            for (sent, expected) in [(0, false), (1, true), (2, true)] {
                let mut batches = vec![];
                let success = replay_with(swapped, |inputs| {
                    batches.push(
                        inputs
                            .iter()
                            .map(|input| unsafe { input.Anonymous.mi.dwFlags })
                            .collect::<Vec<_>>(),
                    );
                    if inputs.len() == 2 {
                        sent
                    } else {
                        1
                    }
                });
                assert_eq!(success, expected);
                assert_eq!(batches[0], [down, up]);
                if sent == 1 {
                    assert_eq!(batches[1], [up]);
                } else {
                    assert_eq!(batches.len(), 1);
                }
            }
        }
    }
    #[test]
    fn a_pause_during_a_long_stroke_does_not_count_as_release() {
        let mut stroke = Stroke::new(Point::at(1, 2), 5, 1.);
        assert_eq!(
            stroke.next(WM_MOUSEMOVE, Point::at(25, 2), 1200, 45., false),
            Step::Preview
        );
        assert_eq!(
            stroke.next(WM_RBUTTONUP, Point::at(105, 2), 9400, 45., false),
            Step::Execute
        );
    }
    #[test]
    fn only_explorer_desktop_is_eligible() {
        assert!(desktop("WorkerW", "SysListView32", 5, 5));
        assert!(desktop("Progman", "SHELLDLL_DefView", 5, 5));
        assert!(!desktop("Progman", "SHELLDLL_DefView", 5, 2));
        assert!(!desktop("CabinetWClass", "SysListView32", 5, 5));
        assert!(!desktop("WorkerW", "QingDeskDock", 5, 5));
    }
    #[test]
    fn click_replays_but_escape_other_buttons_and_timeout_cancel() {
        let p = Point::at(-50, 30);
        let mut click = Stroke::new(p, u32::MAX - 10, 2.);
        assert_eq!(
            click.next(WM_RBUTTONUP, Point::at(-35, 32), 5, 45., false),
            Step::Replay
        );
        for (msg, abort, ms) in [
            (WM_LBUTTONDOWN, false, 10),
            (WM_MOUSEMOVE, true, 20),
            (WM_MOUSEMOVE, false, 15001),
        ] {
            let mut stroke = Stroke::new(p, 0, 1.);
            assert_eq!(stroke.next(msg, p, ms, 45., abort), Step::Cancel);
            assert_eq!(
                stroke.next(WM_RBUTTONUP, Point::at(90, 10), ms, 45., false),
                Step::Cancel
            );
        }
        let mut draw = Stroke::new(p, 0, 1.);
        assert_eq!(
            draw.next(WM_MOUSEMOVE, Point::at(50, 30), 3, 45., false),
            Step::Preview
        );
        assert_eq!(
            draw.next(WM_RBUTTONUP, Point::at(80, 30), 10, 45., false),
            Step::Execute
        );
    }
}
