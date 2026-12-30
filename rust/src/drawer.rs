use crate::{
    apps::{self, App},
    dialogs,
    paint::{Canvas, Icons, INK},
    settings::Settings,
};
use std::path::Path;
use windows::{
    core::{w, Owned},
    Win32::{
        Foundation::*,
        Graphics::{Dwm::*, Gdi::*},
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            Controls::{EM_LIMITTEXT, EM_SETCUEBANNER, WM_MOUSELEAVE},
            HiDpi::GetDpiForWindow,
            Input::KeyboardAndMouse::*,
            Shell::FOLDERID_Desktop,
            WindowsAndMessaging::*,
        },
    },
};

const TABS: [&str; 4] = ["全部", "应用", "文件夹", "文件"];
const TOP: i32 = 96;
const ROW: i32 = 82;
const FOOTER: i32 = 42;
const FILTER: u32 = WM_APP + 1;
const DISMISS: u32 = WM_APP + 2;
const MUTED: u32 = 0xff536378;

fn category(path: &Path, directory: bool) -> usize {
    if directory {
        2
    } else if path.extension().is_some_and(|ext| {
        ["lnk", "url", "exe", "appref-ms", "bat", "cmd", "msc"]
            .iter()
            .any(|s| ext.eq_ignore_ascii_case(s))
    }) {
        1
    } else {
        3
    }
}

#[derive(Copy, Clone, Debug, PartialEq, Eq)]
enum Target {
    Item(usize),
    Tab(usize),
    Close,
    Folder,
    Page(i32),
}

struct Grid {
    width: i32,
    height: i32,
    columns: i32,
    cell: i32,
    capacity: usize,
    page: usize,
    tab: usize,
    visible: Vec<usize>,
    hover: Option<Target>,
}

impl Grid {
    fn new(available_width: i32, available_height: i32) -> Self {
        let width = (available_width - 32).clamp(300, 780);
        let columns = ((width - 28) / 98).max(3);
        let rows = ((available_height - TOP - FOOTER - 96) / ROW).clamp(1, 5);
        Self {
            width,
            height: TOP + rows * ROW + FOOTER,
            columns,
            cell: (width - 28) / columns,
            capacity: (rows * columns) as usize,
            page: 0,
            tab: 0,
            visible: vec![],
            hover: None,
        }
    }

    fn filter(&mut self, items: &[(App, usize)], query: &str, tab: usize) {
        let needle = query.trim().to_lowercase();
        self.tab = tab;
        self.page = 0;
        self.hover = None;
        self.visible = items
            .iter()
            .enumerate()
            .filter_map(|(i, (item, kind))| {
                ((tab == 0 || tab == *kind)
                    && (needle.is_empty() || item.name.to_lowercase().contains(&needle)))
                .then_some(i)
            })
            .collect();
    }

    fn pages(&self) -> usize {
        self.visible.len().div_ceil(self.capacity).max(1)
    }

    fn turn(&mut self, delta: i32) {
        self.page = self
            .page
            .saturating_add_signed(delta as isize)
            .min(self.pages() - 1);
        self.hover = None;
    }

    fn hit(&self, x: i32, y: i32) -> Option<Target> {
        if (12..44).contains(&y) && (self.width - 46..self.width - 14).contains(&x) {
            return Some(Target::Close);
        }
        if (54..84).contains(&y) {
            if (16..16 + 64 * 4).contains(&x) {
                return Some(Target::Tab(((x - 16) / 64) as usize));
            }
            if self.width >= 406 && (self.width - 132..self.width - 14).contains(&x) {
                return Some(Target::Folder);
            }
        }
        if (self.height - FOOTER..self.height).contains(&y) {
            if (self.width - 154..self.width - 120).contains(&x) {
                return Some(Target::Page(-1));
            }
            if (self.width - 48..self.width - 14).contains(&x) {
                return Some(Target::Page(1));
            }
        }
        if (TOP..self.height - FOOTER).contains(&y)
            && (14..14 + self.columns * self.cell).contains(&x)
        {
            let slot = ((y - TOP) / ROW * self.columns + (x - 14) / self.cell) as usize;
            return self
                .visible
                .get(self.page * self.capacity + slot)
                .copied()
                .map(Target::Item);
        }
        None
    }

