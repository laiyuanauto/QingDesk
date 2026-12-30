use windows::{
    core::{w, PCWSTR},
    Win32::{
        Foundation::{ERROR_FILE_NOT_FOUND, ERROR_SUCCESS},
        System::Registry::*,
    },
};

const RUN: PCWSTR = w!(r"Software\Microsoft\Windows\CurrentVersion\Run");
const KEY: PCWSTR = w!("QingDesk");

fn exe() -> Result<String, String> {
    std::env::current_exe()
        .map_err(|e| e.to_string())?
        .into_os_string()
        .into_string()
        .map_err(|_| "启动路径含无效字符".into())
}

fn current() -> Result<Option<String>, String> {
    let mut data = [0u16; 1024];
    let mut bytes = size_of_val(&data) as u32;
    let ret = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            RUN,
            KEY,
            RRF_RT_REG_SZ,
            None,
            Some(data.as_mut_ptr().cast()),
            Some(&mut bytes),
        )
    };
    match ret {
        ERROR_FILE_NOT_FOUND => Ok(None),
        ERROR_SUCCESS => {
            let value =
                String::from_utf16(&data[..bytes as usize / 2]).map_err(|_| "启动项格式异常")?;
            Ok(Some(value.trim_end_matches('\0').to_string()))
        }
        _ => Err(format!("无法读取开机启动项（{}）", ret.0)),
    }
}

fn matches_exe(command: &str, path: &str) -> bool {
    let cmd = command.trim();
    !path.is_empty()
        && (cmd.eq_ignore_ascii_case(path) || cmd.eq_ignore_ascii_case(&format!("\"{path}\"")))
}

pub(super) fn enabled() -> bool {
    matches!((current(), exe()), (Ok(Some(cmd)), Ok(path)) if matches_exe(&cmd, &path))
}

pub(super) fn set(enable: bool) -> Result<(), String> {
    let path = exe()?;
    let status = if enable {
        let command: Vec<u16> = format!("\"{path}\"").encode_utf16().chain([0]).collect();
        if command.len() > 260 {
            return Err("开机启动路径过长，请将清桌移至较短的目录。".into());
        }
        unsafe {
            RegSetKeyValueW(
                HKEY_CURRENT_USER,
                RUN,
                KEY,
                REG_SZ.0,
                Some(command.as_ptr().cast()),
                size_of_val(command.as_slice()) as u32,
            )
        }
    } else {
        // A portable copy must not unregister a different installation.
        if !current()?.is_some_and(|cmd| matches_exe(&cmd, &path)) {
            return Ok(());
        }
        unsafe { RegDeleteKeyValueW(HKEY_CURRENT_USER, RUN, KEY) }
    };
    if status == ERROR_SUCCESS || (!enable && status == ERROR_FILE_NOT_FOUND) {
        Ok(())
    } else {
        Err(format!("无法更新开机启动项（{}）", status.0))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_exact_paths_count_as_startup() {
        let path = r"C:\Program Files\清桌\QingDesk.exe";
        assert!(matches_exe(&format!(" \"{path}\" "), path));
        assert!(matches_exe(&path.to_ascii_lowercase(), path));
        assert!(!matches_exe(&format!("\"{path}\" --taskbar-guard"), path));
        assert!(!matches_exe(r"C:\Other\QingDesk.exe", path));
        assert!(!matches_exe("", ""));
    }
}
