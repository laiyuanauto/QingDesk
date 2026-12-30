use super::{
    config::{self, Kind, Rule, Settings},
    cursor, draw_path, hook, place,
    ring::confirm,
    shape::{self, Point, Shape},
    Ui,
};
use crate::{
    choose,
    dialogs::{input, pick},
    paint::Canvas,
    warn,
};
use windows::{
    core::{w, HSTRING},
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

fn notice(owner: HWND, body: &str) {
    unsafe {
        MessageBoxW(
            Some(owner),
            &HSTRING::from(body),
            w!("清桌 · 鼠标手势"),
            MB_OK | MB_ICONINFORMATION,
        );
    }
}
fn mark(value: bool) -> &'static str {
    if value {
        "✓"
    } else {
        "　"
    }
}
pub(super) fn settings(owner: HWND, ui: &mut Ui, mut enabled: bool) -> (bool, bool) {
    loop {
        let prefs = &ui.data.settings;
        let items = [
            if enabled {
                "暂停手势识别".into()
            } else {
                "开启手势识别".into()
            },
            "显示快捷圆环".into(),
            "编辑圆环槽位…".into(),
            format!("管理手势（{} 条）…", prefs.rules.len()),
            "添加手势…".into(),
            "试画并识别（不执行动作）…".into(),
            format!("{} 仅在桌面识别", mark(prefs.desktop_only)),
            format!("{} 显示轨迹与结果", mark(prefs.show_trail)),
            format!("{} 跳过全屏应用", mark(prefs.bypass_fullscreen)),
            format!("识别严格度　{:.0}%…", prefs.threshold * 100.),
            format!("最短轨迹　{:.0} 像素…", prefs.minimum_length),
            format!("排除程序（{} 个）…", prefs.excluded_processes.len()),
            "修复鼠标监听".into(),
            "运行记录…".into(),
            "使用说明…".into(),
            "打开配置文件夹".into(),
            "完成".into(),
        ];
        let Some(command) = choose(owner, items.iter().map(String::as_str)) else {
            break;
        };
        let mut next = prefs.clone();
        match command {
            0 => next.enabled = !enabled,
            1 => return (enabled, true),
            2 => {
                let mut labels = ui
                    .data
                    .ring
                    .slots
                    .iter()
                    .map(|s| {
                        format!(
                            "{}　{}",
                            s.index + 1,
                            if s.launch_target.is_empty() {
                                "添加快捷方式…"
                            } else {
                                &s.name
                            }
                        )
                    })
                    .collect::<Vec<_>>();
                labels.push(format!("{} 固定圆环", mark(ui.data.ring.pin_ring)));
                labels.push(format!(
                    "{} 在鼠标位置显示",
                    mark(ui.data.ring.popup_at_cursor)
                ));
                labels.push("清空全部槽位…".into());
                match choose(owner, labels.iter().map(String::as_str)) {
                    Some(i @ 0..=7) => ui.slot_menu(owner, i),
                    Some(10) => {
                        if confirm(owner, "清空圆环的全部 8 个快捷方式？原文件会保留。")
                        {
                            let mut ring = ui.data.ring.clone();
                            ring.slots.clear();
                            ring.normalize();
                            ui.store_ring(ring);
                        }
                    }
                    Some(i) => ui.toggle_ring(i == 8),
                    None => {}
                }
                continue;
            }
            3 => {
                let labels = prefs
                    .rules
                    .iter()
                    .map(|r| {
                        format!(
                            "{} {}　·　{}　{}",
                            mark(r.enabled),
                            r.name,
                            r.kind.label(),
                            shape_name(&r.points)
                        )
                    })
                    .collect::<Vec<_>>();
                if labels.is_empty() {
                    notice(owner, "尚未配置手势，请选择「添加手势」。");
                    continue;
                }
                let Some(i) = choose(owner, labels.iter().map(String::as_str)) else {
                    continue;
                };
                if !edit_rule(owner, &mut next, Some(i)) {
                    continue;
                }
            }
            4 => {
                if prefs.rules.len() >= 200 {
                    warn("已达到 200 条手势上限。");
                    continue;
                }
                if !edit_rule(owner, &mut next, None) {
                    continue;
                }
            }
            5 => {
                if let Some(p) = record(owner) {
                    let result = shape::recognize(
                        &p,
                        prefs
                            .rules
                            .iter()
                            .enumerate()
                            .filter(|(_, r)| r.enabled)
                            .map(|(i, r)| (i, r.points.as_slice())),
                        prefs.minimum_length,
                        prefs.threshold,
                    );
                    let message = match result {
                        Ok(i) => format!("识别为「{}」，未执行动作。", prefs.rules[i].name),
                        Err(reason) => reason.into(),
                    };
                    notice(owner, &message)
                }
                continue;
            }
            6 => next.desktop_only = !prefs.desktop_only,
            7 => next.show_trail = !prefs.show_trail,
            8 => next.bypass_fullscreen = !prefs.bypass_fullscreen,
            9 => {
                let Some(v) = number(
                    owner,
                    "识别严格度（65–98，推荐 80）",
                    prefs.threshold * 100.,
                    65.,
                    98.,
                ) else {
                    continue;
                };
                next.threshold = v / 100.;
            }
            10 => {
                let Some(v) = number(
                    owner,
                    "最短轨迹（20–300，推荐 45）",
                    prefs.minimum_length,
                    20.,
                    300.,
                ) else {
                    continue;
                };
                next.minimum_length = v;
            }
            11 => {
                let list = prefs.excluded_processes.join(", ");
                let mut options = vec!["添加程序…", "按名称添加…", "清空排除列表"];
                if list.len() <= 500 {
                    options.push("编辑列表…")
                }
                let start = options.len();
                options.extend(prefs.excluded_processes.iter().map(String::as_str));
                match choose(owner, options) {
                    Some(i @ 0..=1) => {
                        let value = if i == 0 {
                            pick(owner, false, false)
                        } else {
                            input(owner, "输入进程名，可用逗号分隔", "")
                        };
                        let Some(s) = value else { continue };
                        next.excluded_processes =
                            config::normalize_exclusions(&format!("{list},{s}"));
                    }
                    Some(2) if confirm(owner, "清空全部排除程序？") => {
                        next.excluded_processes.clear()
                    }
                    Some(i) if i >= start => {
                        if !confirm(
                            owner,
                            &format!("取消排除 {}？", next.excluded_processes[i - start]),
                        ) {
                            continue;
                        }
                        next.excluded_processes.remove(i - start);
                    }
                    Some(3) => {
                        let Some(s) = input(owner, "排除程序（用逗号分隔）", &list)
                        else {
                            continue;
                        };
                        next.excluded_processes = config::normalize_exclusions(&s);
                    }
                    _ => continue,
                }
            }
            12 => next.enabled = true,
            13 => {
                if ui.log.is_empty() {
                    notice(owner, "本次启动后还没有手势记录。")
                } else {
                    notice(
                        owner,
                        &ui.log
                            .iter()
                            .rev()
                            .take(12)
                            .cloned()
                            .collect::<Vec<_>>()
                            .join("\n"),
                    )
                }
                continue;
            }
            14 => {
                notice(owner,"在桌面按住右键绘制手势，松开执行。按 Esc 取消，按住 Ctrl、Shift 或 Alt 可暂时绕过。\n\n默认画圆呼出圆环。左键打开，右键设置，文件可拖入槽位，槽位之间可拖动交换。按 1–8 打开对应槽位，按 Esc 关闭。\n\n选中「仅在桌面识别」可保留应用内的右键操作。");
                continue;
            }
            15 => {
                if !ui.data.open_folder() {
                    warn("无法打开手势配置文件夹。")
                }
                break;
            }
            _ => break,
        }
        let wanted = next.enabled;
        if let Err(e) = ui.data.update(next) {
            warn(&format!("手势设置保存失败，已保留原设置。\n{e}"));
            continue;
        }
        ui.log(if command == 0 && !wanted {
            "手势识别已暂停"
        } else if command == 0 {
            "手势识别已开启"
        } else if command == 12 {
            "请求修复鼠标监听"
        } else {
            "手势设置已保存"
        });
        if command == 0 || command == 12 {
            enabled = wanted;
            break;
        }
    }
    (enabled, false)
}

