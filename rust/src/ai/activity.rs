use super::clock;
use std::collections::{HashMap, HashSet};

pub(super) const DAY: i64 = 86_400_000;
const SKEW: i64 = 5_000;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Status {
    Running,
    Completed,
    Failed,
    Interrupted,
    Idle,
}
use Status::*;
impl Status {
    pub(super) fn label(self) -> &'static str {
        match self {
            Running => "运行中",
            Completed => "已完成",
            Failed => "失败",
            Interrupted => "已中断",
            Idle => "已结束",
        }
    }
}

// Times are in Unix milliseconds. Only Codex history has stable per-turn IDs.
#[derive(Clone, Debug)]
pub(super) struct Turn {
    pub key: String,
    pub id: Option<String>,
    pub source: &'static str,
    pub title: String,
    pub status: Status,
    pub at: i64,
}

pub(super) fn merge(
    mut native: Vec<Turn>,
    orca: Vec<Turn>,
    standalone: Vec<Turn>,
    now: i64,
) -> Vec<Turn> {
    let in_range = |t: &Turn| (now - DAY..=now).contains(&t.at);
    native.retain(in_range);
    native.sort_by_key(|t| std::cmp::Reverse(t.at));
    let mut latest = HashMap::new();
    for t in orca.into_iter().filter(in_range) {
        let prev = latest.entry(t.key.clone()).or_insert_with(|| t.clone());
        if prev.at < t.at {
            *prev = t;
        }
    }
    let mut seen = HashSet::new();
    let mut extra = Vec::new();
    for turn in &mut native {
        let Some(other) = latest.get(&turn.key) else {
            continue;
        };
        turn.source = other.source;
        turn.title.clone_from(&other.title);
        if !seen.insert(turn.key.clone()) {
            continue;
        }
        let delta = other.at - turn.at;
        if turn.status == Running {
            if other.status != Running && delta >= 0 {
                turn.status = other.status;
                turn.at = other.at;
            }
        } else if delta > SKEW || (other.status == Running && other.at / 1000 > turn.at / 1000) {
            // The next run can appear in Orca before the native table catches up.
            extra.push(other.clone());
        } else if matches!(other.status, Failed | Interrupted) && delta.abs() <= SKEW {
            turn.status = other.status;
        }
    }
    native.extend(extra);
    native.extend(latest.into_values().filter(|t| !seen.contains(&t.key)));
    let keys: HashSet<_> = native.iter().map(|t| t.key.clone()).collect();
    native.extend(
        standalone
            .into_iter()
            .filter(in_range)
            .filter(|t| !keys.contains(&t.key)),
    );
    native.sort_by_key(|t| (t.status != Running, std::cmp::Reverse(t.at)));
    native
}

pub(super) fn running_keys(turns: &[Turn]) -> HashSet<&str> {
    turns
        .iter()
        .filter(|t| t.status == Running)
        .map(|t| t.key.as_str())
        .collect()
}

#[derive(Default)]
pub(super) struct Notifications {
    enabled: Option<i64>,
    running: HashMap<String, Turn>,
    ended: Vec<Turn>,
}

