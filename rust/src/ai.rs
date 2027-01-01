//! Local AI activity, account usage and optional Windows QQ Music integration.
mod activity;
mod agy;
mod chats;
mod music;
mod quota;
mod sqlite;

use activity::Notifications;
use chrono::{DateTime, Datelike, Local, NaiveDateTime, Utc};
use std::{
    path::PathBuf,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc::{sync_channel, Receiver, RecvTimeoutError, SyncSender},
        Arc,
    },
    thread,
    time::Duration,
};
use windows::{
    core::{HSTRING, PCWSTR, PWSTR},
    Win32::UI::Shell::{
        AssocQueryStringW, ASSOCF_IS_PROTOCOL, ASSOCSTR_EXECUTABLE, ASSOCSTR_PROGID,
    },
};

#[derive(Clone, Default, PartialEq, Eq)]
pub struct Chat {
    pub title: String,
    pub detail: String,
    pub id: String,
    folder: Option<PathBuf>,
}

#[derive(Clone, Default, PartialEq, Eq)]
pub struct Update {
    pub conversations: [Vec<Chat>; 3],
    pub available: [bool; 3],
    pub weekly: Vec<String>,
    pub details: Vec<String>,
    pub running: usize,
    pub finished: Vec<String>,
    pub music: Option<String>,
}

pub struct Monitor {
    data: Receiver<(Update, Vec<String>)>,
    island: Arc<AtomicBool>,
    refresh: SyncSender<()>,
    commands: SyncSender<Option<i32>>,
    tracks: Receiver<music::Playback>,
    playback: music::Playback,
    recent: Vec<String>,
    last: Update,
}

impl Monitor {
    pub fn new() -> Self {
        let (send, data) = sync_channel(1);
        let (refresh, requests) = sync_channel(1);
        let (commands, control) = sync_channel(1);
        let (music, tracks) = sync_channel(1);
        let island = Arc::new(AtomicBool::new(false));
        let enabled = island.clone();
        let _ = thread::Builder::new()
            .name("qingdesk-ai".into())
            .spawn(move || worker(send, requests, enabled));
        let _ = thread::Builder::new()
            .name("qingdesk-music".into())
            .spawn(move || music::worker(control, music));
        Self {
            data,
            island,
            refresh,
            commands,
            tracks,
            playback: Default::default(),
            recent: vec![],
            last: Default::default(),
        }
    }
    pub fn refresh(&self) {
        // A pending request already covers repeated clicks. Never block the UI.
        let _ = self.refresh.try_send(());
        let _ = self.commands.try_send(None);
    }
    pub fn poll(&mut self, show_island: bool) -> Option<Update> {
        self.island.store(show_island, Ordering::Relaxed);
        let mut changed = false;
        if let Ok((update, recent)) = self.data.try_recv() {
            self.last = update;
            self.recent = recent;
            changed = true;
        }
        if let Ok(track) = self.tracks.try_recv() {
            self.playback = track;
            changed = true;
        }
        if !changed {
            return None;
        }
        self.last.music.clone_from(&self.playback.label);
        let update = self.last.clone();
        self.last.finished.clear();
        Some(update)
    }
    pub fn recent(&self) -> &[String] {
        &self.recent
    }
    pub fn cover(&self) -> Option<&[u8]> {
        self.playback.cover.as_deref()
    }
    pub fn music_command(&self, command: i32) -> bool {
        (-1..=1).contains(&command)
            && self.playback.controls[(command + 1) as usize]
            && self.commands.try_send(Some(command)).is_ok()
    }
}

fn clean(text: &str) -> String {
    text.split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .chars()
        .filter(|c| {
            !c.is_control() && !matches!(*c,'\u{202A}'..='\u{202E}'|'\u{2066}'..='\u{2069}')
        })
        .take(120)
        .collect()
}

fn iso_ms(s: &str) -> i64 {
    DateTime::parse_from_rfc3339(s)
        .map(|v| v.timestamp_millis())
        .or_else(|_| {
            NaiveDateTime::parse_from_str(s, "%Y-%m-%d %H:%M:%S%.f")
                .or_else(|_| NaiveDateTime::parse_from_str(s, "%Y-%m-%dT%H:%M:%S%.f"))
                .map(|v| v.and_utc().timestamp_millis())
        })
        .unwrap_or_default()
}

fn local(ms: i64) -> Option<DateTime<Local>> {
    DateTime::<Utc>::from_timestamp_millis(ms).map(|v| v.with_timezone(&Local))
}