    fn draw(&self, c: &Canvas, items: &[(App, usize)], icons: &mut Icons) {
        let w = self.width;
        let foot = self.height - FOOTER;
        c.rect(0, 0, w, self.height, 0, 0xfff5f8fc);
        c.left(22, 10, 72, 36, "桌面", 20, INK);
        c.rect(90, 10, w - 148, 36, 10, 0xffdde5ef);
        c.rect(91, 11, w - 150, 34, 9, 0xffffffff);
        c.glyph(95, 10, 32, 36, "\u{E721}", 15);
        let button = |x, y, width, label, target, selected| {
            let hover = self.hover == Some(target);
            if selected || hover {
                c.rect(
                    x,
                    y,
                    width,
                    28,
                    8,
                    if selected { 0xffdbeaff } else { 0xffe7edf5 },
                );
            }
            c.text(
                x,
                y,
                width,
                28,
                label,
                if matches!(target, Target::Page(_) | Target::Close) {
                    18
                } else {
                    13
                },
                if selected { 0xff1557aa } else { MUTED },
            );
        };
        button(w - 46, 14, 32, "×", Target::Close, false);
        for (i, name) in TABS.iter().enumerate() {
            button(
                16 + 64 * i as i32,
                55,
                62,
                name,
                Target::Tab(i),
                i == self.tab,
            );
        }
        if w >= 406 {
            button(w - 132, 55, 118, "打开桌面目录", Target::Folder, false);
        }
        c.line(18, 90, w - 18, 90, 1, 0xffdce4ef);
        if self.visible.is_empty() {
            c.text(0, TOP, w, foot - TOP, "没有匹配的桌面项目", 15, MUTED);
        }
        for (slot, &i) in self
            .visible
            .iter()
            .skip(self.page * self.capacity)
            .take(self.capacity)
            .enumerate()
        {
            let x = 14 + slot as i32 % self.columns * self.cell;
            let y = TOP + slot as i32 / self.columns * ROW;
            let (app, kind) = &items[i];
            if self.hover == Some(Target::Item(i)) {
                c.rect(x + 2, y + 2, self.cell - 4, ROW - 4, 11, 0xffe0ecfc);
            }
            let left = x + (self.cell - 40) / 2;
            if !c.icon(icons, &app.icon, left, y + 8, 40) {
                c.glyph(
                    left,
                    y + 8,
                    40,
                    40,
                    match kind {
                        1 => "\u{E71D}",
                        2 => "\u{E8B7}",
                        _ => "\u{E8A5}",
                    },
                    31,
                );
            }
            c.text(x + 4, y + 51, self.cell - 8, 24, &app.name, 12, INK);
        }
        c.line(18, foot, w - 18, foot, 1, 0xffdce4ef);
        let hint = match self.hover {
            Some(Target::Item(i)) => items[i].0.name.clone(),
            _ => format!("{} / {} 项", self.visible.len(), items.len()),
        };
        c.left(22, foot, w - 182, FOOTER, &hint, 12, MUTED);
        button(w - 154, foot + 7, 34, "‹", Target::Page(-1), false);
        button(w - 48, foot + 7, 34, "›", Target::Page(1), false);
        c.text(
            w - 120,
            foot,
            72,
            FOOTER,
            &format!("{} / {}", self.page + 1, self.pages()),
            12,
            INK,
        );
    }
}

fn drawer_action(msg: u32, w: WPARAM) -> Option<u32> {
    match msg {
        WM_CLOSE | WM_DISPLAYCHANGE | WM_DPICHANGED => Some(DISMISS),
        WM_ACTIVATE if w.0 as u16 == WA_INACTIVE as u16 => Some(DISMISS),
        WM_COMMAND if w.0 >> 16 == EN_CHANGE as usize => Some(FILTER),
        _ => None,
    }
}

