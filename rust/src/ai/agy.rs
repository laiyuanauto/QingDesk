use serde_json::Value;
use std::{
    io::{Error, ErrorKind, Read},
    os::windows::{io::AsRawHandle, process::CommandExt},
    process::{Command, Stdio},
    ptr::null_mut,
    time::{Duration, Instant},
};
use windows::Win32::{
    Foundation::HANDLE, System::Threading::CREATE_NO_WINDOW, UI::Shell::FOLDERID_LocalAppData,
};

#[link(name = "kernel32")]
extern "system" {
    fn PeekNamedPipe(
        pipe: HANDLE,
        buffer: *mut std::ffi::c_void,
        capacity: u32,
        read: *mut u32,
        available: *mut u32,
        left: *mut u32,
    ) -> i32;
}

pub(super) fn query() -> Option<Value> {
    let bin = crate::apps::folder(FOLDERID_LocalAppData)?.join(r"agy\bin");
    let exe = bin.join("agy.exe");
    if !super::quota::trusted_home(&bin, None) || !exe.symlink_metadata().ok()?.is_file() {
        return None;
    }
    run(
        Command::new(exe).current_dir(bin).args(["usage", "--json"]),
        Duration::from_secs(25),
        256 * 1024,
    )
}

fn run(command: &mut Command, timeout: Duration, limit: usize) -> Option<Value> {
    let mut child = command
        .creation_flags(CREATE_NO_WINDOW.0)
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .stdout(Stdio::piped())
        .spawn()
        .ok()?;
    let started = Instant::now();
    let mut bytes = Vec::new();
    while started.elapsed() < timeout {
        let Ok(status) = child.try_wait() else { break };
        let Some(pipe) = child.stdout.as_mut() else {
            break;
        };
        // Read only bytes already buffered. A descendant may keep stdout open after agy exits.
        let mut available = 0;
        let ok = unsafe {
            PeekNamedPipe(
                HANDLE(pipe.as_raw_handle()),
                null_mut(),
                0,
                null_mut(),
                &mut available,
                null_mut(),
            )
        };
        if ok == 0 && Error::last_os_error().kind() != ErrorKind::BrokenPipe {
            break;
        }
        let size = available as usize;
        let offset = bytes.len();
        if size > limit - offset {
            break;
        }
        if size > 0 {
            bytes.resize(offset + size, 0);
            if pipe.read_exact(&mut bytes[offset..]).is_err() {
                break;
            }
        }
        if let Some(status) = status {
            return if status.success() {
                serde_json::from_slice(&bytes).ok()
            } else {
                None
            };
        }
        if size == 0 {
            std::thread::sleep(Duration::from_millis(100));
        }
    }
    if child.kill().is_ok() {
        let _ = child.wait();
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn usage_accepts_only_bounded_output_from_a_successful_child() {
        let exe = std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap())
            .join(r"System32\cmd.exe");
        let probe = |args: &str, timeout, limit| {
            run(
                Command::new(&exe).args(["/d", "/q", "/c"]).raw_arg(args),
                timeout,
                limit,
            )
        };
        let timeout = Duration::from_secs(5);
        assert_eq!(
            probe("echo [42]", timeout, 32),
            Some(serde_json::json!([42]))
        );
        assert!(probe("echo [42]", timeout, 2).is_none());
        assert!(probe("echo [42]&exit /b 1", timeout, 32).is_none());
        assert!(probe("echo invalid", timeout, 32).is_none());
        assert!(probe("echo [42]", Duration::ZERO, 32).is_none());
    }
}
