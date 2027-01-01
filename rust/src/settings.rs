use crate::{
    apps::{self, App},
    choose, dialogs, shell, warn,
};
use serde_json::{json, Value};
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering},
    time::Duration,
};
use windows::{
    core::{w, HSTRING, PCWSTR},
    Win32::{
        Foundation::HWND,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

pub struct Settings {
    pub data: Value,
    file: PathBuf,
    read_only: bool,
    baseline: Option<Vec<u8>>,
    repair_from_backup: Option<bool>,
}

pub fn root() -> PathBuf {
    apps::folder(FOLDERID_LocalAppData)
        .unwrap_or_default()
        .join("QingDesk-Rust")
}

pub fn write(path: &Path, contents: &[u8]) -> io::Result<()> {
    replace(path, contents, None)
}

fn write_unique(path: &Path, contents: &[u8], suffix: &str) -> io::Result<PathBuf> {
    static NEXT: AtomicU64 = AtomicU64::new(0);
    let dir = path
        .parent()
        .filter(|p| p.is_absolute())
        .ok_or(io::ErrorKind::InvalidInput)?;
    fs::create_dir_all(dir)?;
    let name = path.file_name().unwrap().to_string_lossy();
    for _ in 0..64 {
        let id = NEXT.fetch_add(1, Ordering::Relaxed);
        let tmp = dir.join(format!(".{name}.{}.{id}.{suffix}", std::process::id()));
        let mut f = match fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&tmp)
        {
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => continue,
            result => result?,
        };
        if let Err(e) = f.write_all(contents).and_then(|_| f.sync_all()) {
            drop(f);
            let _ = fs::remove_file(tmp);
            return Err(e);
        }
        return Ok(tmp);
    }
    Err(io::ErrorKind::AlreadyExists.into())
}

fn read_optional(path: &Path) -> io::Result<Option<Vec<u8>>> {
    match fs::read(path) {
        Ok(bytes) => Ok(Some(bytes)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}

fn replace(path: &Path, contents: &[u8], config: Option<&Settings>) -> io::Result<()> {
    let check = || {
        if let Some(s) = config {
            if read_optional(path)? != s.baseline {
                return Err(io::Error::other("配置已变更，请重新启动清桌。"));
            }
        }
        Ok(())
    };
    let tmp = write_unique(path, contents, "tmp")?;
    let result = (|| {
        check()?;
        if let Some(original) = config
            .filter(|s| s.repair_from_backup.is_some())
            .and_then(|s| s.baseline.as_deref())
        {
            // A repair must never replace the last known good .bak with corrupt bytes.
            write_unique(path, original, "corrupt")?;
        } else if path.try_exists()? {
            fs::copy(path, path.with_extension("json.bak"))?;
        }
        let mut retries = 2;
        loop {
            check()?;
            match fs::rename(&tmp, path) {
                Err(e) if retries > 0 && matches!(e.raw_os_error(), Some(5 | 32 | 33)) => {
                    retries -= 1;
                    std::thread::sleep(Duration::from_millis(15));
                }
                result => return result,
            }
        }
    })();
    if result.is_err() {
        let _ = fs::remove_file(tmp);
    }
    result
}

impl Settings {
    pub fn load(preview: bool) -> Self {
        Self::load_from(&root(), preview)
    }
    fn load_from(dir: &Path, preview: bool) -> Self {
        let file = dir.join("config.json");
        let old = dir.with_file_name("QingDesk").join("config.json");
        // Parse the exact bytes used for conflict detection, before normalizing widgets.
        let disk = read_optional(&file);
        let exists = !matches!(disk, Ok(None));
        let baseline = disk.ok().flatten();
        let (path, main) = if exists || file.with_extension("json.bak").exists() {
            (&file, baseline.as_deref().and_then(apps::parse_config))
        } else {
            (&old, apps::config(&old))
        };
        let invalid = main.is_none() && (exists || path.try_exists().unwrap_or(true));
        let loaded = main.or_else(|| apps::config(&path.with_extension("json.bak")));
        let locked = preview
            || !dir.is_absolute()
            || (exists && fs::OpenOptions::new().write(true).open(&file).is_err());
        // Legacy files are import sources only. Never replace them or lock the new profile.
        let repair_from_backup =
            (invalid && baseline.is_some() && !locked).then_some(loaded.is_some());
        let mut data = loaded.unwrap_or_else(|| json!({}));
        if invalid || locked {
            data["ReplaceTaskbar"] = false.into();
            data["HideDesktopIconsOnStart"] = false.into();
        }
        if !data["Widgets"].is_object() {
            data["Widgets"] = json!({});
        }
        data["Widgets"]
            .as_object_mut()
            .unwrap()
            .retain(|_, v| v.is_object());
        Self {
            data,
            file,
            read_only: locked || (invalid && exists),
            baseline,
            repair_from_backup,
        }
    }

    pub fn repair(&mut self, owner: HWND) {
        let Some(from_backup) = self.repair_from_backup else {
            return;
        };
        let source = if from_backup {
            "最近一次有效备份"
        } else {
            "默认设置"
        };
        let msg = format!("清桌配置损坏。是否先将原文件另存为 .corrupt，再使用{source}重建配置？\n\n任务栏和桌面图标将保持可见。选择“否”将以只读模式继续。");
        let consent = unsafe {
            MessageBoxW(
                Some(owner),
                &HSTRING::from(msg),
                w!("清桌 · 恢复配置"),
                MB_YESNO | MB_DEFBUTTON2 | MB_ICONWARNING,
            ) == IDYES
        };
        if let Err(e) = self.rebuild(consent) {
            warn(&format!("配置恢复失败，已保留原文件并继续只读运行。{e}"));
        }
    }
    fn rebuild(&mut self, consent: bool) -> io::Result<()> {
        if consent && self.repair_from_backup.is_some() {
            self.baseline = Some(self.persist(&self.data)?);
            self.read_only = false;
            self.repair_from_backup = None;
        }
        Ok(())
    }

    pub fn import_once(&mut self) {
        if !self.read_only && self.baseline.is_none() && !self.save(|_| {}) {
            self.read_only = true;
            self.data["ReplaceTaskbar"] = false.into();
            self.data["HideDesktopIconsOnStart"] = false.into();
        }
    }
    pub fn flag(&self, key: &str) -> bool {
        self.data[key].as_bool().unwrap_or(matches!(
            key,
            "ShowIsland" | "NotifyAiFinished" | "HideDesktopIconsOnStart"
        ))
    }
    fn persist(&self, updated: &Value) -> io::Result<Vec<u8>> {
        let bytes = serde_json::to_vec_pretty(updated)?;
        replace(&self.file, &bytes, Some(self))?;
        Ok(bytes)
    }
    pub fn save(&mut self, change: impl FnOnce(&mut Value)) -> bool {
        if self.read_only {
            warn("当前配置为只读，无法保存。请检查文件权限或重启清桌后恢复配置。");
            return false;
        }
        let mut updated = self.data.clone();
        change(&mut updated);
        match self.persist(&updated) {
            Ok(bytes) => {
                self.baseline = Some(bytes);
                self.data = updated;
                true
            }
            Err(e) => {
                warn(&format!("配置未保存。{e}"));
                false
            }
        }
    }
    pub fn toggle(&mut self, key: &str) -> bool {
        let val = !self.flag(key);
        self.save(|d| d[key] = json!(val))
    }
    // Restoration must still work on a read-only drive or if the disk fills up.
    pub fn commit_hidden(&mut self, key: &str, hide: bool) -> bool {
        if !hide {
            self.data[key] = false.into();
        }
        self.save(|v| v[key] = hide.into()) || !hide
    }
    fn entries(&self) -> (Vec<Value>, Vec<Option<App>>) {
        let mut entries = self.data["PinnedApps"]
            .as_array()
            .cloned()
            .unwrap_or_else(|| apps::default_entries(true));
        let pins = apps::resolve(&entries);
        // Persist repaired built-ins only on an explicit edit, preserving custom icons and labels.
        for (row, pin) in entries.iter_mut().zip(&pins) {
            if let Some(app) = pin {
                if row["BuiltInId"].is_string() && row["Path"] != app.path {
                    row["Path"] = json!(app.path);
                }
            }
        }
        (entries, pins)
    }
    fn put(&mut self, rows: Vec<Value>) -> bool {
        self.save(|d| d["PinnedApps"] = Value::Array(rows))
    }
    pub fn edit(&mut self, owner: HWND, app: &App, from_drawer: bool) -> bool {
        let (mut entries, pins) = self.entries();
        let at = pins.iter().position(|p| {
            p.as_ref()
                .is_some_and(|pin| same_path(&pin.path, &app.path))
        });
        let mut choices = vec!["打开", "打开所在位置", "属性"];
        if at.is_none() {
            choices.push("固定到 Dock");
        } else if from_drawer {
            choices.push("从 Dock 移除");
        } else {
            choices.extend([
                "从 Dock 移除",
                "向左移动",
                "向右移动",
                "重命名…",
                "更换图标…",
                "恢复原图标",
                "更换应用或文件…",
                "更换为文件夹…",
            ]);
        }
        let copy = choices.len();
        choices.push("复制路径");
        let Some(index) = choose(owner, choices) else {
            return false;
        };
        if index == copy {
            if !dialogs::copy(owner, &app.path) {
                warn("剪贴板暂不可用。");
            }
            return false;
        }
        let i = at.unwrap_or(0);
        match index {
            0 => {
                crate::open(app);
                return false;
            }
            1 => {
                if let Some(parent) = Path::new(&app.path).parent() {
                    shell::launch(&parent.to_string_lossy());
                }
                return false;
            }
            2 => {
                unsafe {
                    let _ = SHObjectProperties(
                        Some(owner),
                        SHOP_FILEPATH,
                        &HSTRING::from(app.path.as_str()),
                        PCWSTR::null(),
                    );
                }
                return false;
            }
            3 if at.is_none() => return self.add(vec![app.path.clone()]),
            3 => {
                entries.remove(i);
            }
            4 | 5 => {
                if !move_visible(&mut entries, &pins, i, index == 4) {
                    return false;
                }
            }
            6 => {
                if let Some(n) = dialogs::input(owner, "Dock 显示名称", &app.name) {
                    entries[i]["DisplayName"] = json!(n)
                } else {
                    return false;
                }
            }
            7 => {
                if let Some(n) = dialogs::pick(owner, false, true) {
                    entries[i]["IconPath"] = json!(n)
                } else {
                    return false;
                }
            }
            8 => entries[i]["IconPath"] = Value::Null,
            9 | 10 => return self.retarget(owner, entries, i, index == 10),
            _ => return false,
        }
        self.put(entries)
    }
    fn retarget(
        &mut self,
        owner: HWND,
        mut entries: Vec<Value>,
        index: usize,
        folder: bool,
    ) -> bool {
        let Some(path) = dialogs::pick(owner, folder, false) else {
            return false;
        };
        if let Err(msg) = replace_target(&mut entries, index, &path) {
            warn(msg);
            return false;
        }
        self.put(entries)
    }
    pub fn add(&mut self, paths: Vec<String>) -> bool {
        let (mut entries, _) = self.entries();
        let old = entries.len();
        let mut skipped = 0;
        for p in paths {
            let path = Path::new(&p);
            if !apps::launchable(path) {
                skipped += 1;
                continue;
            }
            if let Some(item) = apps::app(path, path.is_dir()) {
                if !entries.iter().any(|e| matches_entry(e, &item.path)) {
                    entries.push(entry(&item));
                }
            }
        }
        if skipped > 0 {
            warn(&format!(
                "已跳过 {skipped} 个无效目标，请检查文件或快捷方式。"
            ));
        }
        old != entries.len() && self.put(entries)
    }
    pub fn configure(&mut self, owner: HWND) -> bool {
        let (mut entries, pins) = self.entries();
        let labels: Vec<_> = entries
            .iter()
            .zip(&pins)
            .map(|(row, pin)| {
                if let Some(app) = pin {
                    return app.name.clone();
                }
                let name = ["DisplayName", "Path", "BuiltInId"]
                    .iter()
                    .find_map(|key| row[*key].as_str().map(str::trim).filter(|s| !s.is_empty()))
                    .unwrap_or("未命名");
                format!("【失效或重复】{name}")
            })
            .collect();
        let mut items = vec!["添加应用或文件…", "添加文件夹…", "恢复默认常用应用…"];
        items.extend(labels.iter().map(String::as_str));
        match choose(owner, items) {
            Some(i @ 0..=1) => {
                dialogs::pick(owner, i == 1, false).is_some_and(|path| self.add(vec![path]))
            }
            Some(2) => {
                let defaults = apps::default_entries(false);
                if defaults.is_empty() {
                    warn("未找到默认应用，已保留现有 Dock 图标。");
                    return false;
                }
                if choose(owner, ["取消", "替换为默认图标"]) != Some(1) {
                    return false;
                }
                self.put(defaults)
            }
            Some(i) => {
                let index = i - 3;
                match pins.get(index) {
                    Some(Some(item)) => self.edit(owner, item, false),
                    Some(None) => {
                        match choose(owner, ["更换应用或文件…", "更换为文件夹…", "从 Dock 移除"])
                        {
                            Some(n @ 0..=1) => self.retarget(owner, entries, index, n == 1),
                            Some(2) => {
                                entries.remove(index);
                                self.put(entries)
                            }
                            _ => false,
                        }
                    }
                    None => false,
                }
            }
            None => false,
        }
    }
}

fn same_path(a: &str, b: &str) -> bool {
    a.trim()
        .replace('/', "\\")
        .trim_end_matches('\\')
        .eq_ignore_ascii_case(b.trim().replace('/', "\\").trim_end_matches('\\'))
}
fn matches_entry(row: &Value, path: &str) -> bool {
    row["Path"].as_str().is_some_and(|v| same_path(v, path))
}
fn move_visible(entries: &mut [Value], pins: &[Option<App>], i: usize, left: bool) -> bool {
    let destination = if left {
        (0..i).rev().find(|&j| pins[j].is_some())
    } else {
        (i + 1..pins.len()).find(|&j| pins[j].is_some())
    };
    if let Some(j) = destination {
        entries.swap(i, j);
        return true;
    }
    false
}
fn replace_target(entries: &mut [Value], index: usize, path: &str) -> Result<(), &'static str> {
    if !apps::launchable(Path::new(path)) {
        return Err("目标不可用，请检查文件或快捷方式。");
    }
    if entries
        .iter()
        .enumerate()
        .any(|(i, row)| i != index && matches_entry(row, path))
    {
        return Err("该目标已经固定到 Dock。");
    }
    let row = &mut entries[index];
    if !row.is_object() {
        *row = json!({});
    }
    if !matches_entry(row, path) {
        row["Path"] = json!(path);
        row["BuiltInId"] = Value::Null;
    }
    Ok(())
}
fn entry(item: &App) -> Value {
    json!({"DisplayName":item.name,"Path":item.path})
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ordering_skips_unavailable_entries_and_repair_preserves_custom_fields() {
        let exe = std::env::current_exe().unwrap();
        let folder = exe.parent().unwrap();
        let mut entries = [
            json!({"Path":exe}),
            json!({"Path":"missing","DisplayName":"自定义","IconPath":"image.png","BuiltInId":"unknown"}),
            json!({"Path":folder}),
        ];
        let pins = apps::resolve(&entries);
        assert!(pins[1].is_none());
        assert!(!move_visible(&mut entries, &pins, 0, true));
        assert!(move_visible(&mut entries, &pins, 0, false));
        assert_eq!(entries[0]["Path"], folder.to_str().unwrap());
        assert_eq!(entries[2]["Path"], exe.to_str().unwrap());
        assert!(replace_target(&mut entries, 1, folder.to_str().unwrap()).is_err());
        assert_eq!(entries[1]["BuiltInId"], "unknown");
        let parent = folder.parent().unwrap();
        replace_target(&mut entries, 1, parent.to_str().unwrap()).unwrap();
        assert!(entries[1]["BuiltInId"].is_null());
        assert_eq!(entries[1]["DisplayName"], "自定义");
        assert_eq!(entries[1]["IconPath"], "image.png");
        assert_eq!(apps::import(&entries).len(), 3);
    }
    #[test]
    fn atomically_keeps_unknown_fields_and_previous_file() {
        let dir = std::env::temp_dir().join(format!("qingdesk-rs-{}", std::process::id()));
        let file = dir.join("config.json");
        fs::create_dir_all(&dir).unwrap();
        let stale = dir.join(format!(".config.json.{}.tmp", std::process::id()));
        fs::write(&stale, b"leftover").unwrap();
        write(&file, br#"{"PinnedApps":[],"extra":17}"#).unwrap();
        let mut s = Settings::load_from(&dir, false);
        assert!(s.toggle("ShowIsland"));
        assert!(!s.flag("ShowIsland"));
        assert_eq!(apps::config(&file).unwrap()["extra"], 17);
        let bak = file.with_extension("json.bak");
        assert!(apps::config(&bak).unwrap()["ShowIsland"].is_null());
        assert_eq!(fs::read(&stale).unwrap(), b"leftover");
        fs::remove_file(stale).unwrap();
        fs::remove_file(bak).unwrap();
        fs::remove_file(file).unwrap();
        fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn saves_follow_the_last_written_bytes_and_reject_external_changes() {
        let dir = std::env::temp_dir().join(format!("qingdesk-conflict-{}", std::process::id()));
        let file = dir.join("config.json");
        let bak = file.with_extension("json.bak");
        let original = "\u{feff}{ \"extra\": 17, \"Widgets\": null }".as_bytes();
        write(&file, original).unwrap();
        let mut s = Settings::load_from(&dir, false);
        assert!(s.toggle("ShowIsland"));
        assert_eq!(fs::read(&bak).unwrap(), original);
        let first = fs::read(&file).unwrap();
        assert!(s.toggle("ShowIsland"));
        assert_eq!(fs::read(&bak).unwrap(), first);

        let edited = fs::read_to_string(&file).unwrap().replace("17", "18");
        for bytes in [edited.as_bytes(), b"broken"] {
            fs::write(&file, bytes).unwrap();
            assert!(s.persist(&s.data).is_err());
            assert_eq!(fs::read(&file).unwrap(), bytes);
            assert_eq!(fs::read(&bak).unwrap(), first);
        }
        fs::remove_file(&file).unwrap();
        assert!(s.persist(&s.data).is_err());
        assert!(!file.exists());
        assert_eq!(fs::read(&bak).unwrap(), first);

        let missing = Settings::load_from(&dir, false);
        fs::write(&file, original).unwrap();
        assert!(missing.persist(&missing.data).is_err());
        assert_eq!(fs::read(&file).unwrap(), original);
        assert_eq!(fs::read(&bak).unwrap(), first);
        fs::remove_file(file).unwrap();
        fs::remove_file(bak).unwrap();
        fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn corrupt_main_requires_consent_and_preserves_both_originals() {
        let dir = std::env::temp_dir().join(format!("qingdesk-repair-{}", std::process::id()));
        let file = dir.join("config.json");
        let bak = file.with_extension("json.bak");
        let old = br#"{"ReplaceTaskbar":true,"HideDesktopIconsOnStart":true,"extra":42}"#;
        write(&file, old).unwrap();
        let preview = Settings::load_from(&dir, true);
        assert!(
            preview.read_only
                && !preview.flag("ReplaceTaskbar")
                && !preview.flag("HideDesktopIconsOnStart")
        );
        let live = Settings::load_from(&dir, false);
        write(&file, b"broken").unwrap();
        assert!(live.persist(&json!({})).is_err());
        assert_eq!(fs::read(&bak).unwrap(), old);
        let mut s = Settings::load_from(&dir, false);
        s.rebuild(false).unwrap();
        s.import_once();
        assert!(s.read_only && !s.flag("ReplaceTaskbar") && !s.flag("HideDesktopIconsOnStart"));
        assert_eq!(fs::read(&file).unwrap(), b"broken");
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 2);
        fs::write(&file, old).unwrap();
        assert!(s.rebuild(true).is_err());
        assert!(s.read_only);
        assert_eq!(fs::read(&file).unwrap(), old);
        fs::write(&file, b"broken").unwrap();
        s.rebuild(true).unwrap();
        assert!(!s.read_only && !s.flag("ReplaceTaskbar") && !s.flag("HideDesktopIconsOnStart"));
        assert_eq!(apps::config(&file).unwrap()["extra"], 42);
        assert_eq!(fs::read(&bak).unwrap(), old);
        let original = fs::read_dir(&dir)
            .unwrap()
            .map(|e| e.unwrap().path())
            .find(|p| p.extension().is_some_and(|x| x == "corrupt"))
            .unwrap();
        assert_eq!(fs::read(&original).unwrap(), b"broken");
        assert!(s.toggle("ShowIsland"));
        fs::remove_file(original).unwrap();
        fs::remove_file(bak).unwrap();
        fs::remove_file(file).unwrap();
        fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn readonly_file_never_hides_taskbar_or_icons() {
        let dir = std::env::temp_dir().join(format!("qingdesk-readonly-{}", std::process::id()));
        let file = dir.join("config.json");
        write(
            &file,
            br#"{"ReplaceTaskbar":true,"HideDesktopIconsOnStart":true}"#,
        )
        .unwrap();
        let original = fs::metadata(&file).unwrap().permissions();
        let mut locked = original.clone();
        locked.set_readonly(true);
        fs::set_permissions(&file, locked).unwrap();
        let s = Settings::load_from(&dir, false);
        fs::set_permissions(&file, original).unwrap();
        fs::remove_file(file).unwrap();
        fs::remove_dir(dir).unwrap();
        assert!(s.read_only && !s.flag("ReplaceTaskbar") && !s.flag("HideDesktopIconsOnStart"));
    }
    #[test]
    fn invalid_legacy_config_stays_intact_and_does_not_lock_startup() {
        let root = std::env::temp_dir().join(format!("qingdesk-legacy-{}", std::process::id()));
        let old = root.join("QingDesk").join("config.json");
        let dir = root.join("QingDesk-Rust");
        write(&old, b"invalid").unwrap();
        let mut s = Settings::load_from(&dir, false);
        assert!(
            !s.read_only && s.repair_from_backup.is_none() && !s.flag("HideDesktopIconsOnStart")
        );
        s.import_once();
        assert!(apps::config(&s.file).is_some());
        assert_eq!(fs::read(&old).unwrap(), b"invalid");
        fs::remove_file(s.file).unwrap();
        fs::remove_file(&old).unwrap();
        fs::remove_dir(old.parent().unwrap()).unwrap();
        fs::remove_dir(dir).unwrap();
        fs::remove_dir(root).unwrap();
    }
}
