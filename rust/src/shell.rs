use std::{mem::size_of, path::Path};
use windows::{
    core::{HSTRING, PCWSTR},
    Win32::{
        Foundation::SYSTEMTIME,
        Storage::FileSystem::GetDriveTypeW,
        System::{
            Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS},
            SystemInformation::{GetLocalTime, OSVERSIONINFOW},
        },
        UI::{
            Input::KeyboardAndMouse::*,
            Shell::ShellExecuteW,
            WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId, SW_SHOWNORMAL},
        },
    },
};

#[derive(Debug, PartialEq, Eq)]
pub struct Status {
    pub clock: String,
    pub date: String,
    pub language: String,
    pub battery: Option<u8>,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetLocaleInfoW(lcid: u32, field: u32, value: *mut u16, capacity: i32) -> i32;
}

#[link(name = "ntdll")]
extern "system" {
    fn RtlGetVersion(version: *mut OSVERSIONINFOW) -> i32;
}

fn keyboard_language() -> String {
    const LOCALE_SISO639LANGNAME: u32 = 0x59;
    unsafe {
        let thread = GetWindowThreadProcessId(GetForegroundWindow(), None);
        if thread != 0 {
            let language = GetKeyboardLayout(thread).0 as u16;
            if language & 0x3ff == 4 {
                return "中".into();
            }
            let mut name = [0u16; 16];
            let count = GetLocaleInfoW(
                language.into(),
                LOCALE_SISO639LANGNAME,
                name.as_mut_ptr(),
                name.len() as i32,
            );
            if count > 1 {
                return String::from_utf16_lossy(&name[..count as usize - 1]).to_ascii_uppercase();
            }
        }
    }
    "键".into()
}

fn battery_percent(power: SYSTEM_POWER_STATUS) -> Option<u8> {
    // Bit 7 means absent. Unknown status (255) also has this bit.
    (power.BatteryFlag & 0x80 == 0 && power.BatteryLifePercent <= 100)
        .then_some(power.BatteryLifePercent)
}

fn date_text(now: &SYSTEMTIME) -> String {
    let day = ["日", "一", "二", "三", "四", "五", "六"][now.wDayOfWeek as usize];
    format!("{}月{}日 周{}", now.wMonth, now.wDay, day)
}

pub fn status() -> Status {
    let now = unsafe { GetLocalTime() };
    let mut power = SYSTEM_POWER_STATUS::default();
    let battery = unsafe { GetSystemPowerStatus(&mut power) }
        .ok()
        .and_then(|_| battery_percent(power));
    Status {
        clock: format!("{:02}:{:02}", now.wHour, now.wMinute),
        date: date_text(&now),
        language: keyboard_language(),
        battery,
    }
}

fn stroke(key: VIRTUAL_KEY, up: bool) -> INPUT {
    let mut flags = KEYBD_EVENT_FLAGS::default();
    if matches!(key, VK_LWIN | VK_RWIN | VK_VOLUME_UP | VK_VOLUME_DOWN) {
        flags |= KEYEVENTF_EXTENDEDKEY;
    }
    if up {
        flags |= KEYEVENTF_KEYUP;
    }
    INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 {
            ki: KEYBDINPUT {
                wVk: key,
                dwFlags: flags,
                ..Default::default()
            },
        },
    }
}

// Each down has its matching up at the mirrored position in the batch.
fn send_batch(events: &[INPUT], mut write: impl FnMut(&[INPUT]) -> usize) -> bool {
    let sent = write(events);
    if sent == events.len() {
        return true;
    }
    // Never replay the shortcut. Release only keys actually pressed by this batch.
    for release in &events[sent.max(events.len() - sent)..] {
        write(std::slice::from_ref(release));
    }
    false
}

fn send(keys: &[VIRTUAL_KEY]) -> bool {
    if [VK_CONTROL, VK_SHIFT, VK_MENU, VK_LWIN, VK_RWIN]
        .iter()
        .chain(keys)
        .any(|k| unsafe { GetAsyncKeyState(k.0.into()) < 0 })
    {
        return false;
    }
    let events: Vec<_> = keys
        .iter()
        .map(|&k| stroke(k, false))
        .chain(keys.iter().rev().map(|&k| stroke(k, true)))
        .collect();
    send_batch(&events, |part| unsafe {
        SendInput(part, size_of::<INPUT>() as i32) as usize
    })
}

fn calendar_keys(build: u32) -> &'static [VIRTUAL_KEY] {
    if (1..22000).contains(&build) {
        &[VK_LWIN, VK_LMENU, VK_D]
    } else {
        &[VK_LWIN, VK_N]
    }
}

pub fn win_key(vk: u16) -> bool {
    match vk {
        0 => send(&[VK_LWIN]),
        0x4e => {
            let mut version = OSVERSIONINFOW {
                dwOSVersionInfoSize: size_of::<OSVERSIONINFOW>() as u32,
                ..Default::default()
            };
            let _ = unsafe { RtlGetVersion(&mut version) };
            send(calendar_keys(version.dwBuildNumber))
        }
        1..=254 => send(&[VK_LWIN, VIRTUAL_KEY(vk)]),
        _ => false,
    }
}

