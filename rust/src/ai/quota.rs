use super::{activity::DAY, chats::normalize, iso_ms, local, sqlite::Db};
use chrono::{Days, Utc};
use serde_json::Value;
use std::{
    cmp::Reverse,
    collections::{HashMap, HashSet},
    fs::{self, File},
    io::{Read, Seek, SeekFrom},
    os::windows::fs::MetadataExt,
    path::{Component, Path, PathBuf},
};

const WEEK: i64 = 10_080;
const FIVE_HOURS: i64 = 300;
const TAIL: u64 = 64 * 1024;
const MAX_TAIL: u64 = 1024 * 1024;

#[derive(Clone, Debug)]
pub(super) struct Quota {
    provider: &'static str,
    minutes: i64,
    used: f64,
    at: i64,
    reset: i64,
}
impl Quota {
    fn valid(&self, now: i64) -> bool {
        matches!(self.minutes, WEEK | FIVE_HOURS)
            && (0.0..=100.0).contains(&self.used)
            && (now - 7 * DAY..=now + 60_000).contains(&self.at)
            && self.reset > self.at
            && self.reset <= self.at + 8 * DAY
    }
    fn current(&self, now: i64) -> bool {
        self.at <= now + 60_000
            && now - self.at < (self.minutes * 60_000).min(DAY)
            && self.reset > now
    }
}

fn orca_rows(data: &Value, now: i64) -> Vec<Quota> {
    let Some(series) = data["series"].as_object() else {
        return vec![];
    };
    series
        .iter()
        .filter_map(|(key, row)| {
            let parts: Vec<_> = key.split('|').collect();
            let provider = match parts.as_slice() {
                ["local", "codex", "default", "weekly" | "5h" | "primary" | "secondary"] => "Codex",
                ["local", "antigravity", "default", "gemini-weekly" | "gemini-5h"] => "Gemini",
                ["local", "antigravity", "default", "3p-weekly" | "3p-5h"] => "第三方",
                _ => return None,
            };
            let point = row["points"].as_array()?.last()?;
            let q = Quota {
                provider,
                minutes: row["windowMinutes"].as_i64()?,
                used: point[1].as_f64()?,
                at: point[0].as_i64()?.checked_mul(1000)?,
                reset: point[2].as_i64()?.checked_mul(1000)?,
            };
            q.valid(now).then_some(q)
        })
        .collect()
}

fn native_event(line: &[u8], now: i64, latest: &mut i64, rows: &mut Vec<Quota>) -> bool {
    if !std::str::from_utf8(line).is_ok_and(|s| s.contains("\"token_count\"")) {
        return false;
    }
    let Ok(event) = serde_json::from_slice::<Value>(line) else {
        return false;
    };
    let payload = &event["payload"];
    let limits = &payload["rate_limits"];
    if event["type"] != "event_msg"
        || payload["type"] != "token_count"
        || limits["limit_id"] != "codex"
    {
        return false;
    }
    let at = iso_ms(event["timestamp"].as_str().unwrap_or_default());
    if at <= now - DAY || at > now + 60_000 {
        return false;
    }
    // Always replace both windows together. The active account may have changed.
    let mut candidate = Vec::<Quota>::new();
    for key in ["primary", "secondary"] {
        let window = &limits[key];
        let (Some(minutes), Some(used), Some(reset)) = (
            window["window_minutes"].as_i64(),
            window["used_percent"].as_f64(),
            window["resets_at"]
                .as_i64()
                .and_then(|v| v.checked_mul(1000)),
        ) else {
            continue;
        };
        let q = Quota {
            provider: "Codex",
            minutes,
            used,
            at,
            reset,
        };
        if q.valid(now) && q.current(now) && !candidate.iter().any(|other| other.minutes == minutes)
        {
            candidate.push(q);
        }
    }
    if candidate.is_empty() {
        return false;
    }
    if at > *latest {
        *latest = at;
        *rows = candidate;
    }
    true
}

