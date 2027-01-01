use super::{
    activity::{Status, Turn, DAY},
    clean, iso_ms, relative,
    sqlite::Db,
    Chat,
};
use serde_json::Value;
use std::{
    collections::HashSet,
    fs,
    io::Read,
    path::{Path, PathBuf},
    time::SystemTime,
};

#[derive(Clone)]
pub(super) struct Item {
    // Orca's launch ID differs from the shared provider conversation key.
    id: String,
    key: String,
    title: String,
    at: i64,
    detail: String,
    folder: Option<PathBuf>,
}

impl Item {
    fn new(id: String, key: String, title: String, at: i64, folder: &str) -> Self {
        let path = normalize(folder);
        let name = path
            .trim_end_matches('\\')
            .rsplit('\\')
            .next()
            .unwrap_or_default();
        let detail = if super::valid_id(name) {
            String::new()
        } else {
            clean(name)
        };
        Self {
            id,
            key,
            title: clean(&title),
            at,
            detail,
            folder: local_path(&path),
        }
    }
    pub(super) fn into_chat(self, now: i64, running: &HashSet<&str>) -> Chat {
        let time = relative(self.at, now);
        let status = if running.contains(self.key.as_str()) {
            "运行中"
        } else {
            ""
        };
        let detail = [self.detail.as_str(), status, time.as_str()]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" · ");
        Chat {
            id: self.id,
            title: self.title,
            detail,
            folder: self.folder,
        }
    }
}