pub fn volume(up: bool) {
    send(&[if up { VK_VOLUME_UP } else { VK_VOLUME_DOWN }]);
}

// Query only the drive root. A mapped drive still looks like "Z:\..." even when
// the server has gone offline, so probing the target's metadata first can hang.
fn local_drive(path: &Path, drive_type: impl FnOnce(u8) -> u32) -> bool {
    let Some(text) = path.to_str() else {
        return false;
    };
    let [letter, b':', b'\\' | b'/', ..] = text.as_bytes() else {
        return false;
    };
    if !letter.is_ascii_alphabetic() || text.contains('\0') {
        return false;
    }
    // DRIVE_REMOVABLE, DRIVE_FIXED, DRIVE_CDROM, DRIVE_RAMDISK.
    matches!(drive_type(*letter), 2 | 3 | 5 | 6)
}

pub fn local(path: &Path) -> bool {
    local_drive(path, |letter| {
        let root = [letter as u16, b':' as u16, b'\\' as u16, 0];
        unsafe { GetDriveTypeW(PCWSTR(root.as_ptr())) }
    })
}

fn working_directory(path: &Path) -> Option<&Path> {
    if !local(path) {
        return None;
    }
    path.parent()
}

pub fn launch(target: &str) -> bool {
    if target.trim().is_empty() || target.contains('\0') {
        return false;
    }
    let path: Vec<_> = target.encode_utf16().chain([0]).collect();
    let directory = working_directory(Path::new(target)).map(|dir| HSTRING::from(dir.as_os_str()));
    let result = unsafe {
        ShellExecuteW(
            None,
            PCWSTR::null(),
            PCWSTR(path.as_ptr()),
            PCWSTR::null(),
            directory
                .as_ref()
                .map_or(PCWSTR::null(), |s| PCWSTR(s.as_ptr())),
            SW_SHOWNORMAL,
        )
    };
    result.0 as isize > 32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn date_shortcut_is_version_specific_without_sending_keys() {
        assert_eq!(calendar_keys(19045), [VK_LWIN, VK_LMENU, VK_D]);
        assert_eq!(calendar_keys(22000), [VK_LWIN, VK_N]);
        assert_eq!(calendar_keys(26100), [VK_LWIN, VK_N]);
    }

    #[test]
    fn paths_skip_remote_drives_and_preserve_unicode_launch_directory() {
        let mapped = Path::new(r"Z:\工作区\应用.exe");
        assert!(!local_drive(mapped, |drive| {
            assert_eq!(drive, b'Z');
            4
        }));
        assert!(!local_drive(mapped, |_| 1));
        assert!(local_drive(mapped, |_| 3));
        for s in [
            r"\\server\应用.exe",
            r"C:relative.exe",
            "taskmgr.exe",
            "https://example.org",
            "shell:AppsFolder",
        ] {
            assert!(!local_drive(Path::new(s), |_| panic!(
                "unexpected drive query"
            )));
            assert!(working_directory(Path::new(s)).is_none());
        }
        let parent = std::env::current_exe()
            .unwrap()
            .parent()
            .unwrap()
            .join("中文 目录");
        assert_eq!(
            working_directory(&parent.join("应用.exe")),
            Some(parent.as_path())
        );
    }

    #[test]
    fn status_formats_weekdays_and_hides_missing_power() {
        let now = SYSTEMTIME {
            wMonth: 12,
            wDay: 30,
            wDayOfWeek: 3,
            ..Default::default()
        };
        assert_eq!(date_text(&now), "12月30日 周三");
        for (flag, value, want) in [
            (0, 0, Some(0)),
            (8, 76, Some(76)),
            (128, 100, None),
            (255, 50, None),
            (1, 255, None),
        ] {
            assert_eq!(
                battery_percent(SYSTEM_POWER_STATUS {
                    BatteryFlag: flag,
                    BatteryLifePercent: value,
                    ..Default::default()
                }),
                want
            );
        }
    }

    #[test]
    fn partial_shortcuts_only_release_unpaired_keys() {
        let events = [
            stroke(VK_LWIN, false),
            stroke(VK_A, false),
            stroke(VK_A, true),
            stroke(VK_LWIN, true),
        ];
        for (sent, expected) in [
            (0, vec![]),
            (1, vec![VK_LWIN]),
            (2, vec![VK_A, VK_LWIN]),
            (3, vec![VK_LWIN]),
            (4, vec![]),
        ] {
            let mut released = Vec::new();
            let result = send_batch(&events, |batch| {
                if batch.len() == 4 {
                    return sent;
                }
                let key = unsafe { batch[0].Anonymous.ki };
                assert!(key.dwFlags.contains(KEYEVENTF_KEYUP));
                released.push(key.wVk);
                1
            });
            assert_eq!(result, sent == events.len());
            assert_eq!(released, expected);
        }
    }
}