fn regular(p: &Path) -> bool {
    fs::symlink_metadata(p).is_ok_and(|m| m.file_attributes() & 0x400 == 0)
}

fn within(root: &Path, path: &Path) -> Option<PathBuf> {
    let mut rest = path.components();
    for part in root.components() {
        if !part
            .as_os_str()
            .eq_ignore_ascii_case(rest.next()?.as_os_str())
        {
            return None;
        }
    }
    // Rebuild from the trusted spelling of the root, even on case-sensitive NTFS directories.
    let mut full = root.to_path_buf();
    if !regular(&full) {
        return None;
    }
    for part in rest {
        let Component::Normal(name) = part else {
            return None;
        };
        let name = name.to_str()?;
        if name.contains([':', '\0']) || name.ends_with(['.', ' ']) {
            return None;
        }
        full.push(name);
        if !regular(&full) {
            return None;
        }
    }
    Some(full)
}

// A user-selected local CODEX_HOME is authoritative. Only accept a junction at
// its final component if the target is a regular directory inside this profile.
pub(super) fn trusted_home(home: &Path, profile: Option<&Path>) -> bool {
    let check = |p: &Path| {
        crate::shell::local(p)
            && p.ancestors()
                .last()
                .is_some_and(|drive| within(drive, p).is_some())
    };
    let Some(parent) = home.parent().filter(|p| check(p)) else {
        return false;
    };
    if within(parent, home).is_some() {
        return home.is_dir();
    }
    let Some(profile) = profile.filter(|p| check(p)) else {
        return false;
    };
    let Ok(link) = fs::read_link(home) else {
        return false;
    };
    let Some(target) = link.to_str().map(normalize) else {
        return false;
    };
    let target = Path::new(&target);
    crate::shell::local(target) && within(profile, target).is_some_and(|p| p.is_dir())
}

pub(super) fn database(path: &Path) -> bool {
    regular(path)
        && ["-wal", "-shm", "-journal"].iter().all(|suffix| {
            let mut name = path.as_os_str().to_owned();
            name.push(suffix);
            match fs::symlink_metadata(name) {
                Ok(m) => m.file_attributes() & 0x400 == 0,
                Err(e) => e.kind() == std::io::ErrorKind::NotFound,
            }
        })
}

fn jsonl(path: &Path) -> bool {
    path.extension()
        .is_some_and(|ext| ext.eq_ignore_ascii_case("jsonl"))
}

fn rollouts(home: &Path, now: i64) -> HashSet<PathBuf> {
    let root = home.join("sessions");
    let mut files = HashSet::new();
    if !regular(&root) {
        return files;
    }
    let state = home.join("state_5.sqlite");
    if let Some(db) = database(&state).then(|| Db::open(&state)).flatten() {
        if let Some(index) = db.query(
            "SELECT rollout_path FROM threads ORDER BY updated_at DESC LIMIT 8",
            |r| within(&root, Path::new(&normalize(&r.text(0)))),
        ) {
            files.extend(index);
        }
    }
    // Resumed threads may live under older dates. Fresh CLI threads may not be indexed yet.
    let Some(stamp) = local(now) else {
        return files;
    };
    let mut days = HashSet::new();
    for date in [stamp.date_naive(), stamp.with_timezone(&Utc).date_naive()] {
        days.insert(date);
        if let Some(yesterday) = date.checked_sub_days(Days::new(1)) {
            days.insert(yesterday);
        }
    }
    for day in days {
        let dir = root.join(day.format("%Y/%m/%d").to_string());
        if within(&root, &dir).is_none() {
            continue;
        }
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        let mut newest = vec![];
        for e in entries.flatten() {
            if !jsonl(&e.path()) {
                continue;
            }
            let Ok(meta) = e.metadata() else {
                continue;
            };
            if !meta.is_file() || meta.file_attributes() & 0x400 != 0 {
                continue;
            }
            let Ok(modified) = meta.modified() else {
                continue;
            };
            newest.push((Reverse(modified), e.path()));
            newest.sort_unstable_by_key(|item| item.0);
            newest.truncate(4);
        }
        files.extend(newest.into_iter().map(|(_, p)| p));
    }
    files
}