unsafe extern "system" fn drawer_proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if let Some(action) = drawer_action(msg, w) {
        let _ = PostMessageW(Some(hwnd), action, WPARAM(0), LPARAM(0));
        LRESULT(0)
    } else if msg == WM_ERASEBKGND {
        LRESULT(1)
    } else {
        DefWindowProcW(hwnd, msg, w, l)
    }
}

pub fn show(owner: HWND, settings: &mut Settings) -> Result<(), String> {
    let items: Vec<_> = apps::desktop()
        .into_iter()
        .map(|app| {
            let path = Path::new(&app.path);
            let kind = category(path, path.is_dir());
            (app, kind)
        })
        .collect();
    let choice = unsafe { popup(owner, &items)? };
    // Let Explorer or the chosen application take focus only after closing the drawer.
    match choice {
        Some((Target::Item(i), true)) => {
            settings.edit(owner, &items[i].0, true);
        }
        Some((Target::Item(i), false)) => crate::open(&items[i].0),
        Some((Target::Folder, _)) => {
            if let Some(folder) = apps::folder(FOLDERID_Desktop).and_then(|d| apps::app(&d, true)) {
                crate::open(&folder);
            }
        }
        _ => {}
    }
    Ok(())
}

unsafe fn popup(owner: HWND, items: &[(App, usize)]) -> Result<Option<(Target, bool)>, String> {
    let mut monitor = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    if !GetMonitorInfoW(
        MonitorFromWindow(owner, MONITOR_DEFAULTTONEAREST),
        &mut monitor,
    )
    .as_bool()
    {
        return Err("无法定位桌面工作区".into());
    }
    let work = monitor.rcWork;
    let scale = GetDpiForWindow(owner).max(96) as f32 / 96.;
    let px = |n: i32| (n as f32 * scale).round() as i32;
    let mut grid = Grid::new(
        ((work.right - work.left) as f32 / scale) as i32,
        ((work.bottom - work.top) as f32 / scale) as i32,
    );
    grid.filter(items, "", 0);
    let class = WNDCLASSW {
        hInstance: GetModuleHandleW(None).map_err(|e| e.to_string())?.into(),
        lpszClassName: w!("QingDesk.Rust.Drawer"),
        lpfnWndProc: Some(drawer_proc),
        hCursor: LoadCursorW(None, IDC_ARROW).map_err(|e| e.to_string())?,
        ..Default::default()
    };
    if RegisterClassW(&class) == 0 {
        return Err("无法注册桌面抽屉窗口".into());
    }
    let font = Owned::new(CreateFontW(
        -px(14),
        0,
        0,
        0,
        FW_NORMAL.0 as i32,
        0,
        0,
        0,
        DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS,
        CLIP_DEFAULT_PRECIS,
        DEFAULT_QUALITY,
        DEFAULT_PITCH.0 as u32,
        w!("Microsoft YaHei UI"),
    ));
    let result = CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
        class.lpszClassName,
        w!("清桌 · 桌面"),
        WS_POPUP | WS_CLIPCHILDREN,
        work.left + (work.right - work.left - px(grid.width)) / 2,
        (work.bottom - px(grid.height + 80)).max(work.top + px(8)),
        px(grid.width),
        px(grid.height),
        Some(owner),
        None,
        Some(class.hInstance),
        None,
    )
    .map_err(|e| e.to_string())
    .and_then(|hwnd| {
        let corners = DWMWCP_ROUND;
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_WINDOW_CORNER_PREFERENCE,
            (&raw const corners).cast(),
            size_of::<DWM_WINDOW_CORNER_PREFERENCE>() as u32,
        );
        let result = CreateWindowExW(
            Default::default(),
            w!("EDIT"),
            None,
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | WINDOW_STYLE(ES_AUTOHSCROLL as u32),
            px(129),
            px(17),
            px(grid.width - 198),
            px(22),
            Some(hwnd),
            None,
            Some(class.hInstance),
            None,
        )
        .map_err(|e| e.to_string())
        .and_then(|edit| {
            SendMessageW(edit, WM_SETFONT, Some(WPARAM(font.0 as usize)), None);
            SendMessageW(edit, EM_LIMITTEXT, Some(WPARAM(256)), None);
            SendMessageW(
                edit,
                EM_SETCUEBANNER,
                Some(WPARAM(1)),
                Some(LPARAM(w!("搜索桌面").0 as isize)),
            );
            run(hwnd, edit, items, grid, scale)
        });
        let _ = DestroyWindow(hwnd);
        result
    });
    let _ = UnregisterClassW(class.lpszClassName, Some(class.hInstance));
    result
}