fn clock(at: i64) -> String {
    local(at)
        .map(|v| v.format("%H:%M").to_string())
        .unwrap_or_default()
}

fn relative(at: i64, now: i64) -> String {
    if at <= 0 {
        return String::new();
    }
    let (Some(time), Some(current)) = (local(at), local(now)) else {
        return String::new();
    };
    let diff = now - at;
    if diff < 60_000 {
        "刚刚".into()
    } else if diff < 3_600_000 {
        format!("{}分钟前", diff / 60_000)
    } else if time.date_naive() == current.date_naive() {
        format!("{}小时前", diff / 3_600_000)
    } else if current.date_naive().pred_opt() == Some(time.date_naive()) {
        format!("昨天 {}", clock(at))
    } else if time.year() == current.year() {
        time.format("%-m/%-d").to_string()
    } else {
        time.format("%Y/%-m/%-d").to_string()
    }
}

fn folder(var: &str) -> Option<PathBuf> {
    chats::local_path(&std::env::var(var).ok()?)
}

const CLIENTS: [&str; 3] = ["orca", "codex", "antigravity"];

fn protocol(scheme: &str) -> bool {
    let scheme = HSTRING::from(scheme);
    let mut buffer = [0u16; 4096];
    for kind in [ASSOCSTR_EXECUTABLE, ASSOCSTR_PROGID] {
        let mut n = buffer.len() as u32;
        let result = unsafe {
            AssocQueryStringW(
                ASSOCF_IS_PROTOCOL,
                kind,
                &scheme,
                PCWSTR::null(),
                Some(PWSTR(buffer.as_mut_ptr())),
                &mut n,
            )
        };
        if result.0 != 0 || n <= 1 || n as usize > buffer.len() {
            continue;
        }
        let value = String::from_utf16_lossy(&buffer[..n as usize - 1]);
        if kind == ASSOCSTR_PROGID {
            return value
                .get(..4)
                .is_some_and(|s| s.eq_ignore_ascii_case("AppX"));
        }
        if chats::local_path(&value).is_some_and(|p| p.is_file()) {
            return true;
        }
    }
    false
}

fn executable(scheme: &str) -> Option<PathBuf> {
    [
        folder("LOCALAPPDATA").map(|p| p.join("Programs")),
        folder("ProgramFiles"),
    ]
    .into_iter()
    .flatten()
    .map(|p| p.join(scheme).join(format!("{scheme}.exe")))
    .find(|p| p.is_file())
}

pub fn open(client: usize, chat: &Chat) -> bool {
    let Some(scheme) = CLIENTS.get(client) else {
        return false;
    };
    // Never pass a database string to the shell as an executable or arbitrary URI.
    if protocol(scheme) {
        let uri = if client == 1 && valid_id(&chat.id) {
            format!("codex://threads/{}", chat.id)
        } else {
            format!("{scheme}://")
        };
        if crate::shell::launch(&uri) {
            return true;
        }
    }
    executable(scheme)
        .and_then(|p| p.to_str().map(crate::shell::launch))
        .unwrap_or(false)
}

fn valid_id(id: &str) -> bool {
    id.len() == 36
        && id.bytes().enumerate().all(|(i, b)| {
            if matches!(i, 8 | 13 | 18 | 23) {
                b == b'-'
            } else {
                b.is_ascii_hexdigit()
            }
        })
}

pub fn open_folder(chat: &Chat) -> bool {
    chat.folder
        .as_ref()
        .filter(|p| p.is_dir())
        .and_then(|p| p.to_str())
        .is_some_and(crate::shell::launch)
}