struct Snapshot {
    stamp: (u64, u64),
    read_at: i64,
    rows: Vec<Quota>,
}

#[derive(Default)]
pub(super) struct Cache(HashMap<PathBuf, Snapshot>);

impl Cache {
    fn native(&mut self, home: &Path, now: i64) -> Vec<Quota> {
        let root = home.join("sessions");
        let mut rows = Vec::new();
        let mut latest = now - DAY;
        let mut tail = Vec::new();
        let mut previous = std::mem::take(&mut self.0);
        for path in rollouts(home, now) {
            // Never follow database paths outside the local session tree, including junctions.
            if !jsonl(&path) || within(&root, &path).is_none() {
                continue;
            }
            let Ok(mut file) = File::open(&path) else {
                continue;
            };
            let Ok(meta) = file.metadata() else {
                continue;
            };
            let stamp = (meta.len(), meta.last_write_time());
            let cached = previous.remove(&path).filter(|s| {
                s.stamp == stamp
                    && (0..60_000).contains(&(now - s.read_at))
                    && s.rows.iter().all(|q| q.current(now))
            });
            // Keep only parsed limits, including negative lookups for unchanged logs.
            let sample = if let Some(sample) = cached {
                sample
            } else {
                let Some(rows) = scan(&mut file, meta.len(), &mut tail, now) else {
                    continue;
                };
                Snapshot {
                    stamp,
                    read_at: now,
                    rows,
                }
            };
            if let Some(q) = sample.rows.first().filter(|q| q.at > latest) {
                latest = q.at;
                rows.clone_from(&sample.rows);
            }
            self.0.insert(path, sample);
        }
        rows
    }
}

fn scan(
    file: &mut (impl Read + Seek),
    len: u64,
    tail: &mut Vec<u8>,
    now: i64,
) -> Option<Vec<Quota>> {
    let mut latest = now - DAY;
    let mut rows = vec![];
    let mut size = TAIL;
    loop {
        let offset = len.saturating_sub(size);
        tail.resize((len - offset) as usize, 0);
        if file.seek(SeekFrom::Start(offset)).is_err() || file.read_exact(tail).is_err() {
            return None;
        }
        // Skip the leading fragment of a line when the scan starts mid-file.
        let lines = if offset == 0 {
            &tail[..]
        } else {
            tail.iter()
                .position(|&b| b == b'\n')
                .map_or(&[][..], |pos| &tail[pos + 1..])
        };
        if lines
            .rsplit(|&b| b == b'\n')
            .any(|line| native_event(line, now, &mut latest, &mut rows))
            || offset == 0
            || size >= MAX_TAIL
        {
            return Some(rows);
        }
        size *= 4;
    }
}

fn merge(mut rows: Vec<Quota>, native: Vec<Quota>, now: i64) -> Vec<Quota> {
    let latest = |rows: &[Quota]| {
        rows.iter()
            .filter(|q| q.provider == "Codex" && q.current(now))
            .map(|q| q.at)
            .max()
    };
    if latest(&native) > latest(&rows) {
        rows.retain(|q| q.provider != "Codex");
        rows.extend(native);
    }
    rows.sort_by_key(|q| (q.provider, q.minutes, !q.current(now), Reverse(q.at)));
    rows.dedup_by_key(|q| (q.provider, q.minutes));
    rows
}