unsafe fn run(
    hwnd: HWND,
    edit: HWND,
    items: &[(App, usize)],
    mut grid: Grid,
    scale: f32,
) -> Result<Option<(Target, bool)>, String> {
    let mut icons = Icons::default();
    let canvas = Canvas::new(grid.width, grid.height, scale)?;
    let _ = ShowWindow(hwnd, SW_SHOW);
    let _ = SetForegroundWindow(hwnd);
    let _ = SetFocus(Some(edit));
    let _ = InvalidateRect(Some(hwnd), None, false);
    let mut m = MSG::default();
    let mut pressed = None;
    let mut wheel = 0;
    loop {
        match GetMessageW(&mut m, Some(hwnd), 0, 0).0 {
            -1 => return Err("无法读取桌面抽屉消息".into()),
            0 => {
                PostQuitMessage(m.wParam.0 as i32);
                return Ok(None);
            }
            _ => {}
        }
        let target = || {
            let n = |p: i16| (p as f32 / scale).floor() as i32;
            grid.hit(n(m.lParam.0 as i16), n((m.lParam.0 >> 16) as i16))
        };
        match m.message {
            DISMISS | WM_CLOSE => return Ok(None),
            FILTER => grid.filter(items, &dialogs::text(edit), grid.tab),
            WM_KEYDOWN if m.wParam.0 == VK_ESCAPE.0 as usize => return Ok(None),
            WM_KEYDOWN if m.wParam.0 == VK_RETURN.0 as usize => {
                if let Some(&i) = grid.visible.get(grid.page * grid.capacity) {
                    return Ok(Some((Target::Item(i), false)));
                }
                continue;
            }
            WM_KEYDOWN if m.wParam.0 == VK_NEXT.0 as usize => grid.turn(1),
            WM_KEYDOWN if m.wParam.0 == VK_PRIOR.0 as usize => grid.turn(-1),
            WM_MOUSEWHEEL => {
                wheel += (m.wParam.0 >> 16) as i16 as i32;
                let delta = wheel / WHEEL_DELTA as i32;
                if delta == 0 {
                    continue;
                }
                wheel %= WHEEL_DELTA as i32;
                grid.turn(-delta);
            }
            WM_MOUSEMOVE if m.hwnd == hwnd => {
                let hit = target();
                if grid.hover == hit {
                    continue;
                }
                if grid.hover.is_none() {
                    let _ = TrackMouseEvent(&mut TRACKMOUSEEVENT {
                        cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                        dwFlags: TME_LEAVE,
                        hwndTrack: hwnd,
                        ..Default::default()
                    });
                }
                grid.hover = hit;
            }
            WM_MOUSELEAVE if m.hwnd == hwnd => {
                pressed = None;
                grid.hover = None;
            }
            WM_LBUTTONDOWN | WM_RBUTTONDOWN if m.hwnd == hwnd => {
                pressed = Some((target(), m.message == WM_RBUTTONDOWN));
                continue;
            }
            WM_LBUTTONUP | WM_RBUTTONUP if m.hwnd == hwnd => {
                let right = m.message == WM_RBUTTONUP;
                let hit = target();
                if pressed.take() != Some((hit, right)) {
                    continue;
                }
                match hit {
                    Some(t @ Target::Item(_)) => return Ok(Some((t, right))),
                    Some(Target::Close) if !right => return Ok(None),
                    Some(Target::Folder) if !right => return Ok(Some((Target::Folder, false))),
                    Some(Target::Page(delta)) if !right => grid.turn(delta),
                    Some(Target::Tab(tab)) if !right => {
                        grid.filter(items, &dialogs::text(edit), tab)
                    }
                    _ => {
                        let _ = SetFocus(Some(edit));
                    }
                }
            }
            WM_PAINT if m.hwnd == hwnd => {
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(hwnd, &mut ps);
                grid.draw(&canvas, items, &mut icons);
                canvas.blit(dc);
                let _ = EndPaint(hwnd, &ps);
                continue;
            }
            _ => {
                let _ = TranslateMessage(&m);
                DispatchMessageW(&m);
                continue;
            }
        }
        let _ = InvalidateRect(Some(hwnd), None, false);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn item(name: &str, kind: usize) -> (App, usize) {
        (
            App {
                name: name.into(),
                path: String::new(),
                icon: String::new(),
            },
            kind,
        )
    }

    #[test]
    fn only_top_level_deactivation_dismisses_during_input() {
        assert_eq!(drawer_action(WM_ACTIVATE, WPARAM(0)), Some(DISMISS));
        assert_eq!(drawer_action(WM_ACTIVATE, WPARAM(1)), None);
        assert_eq!(drawer_action(WM_KILLFOCUS, WPARAM(0)), None);
        assert_eq!(
            drawer_action(WM_COMMAND, WPARAM((EN_CHANGE as usize) << 16)),
            Some(FILTER)
        );
    }

    #[test]
    fn synthetic_grid_paints_selection_to_memory() {
        let _graphics = crate::paint::Graphics::init().unwrap();
        let mut grid = Grid::new(460, 360);
        let items = [item("图纸", 2), item("会议纪要.pdf", 3)];
        grid.filter(&items, "", 0);
        grid.hover = grid.hit(26, TOP + 12);
        let canvas = Canvas::new(grid.width, grid.height, 1.0).unwrap();
        grid.draw(&canvas, &items, &mut Icons::default());
        unsafe {
            let dc = CreateCompatibleDC(None);
            let bitmap = Owned::new(CreateBitmap(grid.width, grid.height, 1, 32, None));
            let old = SelectObject(dc, HGDIOBJ(bitmap.0));
            canvas.blit(dc);
            let selected = GetPixel(dc, 26, TOP + 12);
            let plain = GetPixel(dc, 26 + grid.cell, TOP + 12);
            SelectObject(dc, old);
            let _ = DeleteDC(dc);
            assert_eq!(selected.0, 0xFCECE0);
            assert_eq!(plain.0, 0xFCF8F5);
        }
    }

    #[test]
    fn search_preserves_indices_and_resets_the_page() {
        assert_eq!(category(Path::new("A.LNK"), false), 1);
        assert_eq!(category(Path::new("A.lnk"), true), 2);
        assert_eq!(category(Path::new("A.xlsx"), false), 3);
        let items = vec![item("工具", 2), item("Orca", 1), item("Orca手册", 3)];
        let mut grid = Grid::new(1080, 720);
        grid.filter(&items, " ORCa ", 0);
        assert_eq!(grid.visible, [1, 2]);
        grid.filter(&items, "手册", 3);
        assert_eq!(grid.hit(20, TOP), Some(Target::Item(2)));
        grid.filter(&items, "Orca", 2);
        assert_eq!(grid.hit(20, TOP), None);
        assert_eq!(grid.pages(), 1);
    }

    #[test]
    fn narrow_grid_paginates_without_phantom_targets() {
        let items = vec![item("test", 1); 115];
        for (width, height) in [(352, 360), (780, 600), (1920, 1080)] {
            let mut grid = Grid::new(width, height);
            grid.filter(&items, "", 0);
            assert!(grid.height < height && grid.width < width);
            grid.turn(-1);
            assert_eq!(grid.page, 0);
            grid.turn(1);
            assert_eq!(grid.hit(14, TOP), Some(Target::Item(grid.capacity)));
            grid.turn(500);
            assert_eq!(grid.page + 1, grid.pages());
            assert_eq!(grid.hit(grid.width - 2, TOP), None);
            grid.filter(&items, "", 1);
            assert_eq!(grid.page, 0);
            assert_eq!(grid.hit(17, 62), Some(Target::Tab(0)));
            assert_eq!(grid.hit(grid.width - 25, 23), Some(Target::Close));
        }
    }
}