fn worker(
    send: SyncSender<(Update, Vec<String>)>,
    requests: Receiver<()>,
    island: Arc<AtomicBool>,
) {
    let profile = folder("USERPROFILE");
    let orca = folder("APPDATA").map(|p| p.join("orca"));
    let configured = match std::env::var_os("CODEX_HOME") {
        Some(_) => folder("CODEX_HOME"),
        None => profile.as_ref().map(|p| p.join(".codex")),
    };
    let paths = [
        orca.as_ref().map(|p| p.join("agent-session-domain.db")),
        configured.as_ref().map(|p| p.join("state_5.sqlite")),
        profile
            .as_ref()
            .map(|p| p.join(".gemini/antigravity/conversation_summaries.db")),
    ];
    let mut orca_cache = chats::Cache::default();
    let mut codex_cache = chats::Cache::default();
    let mut ag_cache = chats::Cache::default();
    let mut quota_cache = quota::Cache::default();
    let mut gemini = quota::Gemini::default();
    let mut notifications = Notifications::default();
    let mut quota = Vec::new();
    let mut next_quota = 0;
    let mut next_detection = 0;
    let mut installed = [false; 3];
    let mut force = false;
    loop {
        let now = Utc::now().timestamp_millis();
        if force || now >= next_detection {
            installed = CLIENTS.map(|scheme| executable(scheme).is_some() || protocol(scheme));
            next_detection = now + 60_000;
        }
        let codex = configured
            .as_deref()
            .filter(|p| quota::trusted_home(p, profile.as_deref()));
        let state = paths[1]
            .as_deref()
            .filter(|p| codex.is_some() && quota::database(p));
        let available = std::array::from_fn(|i| {
            installed[i]
                || if i == 1 {
                    state.is_some()
                } else {
                    paths[i].as_ref().is_some_and(|p| p.is_file())
                }
        });
        let (orca_items, orca_turns) = paths[0]
            .as_ref()
            .map(|path| orca_cache.orca(path, now, force))
            .unwrap_or_default();
        let (codex_items, native) = state
            .map(|path| codex_cache.codex(path, now, force))
            .unwrap_or_default();
        let (ag_items, standalone) = paths[2]
            .as_deref()
            .map(|path| ag_cache.antigravity(path, now, force))
            .unwrap_or_default();
        let turns = activity::merge(native, orca_turns, standalone, now);
        let running = activity::running_keys(&turns);
        let conversations = [orca_items, codex_items, ag_items].map(|items| {
            items
                .into_iter()
                .map(|item| item.into_chat(now, &running))
                .collect()
        });
        let finished = notifications.observe(&turns, now);
        if force || now >= next_quota || !finished.is_empty() {
            quota = quota_cache.read(orca.as_deref(), codex, now, force);
            next_quota = now + 20_000;
        }
        let live = gemini.poll(island.load(Ordering::Relaxed), force, now);
        let (weekly, details) = quota::display(&quota, live, now);
        let recent = turns
            .iter()
            .take(3)
            .map(|t| {
                format!(
                    "{} · {} · {}  {}",
                    clock(t.at),
                    t.source,
                    t.status.label(),
                    t.title
                )
            })
            .collect();
        let update = Update {
            conversations,
            available,
            weekly,
            details,
            running: running.len(),
            finished,
            music: None,
        };
        if send.send((update, recent)).is_err() {
            return;
        }
        force = match requests.recv_timeout(Duration::from_secs(3)) {
            Ok(()) => true,
            Err(RecvTimeoutError::Timeout) => false,
            Err(RecvTimeoutError::Disconnected) => return,
        };
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ids_and_time_fields_are_validated() {
        assert!(valid_id("11111111-2222-4333-8444-555555555555"));
        assert!(!valid_id("file://example"));
        assert_eq!(
            iso_ms("2030-01-01T00:00:00Z"),
            iso_ms("2030-01-01T08:00:00+08:00")
        );
        assert_eq!(relative(300_000, 420_000), "2分钟前");
    }

    #[test]
    fn manual_refresh_coalesces_and_music_does_not_replay_a_completed_task() {
        let (send, data) = sync_channel(1);
        let (refresh, requests) = sync_channel(1);
        let (commands, control) = sync_channel(1);
        let (music, tracks) = sync_channel(1);
        let mut monitor = Monitor {
            data,
            island: Arc::default(),
            refresh,
            commands,
            tracks,
            playback: Default::default(),
            recent: vec![],
            last: Default::default(),
        };
        monitor.refresh();
        monitor.refresh();
        assert_eq!(requests.try_iter().count(), 1);
        assert_eq!(control.try_recv(), Ok(None));
        assert!(monitor.poll(false).is_none());
        assert!(!monitor.island.load(Ordering::Relaxed));
        send.send((
            Update {
                finished: vec!["done".into()],
                ..Default::default()
            },
            vec![],
        ))
        .unwrap();
        assert_eq!(monitor.poll(true).unwrap().finished.len(), 1);
        assert!(monitor.island.load(Ordering::Relaxed));
        music.send(music::Playback::default()).unwrap();
        assert!(monitor.poll(true).unwrap().finished.is_empty());
        assert!(!monitor.music_command(0));
    }
}