impl Cache {
    pub(super) fn read(
        &mut self,
        orca: Option<&Path>,
        codex: Option<&Path>,
        now: i64,
        force: bool,
    ) -> Vec<Quota> {
        if force || codex.is_none() {
            self.0.clear();
        }
        const MAX: u64 = 2 * 1024 * 1024;
        let rows = orca
            .and_then(|dir| {
                let f = File::open(dir.join("orca-usage-readings.json")).ok()?;
                if f.metadata().ok()?.len() > MAX {
                    return None;
                }
                let mut bytes = vec![];
                f.take(MAX + 1).read_to_end(&mut bytes).ok()?;
                if bytes.len() as u64 > MAX {
                    return None;
                }
                let data = serde_json::from_slice(&bytes).ok()?;
                Some(orca_rows(&data, now))
            })
            .unwrap_or_default();
        merge(
            rows,
            codex.map(|dir| self.native(dir, now)).unwrap_or_default(),
            now,
        )
    }
}

pub(super) fn display(rows: &[Quota], now: i64) -> (Vec<String>, Vec<String>) {
    let mut weekly = vec![];
    let mut details = vec![];
    for q in rows {
        let label = format!(
            "{} {}",
            q.provider,
            if q.minutes == WEEK { "周" } else { "5h" }
        );
        if !q.current(now) {
            details.push(format!("{label} 待更新"));
            continue;
        }
        let percent = format!("{:.1}", 100.0 - q.used);
        let value = percent.strip_suffix(".0").unwrap_or(&percent);
        let summary = format!("{label} {value}%");
        if q.minutes == WEEK && matches!(q.provider, "Codex" | "Gemini") {
            weekly.push(summary.clone());
        }
        let reset = local(q.reset)
            .map(|d| d.format("%-m/%-d %H:%M").to_string())
            .unwrap_or_default();
        details.push(format!("{summary} · {reset} 重置"));
    }
    (weekly, details)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn only_changed_rollouts_are_rescanned_until_forced_or_expired() {
        let home = std::env::temp_dir().join(format!("qingdesk-usage-{}", std::process::id()));
        fs::create_dir(&home).unwrap();
        let dir = home.join("sessions/2030/01/01");
        fs::create_dir_all(&dir).unwrap();
        let log = dir.join("one.jsonl");
        let empty = dir.join("two.jsonl");
        let now = iso_ms("2030-01-01T00:00:00Z");
        let event = json!({"type":"event_msg","timestamp":"2030-01-01T00:00:00Z","payload":{
            "type":"token_count","rate_limits":{"limit_id":"codex","primary":{
                "window_minutes":10080,"used_percent":25,"resets_at":now/1000+30
            }}
        }});
        fs::write(&log, event.to_string()).unwrap();
        fs::write(&empty, "").unwrap();
        let mut cache = Cache::default();
        let first = cache.read(None, Some(&home), now, false);
        assert_eq!(display(&first, now).0, ["Codex 周 75%"]);
        let second = cache.read(None, Some(&home), now + 10_000, false);
        assert_eq!(display(&second, now + 10_000).0, ["Codex 周 75%"]);
        assert_eq!(cache.0[&log].read_at, now);
        fs::write(&empty, "no sample").unwrap();
        cache.read(None, Some(&home), now + 20_000, false);
        assert_eq!(cache.0[&empty].read_at, now + 20_000);
        assert_eq!(cache.0[&log].read_at, now);
        assert!(cache
            .read(None, Some(&home), now + 30_000, false)
            .is_empty());
        cache.read(None, Some(&home), now + 40_000, true);
        assert_eq!(cache.0[&empty].read_at, now + 40_000);
        fs::remove_file(&log).unwrap();
        cache.read(None, Some(&home), now + 100_000, false);
        assert_eq!(cache.0.len(), 1);
        assert_eq!(cache.0[&empty].read_at, now + 100_000);
        fs::remove_dir_all(home).unwrap();
    }

    #[test]
    fn path_checks_fold_case_without_permitting_other_session_trees() {
        let exe = std::env::current_exe().unwrap();
        let root = exe.parent().unwrap();
        let alternate = PathBuf::from(root.to_str().unwrap().to_ascii_uppercase())
            .join(exe.file_name().unwrap());
        assert_eq!(within(root, &alternate).unwrap(), exe);
        assert!(within(root, &root.join("..")).is_none());
        assert!(within(root, &root.join("file:alt")).is_none());
        assert!(within(root, root.parent().unwrap()).is_none());
        assert!(!trusted_home(Path::new(r"\\host\other"), None));
    }

    #[test]
    fn long_tool_outputs_and_invalid_newer_samples_preserve_latest_valid_snapshot() {
        let now = iso_ms("2030-01-01T00:00:00Z");
        let valid = json!({"type":"event_msg","timestamp":"2029-12-31T23:59:52Z","payload":{"padding":"a".repeat(512),"type":"token_count","rate_limits":{
            "limit_id":"codex","primary":{"window_minutes":10080,"used_percent":25,"resets_at":now/1000+3600}
        }}});
        let mut invalid = valid.clone();
        invalid["timestamp"] = json!("2029-12-31T23:59:58Z");
        invalid["payload"]["rate_limits"]["primary"]["resets_at"] = json!(now / 1000 - 1);
        let bytes = format!("{valid}\n{invalid}\n{}\n", "x".repeat(270_000));
        let mut rows = scan(
            &mut std::io::Cursor::new(bytes.as_bytes()),
            bytes.len() as u64,
            &mut vec![],
            now,
        )
        .unwrap();
        let mut latest = rows[0].at;
        assert_eq!(latest, now - 8_000);
        assert!(!native_event(
            invalid.to_string().as_bytes(),
            now,
            &mut latest,
            &mut rows
        ));
        assert_eq!(display(&rows, now).0, ["Codex 周 75%"]);
    }
    #[test]
    fn compact_only_shows_current_primary_weekly_windows() {
        let now = 1_900_000_000_000;
        let sample = json!({"series":{
            "local|codex|default|weekly":{"windowMinutes":10080,"points":[[1899999999,4,1900020000]]},
            "local|antigravity|default|gemini-5h":{"windowMinutes":300,"points":[[1899999999,8,1900020000]]},
            "local|antigravity|default|gemini-weekly":{"windowMinutes":10080,"points":[[1899999998,8,1899999999]]},
            "local|antigravity|default|3p-weekly":{"windowMinutes":10080,"points":[[1899999999,9,1900020000]]},
            "local|codex|other|weekly":{"windowMinutes":10080,"points":[[1899999999,7,1900020000]]}
        }});
        let rows = merge(orca_rows(&sample, now), vec![], now);
        let (weekly, details) = display(&rows, now);
        assert_eq!(weekly, ["Codex 周 96%"]);
        assert_eq!(details.len(), 4);
        assert!(details.iter().any(|s| s.starts_with("Gemini 5h 92%")));
        assert!(details.iter().any(|s| s == "Gemini 周 待更新"));
    }

    #[test]
    fn native_windows_never_mix_different_accounts_or_expired_snapshots() {
        let now = iso_ms("2030-01-01T00:00:00Z");
        let mut latest = now - DAY;
        let mut rows = vec![];
        for (time, window, used) in [
            ("2029-12-31T23:59:52Z", 300, 8),
            ("2029-12-31T23:59:56Z", 10080, 20),
        ] {
            let v = json!({"type":"event_msg","timestamp":time,"payload":{"type":"token_count","rate_limits":{
                "limit_id":"codex","primary":{"window_minutes":window,"used_percent":used,"resets_at":now/1000+3600}
            }}});
            native_event(v.to_string().as_bytes(), now, &mut latest, &mut rows);
        }
        assert_eq!(rows.len(), 1);
        assert_eq!(display(&rows, now).0, ["Codex 周 80%"]);
        assert!(display(&rows, now + 3_600_000).0.is_empty());
    }
}
