//! The optional Windows media session is isolated from both UI and AI polling.
use super::clean;
use std::{
    sync::{
        mpsc::{Receiver, RecvTimeoutError, SyncSender},
        Arc,
    },
    thread,
    time::{Duration, Instant},
};
use windows::{
    core::{Error, Result, HRESULT},
    Media::Control::{
        GlobalSystemMediaTransportControlsSession as Session,
        GlobalSystemMediaTransportControlsSessionManager as Manager,
        GlobalSystemMediaTransportControlsSessionMediaProperties as Media,
        GlobalSystemMediaTransportControlsSessionPlaybackInfo as PlaybackInfo,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus as Status,
    },
    Storage::Streams::DataReader,
    Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED},
};

#[derive(Clone, Default, PartialEq, Eq)]
pub(super) struct Playback {
    pub label: Option<String>,
    pub cover: Option<Arc<[u8]>>,
    pub controls: [bool; 3],
}

fn is_qq(id: &str) -> bool {
    let name = id.rsplit(['\\', '/']).next().unwrap_or_default();
    let known = |s: &str| {
        ["QQMusic.exe", "QQMusic", "Tencent.QQMusic"]
            .iter()
            .any(|app| s.eq_ignore_ascii_case(app))
    };
    if known(name) {
        return true;
    }
    // Packaged apps report PackageName_PublisherId!ApplicationId. Match
    // complete components so a helper or another player's session cannot win.
    let Some((family, app)) = id.split_once('!') else {
        return false;
    };
    let Some((package, publisher)) = family.rsplit_once('_') else {
        return false;
    };
    (known(package) || package.eq_ignore_ascii_case("TencentMusic.QQMusic"))
        && !publisher.is_empty()
        && publisher.bytes().all(|c| c.is_ascii_alphanumeric())
        && (app.eq_ignore_ascii_case("App") || known(app))
}

// WinRT calls return different IAsyncOperation<T> types. Do not wait forever for a suspended player.
macro_rules! wait {
    ($op:expr,$ms:expr) => {{
        let op = $op?;
        let deadline = Instant::now() + Duration::from_millis($ms);
        while op.Status()?.0 == 0 {
            if Instant::now() >= deadline {
                let _ = op.Cancel();
                return Err(Error::from_hresult(HRESULT(0x800705B4_u32 as i32)));
            }
            thread::sleep(Duration::from_millis(15));
        }
        op.GetResults()?
    }};
}

fn thumbnail(media: &Media) -> Result<Option<Arc<[u8]>>> {
    let stream = wait!(media.Thumbnail()?.OpenReadAsync(), 700);
    let size = stream.Size()?;
    if !(1..=4 * 1024 * 1024).contains(&size) {
        return Ok(None);
    }
    let reader = DataReader::CreateDataReader(&stream.GetInputStreamAt(0)?)?;
    if wait!(reader.LoadAsync(size as u32), 700) as u64 != size {
        return Ok(None);
    }
    let mut bytes = vec![0u8; size as usize];
    reader.ReadBytes(&mut bytes)?;
    Ok(Some(bytes.into()))
}

fn preferred<T>(candidates: impl Iterator<Item = Option<(T, Status)>>) -> Option<(T, Status)> {
    let mut paused = None;
    for (session, status) in candidates.flatten() {
        if status == Status::Playing {
            return Some((session, status));
        }
        if status != Status::Closed && paused.is_none() {
            paused = Some((session, status));
        }
    }
    paused
}

fn pick(manager: &Manager) -> Result<Option<(Session, PlaybackInfo, Status)>> {
    let sessions = manager.GetSessions()?;
    // A session can disappear between enumeration and GetPlaybackInfo. A
    // failed session should not force the entire manager into retry backoff.
    let candidates = (0..sessions.Size()?).map(|index| {
        let session = sessions.GetAt(index).ok()?;
        let id = session.SourceAppUserModelId().ok()?;
        if !is_qq(&id.to_string_lossy()) {
            return None;
        }
        let info = session.GetPlaybackInfo().ok()?;
        let status = info.PlaybackStatus().ok()?;
        Some(((session, info), status))
    });
    Ok(preferred(candidates).map(|((session, info), state)| (session, info, state)))
}