fn number(owner: HWND, title: &str, value: f64, min: f64, max: f64) -> Option<f64> {
    let s = input(owner, title, &format!("{value:.0}"))?;
    let n = s
        .trim_end_matches('%')
        .parse::<f64>()
        .ok()
        .filter(|v| (min..=max).contains(v));
    if n.is_none() {
        warn(&format!("请输入 {min} 至 {max} 之间的数字。"))
    }
    n
}
fn shape_name(points: &[Point]) -> &'static str {
    let Some(a) = Shape::new(points) else {
        return "未设置";
    };
    for (i, s) in shape::SHAPES.iter().enumerate() {
        if Shape::new(&shape::preset(i)).is_some_and(|b| a.similar(&b) > 0.97) {
            return s;
        }
    }
    "自绘"
}
fn pick_shape(owner: HWND) -> Option<Vec<Point>> {
    let i = choose(owner, ["手绘新轨迹…"].into_iter().chain(shape::SHAPES))?;
    if i == 0 {
        record(owner)
    } else {
        Some(shape::preset(i - 1))
    }
}
fn pick_target(owner: HWND, rule: &mut Rule) -> Option<()> {
    let i = choose(
        owner,
        [
            "应用程序（.exe）…",
            "文件夹…",
            "网站…",
            "圆环快捷面板",
            "桌面抽屉",
            "Dock 设置",
            "手动输入应用程序路径…",
        ],
    )?;
    let kind = match i {
        0 | 6 => Kind::Application,
        1 => Kind::Folder,
        2 => Kind::Website,
        3 => Kind::RingLauncher,
        4 => Kind::DesktopDrawer,
        _ => Kind::DockSettings,
    };
    let target = match i {
        0 | 1 => pick(owner, i == 1, false)?,
        2 => input(
            owner,
            "网站地址（http 或 https）",
            if rule.kind == Kind::Website {
                &rule.target
            } else {
                "https://"
            },
        )?,
        6 => input(
            owner,
            "输入应用程序完整路径或 exe 名",
            if rule.kind == Kind::Application {
                &rule.target
            } else {
                ""
            },
        )?,
        _ => kind.label().into(),
    };
    if rule.target != target {
        rule.arguments.clear()
    }
    rule.kind = kind;
    rule.target = target;
    Some(())
}
fn edit_rule(owner: HWND, prefs: &mut Settings, index: Option<usize>) -> bool {
    let mut rule = if let Some(i) = index {
        prefs.rules[i].clone()
    } else {
        let Some(points) = pick_shape(owner) else {
            return false;
        };
        let mut r = Rule {
            points,
            ..Default::default()
        };
        if pick_target(owner, &mut r).is_none() {
            return false;
        }
        let Some(name) = input(owner, "手势名称", r.kind.label()) else {
            return false;
        };
        r.name = name;
        r
    };
    loop {
        let mut labels = vec![
            format!("名称　{}", rule.name),
            format!("轨迹　{}…", shape_name(&rule.points)),
            format!("目标　{}　{}", rule.kind.label(), rule.target),
            if rule.enabled {
                "停用这条手势".to_string()
            } else {
                "启用这条手势".to_string()
            },
            "保存".into(),
            "取消".into(),
        ];
        if rule.kind == Kind::Application {
            labels.extend([
                format!("启动参数　{}…", rule.arguments),
                "清空启动参数".into(),
            ])
        }
        let delete = labels.len();
        if index.is_some() {
            labels.push("删除手势…".into())
        }
        match choose(owner, labels.iter().map(String::as_str)) {
            Some(0) => {
                if let Some(name) = input(owner, "手势名称", &rule.name) {
                    rule.name = name
                }
            }
            Some(1) => {
                if let Some(points) = pick_shape(owner) {
                    rule.points = points
                }
            }
            Some(2) => {
                pick_target(owner, &mut rule);
            }
            Some(3) => rule.enabled = !rule.enabled,
            Some(4) => {
                if let Err(message) = rule.validate_fields() {
                    warn(message);
                    continue;
                }
                if index.is_none() && prefs.rules.len() >= 200 {
                    warn("最多保存 200 条手势，请先删除不需要的规则。");
                    continue;
                }
                if rule.enabled && config::target(&rule).is_none() {
                    warn("操作目标无效。请选择可用的 exe、文件夹或 http/https 地址。");
                    continue;
                }
                let Some(shape) = Shape::new(&rule.points) else {
                    warn("轨迹无效，请重新绘制。");
                    continue;
                };
                if rule.enabled {
                    if let Some(conflict) = prefs.rules.iter().find(|r| {
                        r.id != rule.id
                            && r.enabled
                            && Shape::new(&r.points).is_some_and(|s| shape.similar(&s) >= 0.91)
                    }) {
                        warn(&format!(
                            "该手势与「{}」过于相似，请修改轨迹或停用冲突的手势。",
                            conflict.name
                        ));
                        continue;
                    }
                }
                if let Some(i) = index {
                    prefs.rules[i] = rule
                } else {
                    prefs.rules.push(rule)
                }
                return true;
            }
            Some(i) if i == delete => {
                if let Some(i) =
                    index.filter(|_| confirm(owner, &format!("删除手势「{}」？", rule.name)))
                {
                    prefs.rules.remove(i);
                    return true;
                }
            }
            Some(6) => {
                if let Some(args) = input(owner, "应用程序启动参数", &rule.arguments) {
                    rule.arguments = args
                }
            }
            Some(7) => rule.arguments.clear(),
            _ => return false,
        }
    }
}