impl Notifications {
    pub(super) fn observe(&mut self, turns: &[Turn], now: i64) -> Vec<String> {
        let first = self.enabled.is_none();
        let enabled = *self.enabled.get_or_insert(now);
        self.ended.retain(|t| t.at >= now - 120_000);
        self.running.retain(|_, t| t.at >= now - DAY);
        let mut messages = Vec::new();
        for t in turns {
            if t.at > now {
                continue;
            }
            if t.status == Running {
                self.running.insert(t.key.clone(), t.clone());
                continue;
            }
            let observed = self
                .running
                .get(&t.key)
                .filter(|start| {
                    // A native completion can be truncated to seconds even if Orca
                    // observed the start with millisecond precision.
                    let rounded =
                        t.id.is_some() && t.at % 1000 == 0 && start.at / 1000 == t.at / 1000;
                    (start.at <= t.at || rounded)
                        && (start.id.is_none() || t.id.is_none() || start.id == t.id)
                })
                .map(|start| start.at);
            if observed.is_some() {
                self.running.remove(&t.key);
            }
            if (t.status == Idle && observed.is_none()) || t.at < now - 120_000 {
                continue;
            }
            let duplicate = self.ended.iter_mut().find(|prev| {
                if prev.key != t.key {
                    return false;
                }
                match (&prev.id, &t.id) {
                    (Some(a), Some(b)) => a == b,
                    (None, None) if prev.source == t.source => prev.at == t.at,
                    _ => {
                        observed.is_none_or(|start| start <= prev.at)
                            && (prev.at - t.at).abs() <= SKEW
                    }
                }
            });
            if let Some(old) = duplicate {
                if t.id.is_some() {
                    old.clone_from(t);
                }
                continue;
            }
            self.ended.push(t.clone());
            if !first && (t.at > enabled || (observed.is_some() && t.at / 1000 == enabled / 1000)) {
                // Floating notices must not expose any conversation titles.
                messages.push(format!(
                    "{} 任务{} · {}",
                    t.source,
                    t.status.label(),
                    clock(t.at)
                ));
            }
        }
        messages
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn turn(id: Option<&str>, status: Status, at: i64) -> Turn {
        Turn {
            key: "c:demo".into(),
            id: id.map(str::to_owned),
            source: if id.is_none() {
                "Orca · Codex"
            } else {
                "Codex"
            },
            title: "private".into(),
            status,
            at,
        }
    }
    #[test]
    fn merges_providers_and_keeps_newer_runs() {
        let active = turn(Some("a"), Running, 50_000);
        let stale = turn(None, Failed, 49_900);
        let t = merge(vec![active.clone()], vec![stale], vec![], 60_000);
        assert_eq!(t.len(), 1);
        assert_eq!(t[0].status, Running);
        let t = merge(
            vec![active],
            vec![turn(None, Completed, 55_000)],
            vec![],
            60_000,
        );
        assert_eq!(t[0].status, Completed);
        let t = merge(
            vec![turn(Some("a"), Completed, 50_000)],
            vec![turn(None, Running, 51_000)],
            vec![],
            60_000,
        );
        assert_eq!(t.len(), 2);
        assert_eq!(t[0].status, Running);
    }

    #[test]
    fn second_precision_completion_consumes_orca_start_once() {
        let mut n = Notifications::default();
        n.observe(&[turn(None, Running, 12_830)], 12_900);
        let done = turn(Some("one"), Completed, 12_000);
        assert_eq!(n.observe(std::slice::from_ref(&done), 13_100).len(), 1);
        assert!(n.running.is_empty());
        assert!(n.observe(&[done], 14_000).is_empty());
        n.observe(&[turn(Some("new"), Running, 14_870)], 14_900);
        n.observe(&[turn(Some("old"), Completed, 14_000)], 15_100);
        assert_eq!(n.running.len(), 1);
    }
    #[test]
    fn skips_history_and_missing_rows_and_deduplicates_explicit_ends() {
        let mut n = Notifications::default();
        assert!(n
            .observe(&[turn(Some("old"), Completed, 9_900)], 10_000)
            .is_empty());
        assert!(n.observe(&[], 11_000).is_empty());
        assert!(n.observe(&[turn(None, Idle, 11_000)], 11_000).is_empty());
        assert!(n.observe(&[turn(None, Running, 12_000)], 12_000).is_empty());
        assert!(n.observe(&[], 13_000).is_empty());
        let end = n.observe(&[turn(None, Completed, 14_900)], 15_000);
        assert_eq!(end.len(), 1);
        assert!(!end[0].contains("private"));
        assert!(n
            .observe(&[turn(Some("one"), Completed, 15_000)], 15_000)
            .is_empty());
        assert_eq!(
            n.observe(&[turn(Some("two"), Failed, 15_000)], 15_000)
                .len(),
            1
        );
    }
}