fn refresh(manager: &mut Option<Manager>, command: Option<i32>) -> Result<Playback> {
    if manager.is_none() {
        *manager = Some(wait!(Manager::RequestAsync(), 3000));
    }
    let Some((session, info, status)) = pick(manager.as_ref().unwrap())? else {
        return Ok(Playback::default());
    };
    let playing = status == Status::Playing;
    let c = info.Controls()?;
    let previous = c.IsPreviousEnabled()?;
    let next = c.IsNextEnabled()?;
    let toggle = c.IsPlayPauseToggleEnabled()?;
    let toggle_available = toggle
        || if playing {
            c.IsPauseEnabled()?
        } else {
            c.IsPlayEnabled()?
        };
    let mut failed = false;
    if let Some(cmd) = command {
        let op = match cmd {
            -1 if previous => Some(session.TrySkipPreviousAsync()),
            1 if next => Some(session.TrySkipNextAsync()),
            0 if toggle => Some(session.TryTogglePlayPauseAsync()),
            0 if toggle_available && playing => Some(session.TryPauseAsync()),
            0 if toggle_available => Some(session.TryPlayAsync()),
            _ => None,
        };
        failed = match op {
            Some(op) => !wait!(op, 3000),
            None => true,
        };
    }
    let media = wait!(session.TryGetMediaPropertiesAsync(), 3000);
    let mut track = clean(&media.Title()?.to_string_lossy());
    if track.is_empty() {
        return Ok(Playback::default());
    }
    let mut artist = media.Artist()?.to_string_lossy();
    if artist.trim().is_empty() {
        artist = media.AlbumArtist()?.to_string_lossy();
    }
    if !artist.trim().is_empty() {
        track.push_str(" · ");
        track.push_str(&clean(&artist));
    }
    // SMTC may publish the artwork after the title or replace it in place.
    let cover = thumbnail(&media).ok().flatten();
    let now_playing = if command.is_some() {
        session
            .GetPlaybackInfo()
            .and_then(|i| i.PlaybackStatus())
            .map_or(playing, |s| s == Status::Playing)
    } else {
        playing
    };
    let state = if failed {
        "QQ 音乐暂时无法控制"
    } else if now_playing {
        "QQ 音乐"
    } else {
        "已暂停"
    };
    Ok(Playback {
        label: Some(format!("{state} · {track}")),
        cover,
        controls: [previous, toggle_available, next],
    })
}

fn next_poll(command: Option<i32>, seconds: u64) -> Duration {
    // Commands acknowledge dispatch before the player updates its SMTC metadata.
    if command.is_some() {
        Duration::from_millis(300)
    } else {
        Duration::from_secs(seconds)
    }
}

pub(super) fn worker(commands: Receiver<Option<i32>>, updates: SyncSender<Playback>) {
    if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
        return;
    }
    {
        let mut manager = None;
        let mut last = Playback::default();
        let mut command = None;
        let mut retrying = false;
        loop {
            let delay = match refresh(&mut manager, command) {
                Ok(current) => {
                    retrying = false;
                    let delay = if current.label.is_some() { 3 } else { 15 };
                    if current != last {
                        if updates.send(current.clone()).is_err() {
                            break;
                        }
                        // Keep sharing the UI's Arc when the artwork is unchanged.
                        last = current;
                    }
                    delay
                }
                Err(_) => {
                    manager = None;
                    if retrying {
                        if last.label.take().is_some() {
                            last = Playback::default();
                            if updates.send(last.clone()).is_err() {
                                break;
                            }
                        }
                        15
                    } else {
                        retrying = true;
                        2
                    }
                }
            };
            command = match commands.recv_timeout(next_poll(command, delay)) {
                Ok(Some(cmd)) => Some(cmd),
                Ok(None) => {
                    // Reacquire the session manager after resume, without sending playback commands.
                    manager = None;
                    None
                }
                Err(RecvTimeoutError::Timeout) => None,
                Err(RecvTimeoutError::Disconnected) => break,
            };
        }
    }
    unsafe {
        RoUninitialize();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn never_control_unrelated_players() {
        for ok in [
            r"C:\Music\QQMusic.exe",
            "qqmusic",
            "TENCENT.QQMUSIC",
            "Tencent.QQMusic_a1b2c3d4e5f6g!App",
            "QQMusic_A1B2C3D4E5F6G!QQMusic",
            "TencentMusic.QQMusic_a1b2c3d4e5f6g!APP",
        ] {
            assert!(is_qq(ok));
        }
        for bad in [
            "other.QQMusic",
            "QQMusicHelper.exe",
            "chrome.exe",
            "",
            "Other.QQMusic_a1b2c3d4e5f6g!App",
            "QQMusicHelper_a1b2c3d4e5f6g!App",
            "QQMusic_!App",
            "Tencent.QQMusic_a1b2c3d4e5f6g!Helper",
            "Tencent.QQMusic_a1b2c3d4e5f6g!App!other",
        ] {
            assert!(!is_qq(bad));
        }
    }

    #[test]
    fn skips_unreadable_sessions_and_prefers_active_music() {
        let sessions = [
            None,
            Some((1, Status::Closed)),
            Some((2, Status::Paused)),
            None,
            Some((3, Status::Playing)),
        ];
        assert_eq!(preferred(sessions.into_iter()).unwrap().0, 3);
        assert_eq!(preferred(sessions[..4].iter().copied()).unwrap().0, 2);
        assert!(preferred(sessions[..2].iter().copied()).is_none());
    }

    #[test]
    fn new_cover_bytes_trigger_update_and_commands_get_one_early_poll() {
        let sample = |bytes: &[u8]| Playback {
            label: Some("QQ 音乐 · 同名歌曲".into()),
            cover: Some(Arc::from(bytes)),
            ..Default::default()
        };
        assert!(sample(&[1, 2]) == sample(&[1, 2]));
        assert!(sample(&[1, 2]) != sample(&[1, 3]));
        for cmd in -1..=1 {
            assert_eq!(next_poll(Some(cmd), 3), Duration::from_millis(300))
        }
        assert_eq!(next_poll(None, 3), Duration::from_secs(3));
        assert_eq!(next_poll(None, 15), Duration::from_secs(15));
    }
}