unsafe extern "system" fn record_proc(h: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if msg == WM_CLOSE {
        let _ = PostMessageW(Some(h), WM_APP + 2, WPARAM(0), LPARAM(0));
        return LRESULT(0);
    }
    DefWindowProcW(h, msg, w, l)
}
fn record(owner: HWND) -> Option<Vec<Point>> {
    let p = cursor();
    let (work, scale) = hook::display(p)?;
    let (w, h) = (440, 330);
    let (x, y) = place(
        work,
        p,
        (w as f64 * scale) as i32,
        (h as f64 * scale) as i32,
    );
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None).ok()?.0);
        let class = w!("QingDeskRustGesturePad");
        RegisterClassW(&WNDCLASSW {
            hInstance: instance,
            lpszClassName: class,
            lpfnWndProc: Some(record_proc),
            hCursor: LoadCursorW(None, IDC_CROSS).ok()?,
            ..Default::default()
        });
        let hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TOPMOST,
            class,
            w!("清桌 · 绘制手势"),
            WS_POPUP,
            0,
            0,
            1,
            1,
            Some(owner),
            None,
            Some(instance),
            None,
        )
        .ok()?;
        let draw = |points: &[Point]| -> Result<(), String> {
            let c = Canvas::new(w, h, scale as f32)?;
            c.rect(0, 0, w, h, 20, 0xff192334);
            c.text(
                10,
                6,
                w - 20,
                38,
                "按住左键画一笔，松开完成 · Esc 取消",
                15,
                0xfff1f5ff,
            );
            c.rect(16, 50, w - 32, h - 66, 14, 0xff26354b);
            for iy in 0..11 {
                for ix in 0..17 {
                    c.rect(28 + 24 * ix, 62 + 24 * iy, 2, 2, 1, 0x505994af)
                }
            }
            draw_path(&c, points, 0, 0, 4);
            c.show(hwnd, x, y)
        };
        let mut result = None;
        if draw(&[]).is_ok() {
            let _ = ShowWindow(hwnd, SW_SHOW);
            let _ = SetForegroundWindow(hwnd);
            let mut points: Vec<Point> = vec![];
            let mut m = MSG::default();
            loop {
                let ret = GetMessageW(&mut m, None, 0, 0).0;
                if ret <= 0 {
                    if ret == 0 {
                        PostQuitMessage(m.wParam.0 as i32)
                    }
                    break;
                }
                if m.message == WM_KEYDOWN && m.wParam.0 == 27 {
                    break;
                }
                if m.hwnd == hwnd {
                    let p = Point {
                        x: m.lParam.0 as i16 as f64 / scale,
                        y: (m.lParam.0 >> 16) as i16 as f64 / scale,
                    };
                    match m.message {
                        msg if msg == WM_APP + 2 || msg == WM_RBUTTONDOWN => break,
                        WM_LBUTTONDOWN => {
                            points.clear();
                            points.push(p);
                            SetCapture(hwnd);
                        }
                        WM_MOUSEMOVE | WM_LBUTTONUP if !points.is_empty() => {
                            if points.len() < 10000
                                && points.last().is_some_and(|v| v.dist(p) >= 2.)
                            {
                                points.push(p);
                                let _ = draw(&points);
                            }
                            if m.message == WM_LBUTTONUP {
                                if Shape::new(&points).is_some_and(|s| s.length >= 20.) {
                                    result = Some(points)
                                } else {
                                    warn("轨迹太短，请重新画一笔。")
                                }
                                break;
                            }
                        }
                        _ => {}
                    }
                } else if m.message == WM_LBUTTONDOWN {
                    break;
                }
                if !points.is_empty() && GetCapture() != hwnd {
                    break;
                }
                let _ = TranslateMessage(&m);
                DispatchMessageW(&m);
            }
        }
        if GetCapture() == hwnd {
            let _ = ReleaseCapture();
        }
        let _ = DestroyWindow(hwnd);
        result
    }
}