pub(super) fn normalize(path: &str) -> String {
    let raw = path.trim();
    raw.strip_prefix(r"\\?\").unwrap_or(raw).replace('/', r"\")
}

pub(super) fn local_path(raw: &str) -> Option<PathBuf> {
    let bytes = raw.as_bytes();
    (bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && &bytes[1..3] == br":\"
        && !raw.contains('\0'))
    .then(|| PathBuf::from(raw))
}

fn workspace(uris: &str) -> String {
    let Ok(Value::Array(values)) = serde_json::from_str(uris) else {
        return String::new();
    };
    let Some(raw) = values.first().and_then(Value::as_str) else {
        return String::new();
    };
    let s = raw.strip_prefix("file:///").unwrap_or(raw);
    let mut input = s.as_bytes();
    let mut bytes = Vec::with_capacity(s.len());
    while !input.is_empty() {
        if input.starts_with(b"%") && input.len() >= 3 {
            if let (Some(a), Some(b)) = (
                (input[1] as char).to_digit(16),
                (input[2] as char).to_digit(16),
            ) {
                bytes.push((16 * a + b) as u8);
                input = &input[3..];
                continue;
            }
        }
        bytes.push(input[0]);
        input = &input[1..];
    }
    String::from_utf8(bytes).unwrap_or_default()
}

type Rows = (Vec<Item>, Vec<Turn>);
const RECHECK_MS: i64 = 30_000;

#[derive(PartialEq)]
struct Revision {
    main: (SystemTime, u64),
    wal: Option<(SystemTime, u64)>,
    header: [u8; 48],
}

// On Windows an open database's size and mtime may not change at commit.
// Check SQLite's change counter, or the WAL index header when WAL is active.
fn revision(path: &Path) -> Option<Revision> {
    let sibling = |suffix: &str| {
        let mut name = path.as_os_str().to_owned();
        name.push(suffix);
        PathBuf::from(name)
    };
    let db = fs::metadata(path).ok()?;
    let wal = match fs::metadata(sibling("-wal")) {
        Ok(m) if m.len() > 0 => Some((m.modified().ok()?, m.len())),
        Ok(_) => None,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        Err(_) => return None,
    };
    let mut header = [0; 48];
    let mut file = if wal.is_some() {
        fs::File::open(sibling("-shm"))
    } else {
        fs::File::open(path)
    }
    .ok()?;
    file.read_exact(&mut header).ok()?;
    Some(Revision {
        main: (db.modified().ok()?, db.len()),
        wal,
        header,
    })
}

#[derive(Default)]
pub(super) struct Cache {
    versions: Option<(Revision, Option<Revision>)>,
    read_at: i64,
    rows: Rows,
}

impl Cache {
    fn update(
        &mut self,
        path: &Path,
        history: Option<&Path>,
        now: i64,
        force: bool,
        load: impl FnOnce() -> Option<Rows>,
    ) {
        let versions = || {
            Some((
                revision(path)?,
                match history {
                    Some(p) => Some(revision(p)?),
                    None => None,
                },
            ))
        };
        let before = versions();
        let age = now.saturating_sub(self.read_at);
        if !force && before.is_some() && before == self.versions && (0..RECHECK_MS).contains(&age) {
            return;
        }
        self.versions = None;
        if let Some(rows) = load() {
            // A commit during a query must trigger another read on the next poll.
            if before.is_some() && before == versions() {
                self.versions = before;
            }
            self.rows = rows;
            self.read_at = now;
        } else if !(0..60_000).contains(&age) {
            self.rows = Rows::default();
        }
    }

    pub(super) fn orca(&mut self, path: &Path, now: i64, force: bool) -> Rows {
        self.update(path, None, now, force, || {
            Some(orca_rows(&Db::open(path)?, now)?.into_iter().unzip())
        });
        let items = self
            .rows
            .0
            .iter()
            .filter(|i| i.at <= now)
            .take(5)
            .cloned()
            .collect();
        let turns = self
            .rows
            .1
            .iter()
            .filter(|t| (now - DAY..=now).contains(&t.at))
            .cloned()
            .collect();
        (items, turns)
    }

    pub(super) fn codex(&mut self, state: &Path, now: i64, force: bool) -> Rows {
        let history = state.with_file_name("thread_history_1.sqlite");
        let history = super::quota::database(&history).then_some(history.as_path());
        let mut partial = None;
        self.update(state, history, now, force, || {
            let db = Db::open(state)?;
            let attached = history.is_some_and(|h| db.attach_history(h).is_some());
            let (cards, turns) = codex_rows(&db, attached, now)?;
            // A locked or incompatible history must not hide the thread list.
            // Keep the previous activity briefly and retry on the next poll.
            if history.is_some() && turns.is_none() {
                partial = Some(cards);
                return None;
            }
            Some((cards, turns.unwrap_or_default()))
        });
        if let Some(cards) = partial {
            self.rows.0 = cards;
        }
        self.rows.clone()
    }

    pub(super) fn antigravity(&mut self, path: &Path, now: i64, force: bool) -> Rows {
        self.update(path, None, now, force, || antigravity(&Db::open(path)?));
        self.rows.clone()
    }
}

fn millis(expr: &str) -> String {
    format!("(CASE WHEN ({expr}) < 100000000000 THEN ({expr})*1000 ELSE ({expr}) END)")
}

fn orca_rows(db: &Db, now: i64) -> Option<Vec<(Item, Turn)>> {
    let until = now + RECHECK_MS;
    let stamp = millis("CAST(json_extract(record_json,'$.lastTurn.at') AS INTEGER)");
    let query = format!(
        r#"
        SELECT json_extract(record_json,'$.provider') AS provider,
               coalesce(nullif(json_extract(record_json,'$.providerHandleChain[#-1].handle.nativeId'), ''),session_id),
               substr(coalesce(nullif(json_extract(record_json,'$.conversationName'),''),json_extract(record_json,'$.providerConversationTitle.title'),''),1,120),
               json_extract(record_json,'$.lastTurn.state'),json_extract(record_json,'$.lastTurn.outcome'),
               {stamp} AS stamp,
               json_extract(record_json,'$.providerHandleChain[#-1].handle.threadId'), session_id,
               json_extract(record_json,'$.location.workspaceId')
        FROM agent_session_records
        WHERE json_valid(record_json) AND stamp BETWEEN 1 AND {until}
        AND provider IN ('antigravity','codex') ORDER BY stamp DESC LIMIT 64"#
    );
    db.query(&query, |r| {
        let status = match (r.text(3).as_str(), r.text(4).as_str()) {
            ("open", _) => Status::Running,
            ("settled", "success") => Status::Completed,
            ("settled", "failure") => Status::Failed,
            ("settled", "interruption" | "cancellation") => Status::Interrupted,
            _ => return None,
        };
        let codex = r.text(0) == "codex";
        let source = if codex {
            "Orca · Codex"
        } else {
            "Orca · 反重力"
        };
        let mut key = r.text(6);
        if !codex || key.is_empty() {
            key = r.text(1);
        }
        let id = r.text(7);
        if key.is_empty() || id.is_empty() {
            return None;
        }
        let key = if codex {
            format!("c:{key}")
        } else {
            format!("a:{key}")
        };
        let at = r.number(5);
        let mut item = Item::new(
            id,
            key.clone(),
            r.text(2),
            at,
            r.text(8).split("::").nth(1).unwrap_or_default(),
        );
        item.detail = if codex { "Codex" } else { "反重力" }.into();
        if item.title.is_empty() {
            item.title = format!("{source} 任务");
        }
        let turn = Turn {
            key,
            id: None,
            source,
            title: item.title.clone(),
            status,
            at,
        };
        Some((item, turn))
    })
}

fn antigravity(db: &Db) -> Option<Rows> {
    let sql = r#"SELECT conversation_id,substr(title,1,120),workspace_uris,last_modified_time,status,not_fully_idle
        FROM conversation_summaries
        WHERE coalesce(parent_conversation_id,'')='' AND coalesce(killed,0)=0
        AND coalesce(source,'') <> 'CORTEX_TRAJECTORY_SOURCE_CLI'"#;
    let rows = db.query(
        &format!("{sql} AND trim(coalesce(title,''))<>'' ORDER BY last_modified_time DESC LIMIT 5"),
        |r| {
            let id = r.text(0);
            let key = format!("a:{id}");
            Some(Item::new(
                id,
                key,
                r.text(1),
                iso_ms(&r.text(3)),
                &workspace(&r.text(2)),
            ))
        },
    )?;
    let activity=format!("{sql} ORDER BY CASE WHEN not_fully_idle=1 OR status='CASCADE_RUN_STATUS_RUNNING' THEN 0 ELSE 1 END,last_modified_time DESC LIMIT 32");
    let turns = db.query(&activity, |r| {
        let status = if running(&r.text(4), &r.text(5)) {
            Status::Running
        } else if r.text(4).eq_ignore_ascii_case("CASCADE_RUN_STATUS_IDLE") {
            Status::Idle
        } else {
            return None;
        };
        let mut title = clean(&r.text(1));
        if title.is_empty() {
            title = "反重力任务".into();
        }
        Some(Turn {
            key: format!("a:{}", r.text(0)),
            id: None,
            source: "反重力",
            title,
            status,
            at: iso_ms(&r.text(3)),
        })
    })?;
    Some((rows, turns))
}
fn running(status: &str, not_idle: &str) -> bool {
    status.eq_ignore_ascii_case("CASCADE_RUN_STATUS_RUNNING")
        || not_idle == "1"
        || not_idle.eq_ignore_ascii_case("true")
}

fn codex_rows(db: &Db, has_history: bool, now: i64) -> Option<(Vec<Item>, Option<Vec<Turn>>)> {
    let cols: HashSet<_> = db
        .query("PRAGMA table_info(threads)", |r| {
            Some(r.text(1).to_ascii_lowercase())
        })?
        .into_iter()
        .collect();
    if !cols.contains("id") || !cols.contains("updated_at") {
        return Default::default();
    }
    let mut titles = vec![];
    for col in ["name", "title", "first_user_message", "preview"] {
        if cols.contains(col) {
            titles.push(format!("nullif(trim(s.{col}), '')"));
        }
    }
    let title = if titles.is_empty() {
        "''".into()
    } else {
        format!("coalesce({},'')", titles.join(","))
    };
    let mut conditions = String::from("1=1");
    for (name, clause) in [
        ("archived", "coalesce(s.archived,0)=0"),
        ("source", "coalesce(s.source,'') NOT LIKE '{\"subagent\":%'"),
        ("agent_path", "s.agent_path IS NULL"),
        (
            "attached_thread_parent_id",
            "s.attached_thread_parent_id IS NULL",
        ),
    ] {
        if cols.contains(name) {
            conditions.push_str(" AND ");
            conditions.push_str(clause);
        }
    }
    let cwd = if cols.contains("cwd") { "s.cwd" } else { "''" };
    let mut ts = millis(if cols.contains("recency_at") {
        "coalesce(s.recency_at,s.updated_at)"
    } else {
        "s.updated_at"
    });
    if cols.contains("recency_at_ms") {
        // Wrapping the indexed column in coalesce forces a full sort on modern databases.
        let missing = db.query(
            "SELECT 1 FROM threads WHERE recency_at_ms IS NULL LIMIT 1",
            |_| Some(()),
        )?;
        ts = if missing.is_empty() {
            "s.recency_at_ms".into()
        } else {
            format!("coalesce(s.recency_at_ms,{ts})")
        };
    }
    let query = format!(
        "SELECT s.id,substr({title},1,120),{cwd},{ts} FROM threads s
        WHERE {conditions} AND {title}<>'' ORDER BY {ts} DESC LIMIT 5"
    );
    let rows = db.query(&query, |r| {
        let id = r.text(0);
        let key = format!("c:{id}");
        Some(Item::new(id, key, r.text(1), r.number(3), &r.text(2)))
    })?;
    if !has_history {
        return Some((rows, None));
    }
    let since = now - DAY;
    // activity::merge filters out future timestamps on each poll, including cache hits.
    let until = now + RECHECK_MS;
    let seconds = since / 1000;
    let event_time =
        millis("CASE t.status WHEN 'inProgress' THEN t.started_at ELSE t.completed_at END");
    let query = format!(
        r#"
        SELECT t.turn_id, substr({title},1,120),t.status,
            {event_time} AS event_time,t.thread_id
        FROM main.threads AS s CROSS JOIN history.thread_turns AS t
        WHERE (s.updated_at BETWEEN {seconds} AND 99999999999 OR s.updated_at >= {since}) AND {conditions}
          AND t.thread_id=s.id AND t.turn_id<>''
          AND (t.root_turn_id IS NULL OR t.root_turn_id=t.turn_id)
          AND event_time BETWEEN {since} AND {until}
          AND (t.status IN ('completed','failed','interrupted')
               OR (t.status='inProgress' AND t.completed_at IS NULL AND
                   t.rollout_ordinal=(SELECT max(n.rollout_ordinal) FROM history.thread_turns n
                       WHERE n.thread_id=s.id AND n.turn_id<>'' AND (n.root_turn_id IS NULL OR n.root_turn_id=n.turn_id))))
        ORDER BY event_time DESC,t.rollout_ordinal DESC LIMIT 512"#
    );
    let turns = db.query(&query, |r| {
        let status = match r.text(2).as_str() {
            "inProgress" => Status::Running,
            "completed" => Status::Completed,
            "failed" => Status::Failed,
            "interrupted" => Status::Interrupted,
            _ => return None,
        };
        let thread = r.text(4);
        let mut title = clean(&r.text(1));
        if title.is_empty() {
            title = "Codex".into();
        }
        Some(Turn {
            key: format!("c:{thread}"),
            id: Some(r.text(0)),
            source: "Codex",
            title,
            status,
            at: r.number(3),
        })
    });
    Some((rows, turns))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ai::{activity, sqlite::fixture};

    #[test]
    fn cached_queries_follow_both_files_and_wal_commits() {
        let dir = std::env::temp_dir().join(format!("qingdesk-ai-changes-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let state = dir.join("state");
        let history = dir.join("history");
        let shm = dir.join("history-shm");
        for p in [&state, &history, &dir.join("history-wal"), &shm] {
            fs::write(p, [0; 96]).unwrap();
        }
        let mut cache = Cache::default();
        let both = Some(history.as_path());
        let load = || Some(Rows::default());
        cache.update(&state, both, 10_000, false, load);
        cache.update(&state, both, 13_000, false, || panic!("unchanged"));
        fs::write(&shm, [1; 96]).unwrap();
        cache.update(&state, both, 16_000, false, load);
        assert_eq!(cache.read_at, 16_000);
        cache.update(&state, both, 19_000, true, load);
        assert_eq!(cache.read_at, 19_000);
        cache.update(&state, both, 19_000 + RECHECK_MS, false, load);
        assert_eq!(cache.read_at, 49_000);
        fs::write(&state, [1; 96]).unwrap();
        cache.update(&state, both, 52_000, false, || {
            fs::write(&shm, [2; 96]).unwrap();
            load()
        });
        assert_eq!(cache.read_at, 52_000);
        assert!(cache.versions.is_none(), "commit while reading");
        cache.update(&state, both, 55_000, false, load);
        assert_eq!(cache.read_at, 55_000);
        cache.update(&state, None, 58_000, false, load);
        assert_eq!(cache.read_at, 58_000);
        cache.update(&state, None, 61_000, true, || None);
        cache.update(&state, None, 64_000, false, load);
        assert_eq!(cache.read_at, 64_000);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn orca_keeps_recent_cache_on_failed_read_then_expires_it() {
        let mut orca = Cache {
            read_at: 10_000,
            ..Default::default()
        };
        orca.rows.1.push(Turn {
            key: "c:demo".into(),
            id: None,
            source: "Orca",
            title: "Demo".into(),
            status: Status::Running,
            at: 9_000,
        });
        let missing = Path::new("");
        assert_eq!(orca.orca(missing, 11_000, true).1.len(), 1);
        assert_eq!(orca.orca(missing, 25_000, false).1.len(), 1);
        assert!(orca.orca(missing, 75_000, false).1.is_empty());
    }
    #[test]
    fn orca_reads_local_session_titles_and_matches_native_ids() {
        let db = fixture(&[
            "CREATE TABLE agent_session_records(session_id,record_json)",
            r#"INSERT INTO agent_session_records VALUES
                ('one','{"provider":"codex","conversationName":"Demo","providerHandleChain":[{"handle":{"threadId":"thread1"}}],"lastTurn":{"at":1999999999999,"state":"open"}}'),
                ('two','{"provider":"antigravity","providerHandleChain":[{"handle":{"nativeId":"ag1"}}],"lastTurn":{"at":1999999999998,"state":"settled","outcome":"failure"}}'),
                ('bad','broken')"#,
        ]);
        let rows = orca_rows(&db, 2_000_000_000_000).unwrap();
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].0.id, "one");
        assert_eq!(rows[0].1.key, "c:thread1");
        assert_eq!(rows[0].1.status, Status::Running);
        assert_eq!(rows[1].1.key, "a:ag1");
        assert_eq!(rows[1].1.status, Status::Failed);
    }

    #[test]
    fn merged_completion_clears_both_cards_and_keeps_each_launch_id() {
        let now = 2_000_000_000_000;
        let db = fixture(&[
            "CREATE TABLE threads(id,title,updated_at)",
            "INSERT INTO threads VALUES('thread','Demo',1999999990)",
            "ATTACH DATABASE ':memory:' AS history",
            "CREATE TABLE history.thread_turns(thread_id,turn_id,status,started_at,completed_at,rollout_ordinal,root_turn_id)",
            "INSERT INTO history.thread_turns VALUES('thread','run','inProgress',1999999990,NULL,1,NULL)",
            "CREATE TABLE agent_session_records(session_id,record_json)",
            r#"INSERT INTO agent_session_records VALUES('session',
                '{"provider":"codex","providerHandleChain":[{"handle":{"threadId":"thread"}}],
                "lastTurn":{"at":1999999995000,"state":"settled","outcome":"success"}}')"#,
        ]);
        let (mut cards, native) = codex_rows(&db, true, now).unwrap();
        let native = native.unwrap();
        let (orca, end) = orca_rows(&db, now).unwrap().pop().unwrap();
        let mut notifications = activity::Notifications::default();
        assert!(notifications.observe(&native, now - 8_000).is_empty());
        let turns = activity::merge(native, vec![end], vec![], now);
        let active = activity::running_keys(&turns);
        assert!(active.is_empty());
        assert_eq!(notifications.observe(&turns, now).len(), 1);
        for (item, id) in [(cards.pop().unwrap(), "thread"), (orca, "session")] {
            let chat = item.into_chat(now, &active);
            assert_eq!(chat.id, id);
            assert!(!chat.detail.contains("运行中"));
        }
    }

    #[test]
    fn codex_adapts_columns_and_skips_archived_nested_and_superseded_runs() {
        let db=fixture(&[
            "CREATE TABLE threads(id,title,cwd,updated_at,source,archived)",
            r#"INSERT INTO threads VALUES
            ('p','Main','D:\Demo',2000000000,'cli',0),
            ('s','Agent','',2000000000,'{"subagent":{}}',0),
            ('a','Old','',2000000000,'cli',1)"#,
            "ATTACH DATABASE ':memory:' AS history",
            "CREATE TABLE history.thread_turns(thread_id,turn_id,status,started_at,completed_at,rollout_ordinal,root_turn_id)",
            "INSERT INTO history.thread_turns VALUES
            ('p','old','inProgress',1999999000,NULL,1,NULL),
            ('p','done','completed',1999999500,1999999998,2,'done'),
            ('p','active','inProgress',1999999999567,NULL,3,NULL),
            ('p','nested','inProgress',1999999999,NULL,4,'active'),
            ('s','sub','inProgress',1999999999,NULL,5,NULL)",
        ]);
        let (items, turns) = codex_rows(&db, true, 2_000_000_000_000).unwrap();
        let turns = turns.unwrap();
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].title, "Main");
        assert!(items[0]
            .clone()
            .into_chat(2_000_000_000_000, &activity::running_keys(&turns))
            .detail
            .contains("运行中"));
        assert_eq!(turns.len(), 2);
        assert_eq!(turns[0].id.as_deref(), Some("active"));
        assert_eq!(turns[0].at, 1_999_999_999_567);
        assert_eq!(turns[1].at, 1_999_999_998_000);
        assert_eq!(turns[1].status, Status::Completed);
        let (items, turns) = codex_rows(&db, false, 2_000_000_000_000).unwrap();
        assert_eq!(items.len(), 1);
        assert!(turns.is_none());
    }

    #[test]
    fn codex_prefers_indexed_milliseconds_and_preserves_partial_migrations() {
        let now = 2_000_000_003_000;
        for (extra, expected_ids, first_time) in [
            (
                "INSERT INTO threads VALUES('old','Old',1999999999,NULL,1999999999000)",
                ["b", "a", "old"],
                2_000_000_000_002,
            ),
            (
                "INSERT INTO threads VALUES('new','New',2000000002,NULL,NULL)",
                ["new", "b", "a"],
                2_000_000_002_000,
            ),
        ] {
            let db = fixture(&[
                "CREATE TABLE threads(id,title,updated_at,recency_at,recency_at_ms)",
                "CREATE INDEX recent ON threads(recency_at_ms DESC)",
                "INSERT INTO threads VALUES
                 ('a','A',2000000000,2000000000,2000000000001),
                 ('b','B',2000000000,2000000000,2000000000002)",
                extra,
            ]);
            let (items, _) = codex_rows(&db, false, now).unwrap();
            let ids: Vec<_> = items.iter().map(|i| i.id.as_str()).collect();
            assert_eq!(ids, expected_ids);
            assert_eq!(items[0].at, first_time);
        }
    }

    #[test]
    fn unreadable_history_preserves_cards_and_current_time_labels() {
        let db = fixture(&[
            "CREATE TABLE threads(id,title,updated_at)",
            "INSERT INTO threads VALUES('thread','Demo',2000000000)",
            "ATTACH DATABASE ':memory:' AS history",
        ]);
        let now = 2_000_000_000_000;
        let (cards, turns) = codex_rows(&db, true, now).unwrap();
        assert!(turns.is_none());
        assert_eq!(cards[0].title, "Demo");
        let detail = |ms| cards[0].clone().into_chat(ms, &HashSet::new()).detail;
        assert_ne!(detail(now + 50_000), detail(now + 70_000));
    }

    #[test]
    fn standalone_antigravity_keeps_untitled_activity_but_hides_it_from_chat_list() {
        let db=fixture(&[
            "CREATE TABLE conversation_summaries(conversation_id,title,workspace_uris,last_modified_time,status,not_fully_idle,parent_conversation_id,killed,source)",
            r#"INSERT INTO conversation_summaries VALUES
                ('a','Demo','["file:///D:/project"]','2030-01-01T00:00:01Z','CASCADE_RUN_STATUS_IDLE',0,NULL,0,NULL),
                ('b','','[]','2030-01-01T00:00:03Z','',1,NULL,0,NULL),
                ('c','Child','[]','2030-01-01T00:00:05Z','',1,'b',0,NULL)"#,
        ]);
        let (items, turns) = antigravity(&db).unwrap();
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].detail, "project");
        assert_eq!(turns.len(), 2);
        assert_eq!(turns[0].status, Status::Running);
        assert_eq!(turns[1].status, Status::Idle);
    }
    #[test]
    fn workspace_uses_leaf_and_rejects_remote_or_relative_folders() {
        let uri = workspace(r#"["file:///D%3A/a/%E7%A4%BA%E4%BE%8B"]"#);
        let item = Item::new(
            "id".into(),
            "a:id".into(),
            "  两行\n测试\t ".into(),
            0,
            &uri,
        );
        assert_eq!(item.detail, "示例");
        assert_eq!(item.folder.unwrap(), PathBuf::from(r"D:\a\示例"));
        assert_eq!(item.title, "两行 测试");
        assert!(local_path(r"\\server\share").is_none());
        assert!(local_path(r"C:relative").is_none());
    }
}
