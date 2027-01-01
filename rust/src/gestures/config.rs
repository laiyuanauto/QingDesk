use super::shape::{self, Point, Shape};
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::{
    env, fs, io,
    path::{Path, PathBuf},
};
use windows::{
    core::{HSTRING, PCWSTR},
    Win32::{
        System::{Com::CoCreateGuid, Environment::ExpandEnvironmentStringsW},
        UI::{
            Shell::{FOLDERID_Desktop, FOLDERID_LocalAppData, ShellExecuteW},
            WindowsAndMessaging::SW_SHOWNORMAL,
        },
    },
};

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
pub enum Kind {
    #[default]
    Application,
    Folder,
    Website,
    RingLauncher,
    DesktopDrawer,
    DockSettings,
}
impl Kind {
    pub fn label(self) -> &'static str {
        match self {
            Self::Application => "应用程序",
            Self::Folder => "文件夹",
            Self::Website => "网站",
            Self::RingLauncher => "圆环快捷面板",
            Self::DesktopDrawer => "桌面抽屉",
            Self::DockSettings => "Dock 设置",
        }
    }
    pub fn builtin(self) -> bool {
        matches!(
            self,
            Self::RingLauncher | Self::DesktopDrawer | Self::DockSettings
        )
    }
}
fn unique() -> String {
    unsafe { CoCreateGuid() }
        .map(|g| format!("{g:?}"))
        .unwrap_or_else(|_| {
            format!(
                "{}-{}",
                std::process::id(),
                std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_nanos()
            )
        })
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Rule {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub kind: Kind,
    pub target: String,
    pub arguments: String,
    pub points: Vec<Point>,
}
impl Default for Rule {
    fn default() -> Self {
        Self {
            id: unique(),
            name: String::new(),
            enabled: true,
            kind: Kind::Application,
            target: String::new(),
            arguments: String::new(),
            points: vec![],
        }
    }
}
impl Rule {
    pub(super) fn validate_fields(&self) -> Result<(), &'static str> {
        if self.name.trim().is_empty() || self.name.contains('\0') {
            return Err("请填写有效的手势名称。");
        }
        if !self.kind.builtin()
            && (self.target.trim().is_empty()
                || self.target.contains('\0')
                || self.arguments.contains('\0'))
        {
            return Err("请填写有效的操作目标和启动参数。");
        }
        Ok(())
    }
}
#[derive(Clone, Deserialize, Serialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Settings {
    pub version: u32,
    pub desktop_only: bool,
    pub enabled: bool,
    pub show_trail: bool,
    pub bypass_fullscreen: bool,
    pub ring_default_initialized: bool,
    pub minimum_length: f64,
    pub threshold: f64,
    pub excluded_processes: Vec<String>,
    pub rules: Vec<Rule>,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            version: 1,
            desktop_only: true,
            enabled: true,
            show_trail: true,
            bypass_fullscreen: true,
            ring_default_initialized: false,
            minimum_length: 45.,
            threshold: 0.80,
            excluded_processes: vec![],
            rules: vec![],
        }
    }
}
fn desktop() -> String {
    crate::apps::folder(FOLDERID_Desktop)
        .map(|dir| dir.to_string_lossy().into_owned())
        .unwrap_or_default()
}
fn ring_rule() -> Rule {
    Rule {
        name: "圆环快捷面板".into(),
        kind: Kind::RingLauncher,
        target: "呼出 8 槽位圆环快捷面板".into(),
        points: shape::preset(0),
        ..Default::default()
    }
}
impl Settings {
    fn initial() -> Self {
        let mut rules = vec![ring_rule()];
        for (index, kind, name, target) in [
            (
                1,
                Kind::Application,
                "文件资源管理器",
                "explorer.exe".into(),
            ),
            (
                2,
                Kind::Website,
                "打开浏览器",
                "https://www.bing.com".into(),
            ),
            (3, Kind::Folder, "桌面文件夹", desktop()),
            (4, Kind::Application, "打开记事本", "notepad.exe".into()),
        ] {
            if !target.is_empty() {
                rules.push(Rule {
                    kind,
                    name: name.into(),
                    target,
                    points: shape::preset(index),
                    ..Default::default()
                })
            }
        }
        Self {
            rules,
            ring_default_initialized: true,
            ..Default::default()
        }
    }
    // Only used after both the primary configuration and its backup fail strict validation.
    // Keeping prepare() strict also preserves the damaged original as .corrupt on explicit save.
    fn recover_rules(&mut self) -> bool {
        if self.rules.len() > 200 {
            return false;
        }
        let mut ids = std::collections::HashSet::new();
        self.rules.retain(|rule| {
            rule.validate_fields().is_ok()
                && Shape::new(&rule.points).is_some()
                && ids.insert(rule.id.clone())
        });
        !self.rules.is_empty() && self.prepare()
    }
    fn prepare(&mut self) -> bool {
        if self.version != 1
            || !(0.65..=0.98).contains(&self.threshold)
            || !(20.0..=300.0).contains(&self.minimum_length)
            || self.rules.len() > 200
            || self.excluded_processes.len() > 500
        {
            return false;
        }
        let mut ids = std::collections::HashSet::new();
        let mut need_ring = !self.ring_default_initialized && self.rules.len() < 200;
        let circle = Shape::new(&shape::preset(0)).unwrap();
        for rule in &self.rules {
            if !ids.insert(&rule.id) || rule.validate_fields().is_err() {
                return false;
            }
            let Some(s) = Shape::new(&rule.points) else {
                return false;
            };
            if need_ring
                && (rule.kind == Kind::RingLauncher || (rule.enabled && s.similar(&circle) >= 0.88))
            {
                need_ring = false
            }
        }
        if need_ring {
            self.rules.insert(0, ring_rule())
        }
        self.ring_default_initialized = true;
        self.excluded_processes = normalize_exclusions(&self.excluded_processes.join(","));
        true
    }
}
pub fn normalize_exclusions(s: &str) -> Vec<String> {
    let mut result = Vec::new();
    for value in s.split([',', '，', ';', '；', '\n']) {
        let Some(name) = Path::new(value.trim().trim_matches('"'))
            .file_name()
            .and_then(|s| s.to_str())
        else {
            continue;
        };
        let mut name = name.to_lowercase();
        if name.contains(['*', '?', '<', '>', ':', '|', '"']) {
            continue;
        }
        if !name.ends_with(".exe") {
            name.push_str(".exe")
        }
        if !result.contains(&name) {
            result.push(name)
        }
    }
    result
}

#[derive(Clone, Default, Deserialize, Serialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Slot {
    pub index: usize,
    pub name: String,
    pub original_path: String,
    pub launch_target: String,
    pub working_directory: String,
    pub icon_file_name: String,
    pub is_url: bool,
}
#[derive(Clone, Default, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct Ring {
    #[serde(default)]
    pub popup_at_cursor: bool,
    #[serde(default)]
    pub pin_ring: bool,
    pub slots: Vec<Slot>,
}
impl Ring {
    pub fn normalize(&mut self) {
        let mut old = std::mem::take(&mut self.slots);
        self.slots = (0..8)
            .map(|index| {
                old.iter_mut()
                    .find(|s| s.index == index)
                    .map(std::mem::take)
                    .unwrap_or(Slot {
                        index,
                        ..Default::default()
                    })
            })
            .collect();
    }
    pub fn swap(&mut self, a: usize, b: usize) {
        self.slots.swap(a, b);
        self.slots[a].index = a;
        self.slots[b].index = b;
    }
}

#[cfg_attr(test, derive(Default))]
pub struct Profile {
    pub settings: Settings,
    pub ring: Ring,
    roots: Vec<PathBuf>,
    pub warnings: Vec<&'static str>,
}
fn read<T: DeserializeOwned>(path: &Path, valid: impl Fn(&mut T) -> bool) -> Option<T> {
    if fs::metadata(path).ok()?.len() > 32 * 1024 * 1024 {
        return None;
    }
    let text = fs::read_to_string(path).ok()?;
    let mut value = serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()?;
    valid(&mut value).then_some(value)
}
fn load<T: DeserializeOwned>(
    roots: &[PathBuf],
    file: &str,
    valid: impl Fn(&mut T) -> bool,
) -> Result<(Option<T>, bool), ()> {
    for dir in roots {
        let path = dir.join(file);
        let backup = path.with_extension("json.bak");
        if let Some(data) = read(&path, &valid) {
            return Ok((Some(data), false));
        }
        if let Some(data) = read(&backup, &valid) {
            return Ok((Some(data), true));
        }
        if path.try_exists().unwrap_or(true) || backup.try_exists().unwrap_or(true) {
            return Err(());
        }
    }
    Ok((None, false))
}

fn save<T: Serialize + DeserializeOwned>(
    path: &Path,
    value: &T,
    valid: impl Fn(&mut T) -> bool,
) -> io::Result<()> {
    fs::create_dir_all(path.parent().ok_or(io::ErrorKind::InvalidInput)?)?;
    let temp = path.with_extension(format!("{}.tmp", unique()));
    let mut writer = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(&temp)?;
    let result = (|| {
        serde_json::to_writer_pretty(&mut writer, value)?;
        writer.sync_all()?;
        drop(writer);
        if path.try_exists()? {
            let backup = if read::<T>(path, valid).is_some() {
                path.with_extension("json.bak")
            } else {
                path.with_extension(format!("{}.corrupt", unique()))
            };
            fs::copy(path, backup)?;
        }
        fs::rename(&temp, path)
    })();
    if result.is_err() {
        let _ = fs::remove_file(temp);
    }
    result
}
fn valid_ring(ring: &mut Ring) -> bool {
    // Validate before normalization can silently discard a broken or duplicate slot.
    let mut seen = [false; 8];
    for slot in &ring.slots {
        if slot.index >= seen.len() || seen[slot.index] {
            return false;
        }
        seen[slot.index] = true;
    }
    ring.normalize();
    true
}
impl Profile {
    pub fn load() -> Self {
        let roots: Vec<_> = crate::apps::folder(FOLDERID_LocalAppData)
            .map(|dir| {
                [
                    r"QingDesk-Rust\GestureFlow",
                    r"QingDesk\GestureFlow",
                    "GestureFlow",
                ]
                .map(|p| dir.join(p))
                .to_vec()
            })
            .unwrap_or_default();
        let mut warnings = vec![];
        let settings = match load(&roots, "settings.json", Settings::prepare) {
            Ok((value, recovered)) => {
                if recovered {
                    warnings.push("已从备份读取手势配置。")
                }
                value.unwrap_or_else(Settings::initial)
            }
            Err(_) => match load(&roots, "settings.json", Settings::recover_rules) {
                Ok((Some(valid), _)) => {
                    warnings.push("已跳过无效手势，保留其余规则。原配置文件未改动。");
                    valid
                }
                _ => {
                    warnings.push("手势配置无法读取，已暂停识别。");
                    Settings {
                        enabled: false,
                        ..Settings::initial()
                    }
                }
            },
        };
        let mut ring = match load(&roots, r"RingLauncher\config.json", valid_ring) {
            Ok((value, recovered)) => {
                if recovered {
                    warnings.push("已从备份读取圆环配置。")
                }
                value.unwrap_or_default()
            }
            Err(_) => {
                warnings.push("圆环配置无法读取，已载入空槽位。");
                Ring::default()
            }
        };
        ring.normalize();
        Self {
            roots,
            settings,
            ring,
            warnings,
        }
    }
    fn own(&self) -> io::Result<&Path> {
        self.roots
            .first()
            .map(PathBuf::as_path)
            .ok_or_else(|| io::ErrorKind::NotFound.into())
    }
    pub fn open_folder(&self) -> bool {
        let Ok(dir) = self.own() else { return false };
        fs::create_dir_all(dir).is_ok() && dir.to_str().is_some_and(|p| launch(p, "", ""))
    }
    pub fn update(&mut self, mut settings: Settings) -> io::Result<()> {
        if !settings.prepare() {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        save(
            &self.own()?.join("settings.json"),
            &settings,
            Settings::prepare,
        )?;
        self.settings = settings;
        Ok(())
    }
    pub fn update_ring(&mut self, mut ring: Ring) -> io::Result<()> {
        if !valid_ring(&mut ring) {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        let root = self.own()?.join("RingLauncher");
        // On first edit, preserve the old launcher's private shortcut and icon copies.
        for slot in &ring.slots {
            for (sub, name) in [
                ("Shortcuts", &slot.launch_target),
                ("Icons", &slot.icon_file_name),
            ] {
                if let Some(source) = self.asset(sub, name) {
                    let dest = root.join(sub).join(name);
                    if source != dest && !dest.try_exists()? {
                        fs::create_dir_all(root.join(sub))?;
                        fs::copy(source, dest)?;
                    }
                }
            }
        }
        save(&root.join("config.json"), &ring, valid_ring)?;
        self.ring = ring;
        Ok(())
    }
    fn asset(&self, sub: &str, name: &str) -> Option<PathBuf> {
        let path = Path::new(name);
        if name.contains(['\\', '/', ':', '\0']) || path.file_name()?.to_str()? != name {
            return None;
        }
        if !matches!(
            (sub, ext(name).as_str()),
            ("Icons", "png") | ("Shortcuts", "lnk" | "url")
        ) {
            return None;
        }
        self.roots
            .iter()
            .map(|dir| dir.join("RingLauncher").join(sub).join(name))
            .find(|p| p.is_file())
    }
    pub fn icon(&self, slot: &Slot) -> String {
        self.asset("Icons", &slot.icon_file_name)
            .or_else(|| self.asset("Shortcuts", &slot.launch_target))
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_else(|| {
                if slot.is_url || !Path::new(&slot.original_path).is_absolute() {
                    String::new()
                } else {
                    slot.original_path.clone()
                }
            })
    }
    pub fn slot_target(&self, slot: &Slot) -> Option<String> {
        let target = &slot.launch_target;
        if slot.is_url {
            return website(target).then(|| target.clone());
        }
        if target.contains('\0') {
            return None;
        }
        if Path::new(target).is_absolute() {
            return Path::new(target).exists().then(|| target.clone());
        }
        if !matches!(ext(target).as_str(), "lnk" | "url") {
            return None;
        }
        self.asset("Shortcuts", target)
            .map(|p| p.to_string_lossy().into_owned())
    }
    pub fn bind(&self, index: usize, target: &str) -> io::Result<Slot> {
        let path = Path::new(target);
        let mut slot = Slot {
            index,
            original_path: target.into(),
            launch_target: target.into(),
            ..Default::default()
        };
        if website(target) {
            slot.name = target.split('/').nth(2).unwrap_or(target).into();
            slot.is_url = true;
        } else if path.is_absolute() && path.exists() {
            let is_shortcut = path.is_file() && matches!(ext(target).as_str(), "lnk" | "url");
            let label = if is_shortcut {
                path.file_stem()
            } else {
                path.file_name()
            };
            slot.name = label.and_then(|s| s.to_str()).unwrap_or(target).into();
            if is_shortcut {
                let dir = self.own()?.join(r"RingLauncher\Shortcuts");
                fs::create_dir_all(&dir)?;
                slot.launch_target = format!("{}.{}", unique(), ext(target));
                fs::copy(path, dir.join(&slot.launch_target))?;
            } else {
                let dir = if path.is_dir() {
                    path
                } else {
                    path.parent().unwrap_or(path)
                };
                slot.working_directory = dir.to_string_lossy().into_owned();
            }
        } else {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        Ok(slot)
    }
}
fn ext(s: &str) -> String {
    Path::new(s)
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase()
}
pub fn website(s: &str) -> bool {
    use windows::Win32::Networking::WinHttp::{WinHttpCrackUrl, URL_COMPONENTS};
    let Some((scheme, rest)) = s.split_once("://") else {
        return false;
    };
    if !matches!(scheme.to_ascii_lowercase().as_str(), "http" | "https")
        || s.chars()
            .any(|c| c.is_whitespace() || c.is_control() || c == '\\')
        || rest.starts_with(['/', '?', '#'])
    {
        return false;
    }
    let mut parts = URL_COMPONENTS {
        dwStructSize: std::mem::size_of::<URL_COMPONENTS>() as u32,
        dwHostNameLength: u32::MAX,
        ..Default::default()
    };
    let source: Vec<u16> = s.encode_utf16().collect();
    unsafe {
        WinHttpCrackUrl(&source, 0, &mut parts).is_ok()
            && parts.dwHostNameLength > 0
            && !parts.lpszHostName.is_null()
    }
}
pub fn target(rule: &Rule) -> Option<String> {
    if rule.kind.builtin() {
        return Some(rule.target.clone());
    }
    if rule.target.contains('\0') || rule.arguments.contains('\0') {
        return None;
    }
    let text = HSTRING::from(rule.target.trim());
    let mut buffer = vec![0u16; 32768];
    let len = unsafe { ExpandEnvironmentStringsW(&text, Some(&mut buffer)) } as usize;
    if len == 0 || len > buffer.len() {
        return None;
    }
    let s = String::from_utf16(&buffer[..len - 1]).ok()?;
    let p = Path::new(&s);
    match rule.kind {
        Kind::Website => website(&s).then_some(s),
        Kind::Folder => (p.is_absolute() && p.is_dir()).then_some(s),
        Kind::Application if ext(&s) == "exe" => {
            if p.is_absolute() {
                return p.is_file().then_some(s);
            }
            if p.file_name()?.to_str()? != s {
                return None;
            }
            let win = env::var_os("WINDIR").map(PathBuf::from)?;
            [win.join("System32"), win]
                .into_iter()
                .chain(env::split_paths(&env::var_os("PATH").unwrap_or_default()))
                .filter(|dir| dir.is_absolute())
                .map(|dir| dir.join(&s))
                .find(|file| file.is_file())
                .map(|path| path.to_string_lossy().into_owned())
        }
        _ => None,
    }
}
pub fn launch(path: &str, args: &str, working_dir: &str) -> bool {
    if path.is_empty() || [path, args, working_dir].iter().any(|s| s.contains('\0')) {
        return false;
    }
    if args.is_empty()
        && Path::new(path).is_absolute()
        && Path::new(path).is_dir()
        && super::explorer::reuse(path)
    {
        return true;
    }
    let dir = Path::new(working_dir);
    let working_dir = if dir.is_absolute() && dir.is_dir() {
        working_dir
    } else {
        ""
    };
    if args.is_empty() && working_dir.is_empty() {
        return crate::shell::launch(path);
    }
    let target = HSTRING::from(path);
    let params = HSTRING::from(args);
    let directory = HSTRING::from(working_dir);
    let optional = |s: &HSTRING| {
        if s.is_empty() {
            PCWSTR::null()
        } else {
            PCWSTR(s.as_ptr())
        }
    };
    unsafe {
        ShellExecuteW(
            None,
            PCWSTR::null(),
            &target,
            optional(&params),
            optional(&directory),
            SW_SHOWNORMAL,
        )
        .0 as isize
            > 32
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn incomplete_rules_cannot_escape_the_editor_or_erase_valid_rules() {
        let mut bad = Rule {
            enabled: false,
            points: shape::preset(1),
            ..Default::default()
        };
        assert!(bad.validate_fields().is_err());
        bad.name = "停用规则".into();
        assert!(bad.validate_fields().is_err());
        let mut prefs = Settings {
            enabled: false,
            ring_default_initialized: true,
            rules: vec![bad.clone(), ring_rule()],
            ..Default::default()
        };
        assert!(!prefs.prepare());
        assert!(prefs.recover_rules());
        assert!(!prefs.enabled);
        assert_eq!(prefs.rules.len(), 1);
        assert_eq!(prefs.rules[0].kind, Kind::RingLauncher);
        prefs.rules = vec![bad];
        assert!(!prefs.recover_rules());
    }
    #[test]
    fn bad_primary_keeps_the_last_good_backup() {
        let dir = env::temp_dir().join(format!("QingDesk-gesture-test-{}", unique()));
        fs::create_dir(&dir).unwrap();
        let path = dir.join("settings.json");
        let mut settings = Settings {
            ring_default_initialized: true,
            ..Default::default()
        };
        save(&path, &settings, Settings::prepare).unwrap();
        settings.enabled = false;
        save(&path, &settings, Settings::prepare).unwrap();
        fs::write(&path, b"broken").unwrap();
        let (recovered, from_backup) = load(
            std::slice::from_ref(&dir),
            "settings.json",
            Settings::prepare,
        )
        .unwrap();
        assert!(from_backup && recovered.unwrap().enabled);
        save(&path, &settings, Settings::prepare).unwrap();
        assert!(
            read(&dir.join("settings.json.bak"), Settings::prepare)
                .unwrap()
                .enabled
        );
        let mut preserved = false;
        for file in fs::read_dir(&dir).unwrap() {
            let file = file.unwrap().path();
            if file.extension().is_some_and(|e| e == "corrupt") {
                preserved = fs::read(&file).unwrap() == b"broken"
            }
            fs::remove_file(file).unwrap();
        }
        fs::remove_dir(&dir).unwrap();
        assert!(preserved);
    }
    #[test]
    fn invalid_ring_falls_back_without_displacing_the_good_backup() {
        let dir = env::temp_dir().join(format!("QingDesk-ring-test-{}", unique()));
        fs::create_dir(&dir).unwrap();
        let path = dir.join("config.json");
        let backup = path.with_extension("json.bak");
        let good = br#"{"Slots":[{"Index":3,"LaunchTarget":"demo.lnk"}]}"#;
        fs::write(&backup, good).unwrap();
        for broken in [
            r#"{"Slots":[{"Index":9}]}"#,
            r#"{"Slots":[{"Index":0},{"Index":0}]}"#,
            r#"{"PinRing":true}"#,
        ] {
            fs::write(&path, broken).unwrap();
            let (loaded, recovered) =
                load(std::slice::from_ref(&dir), "config.json", valid_ring).unwrap();
            let mut ring = loaded.unwrap();
            assert!(recovered);
            assert_eq!(ring.slots.len(), 8);
            assert_eq!(ring.slots[3].launch_target, "demo.lnk");
            ring.pin_ring = true;
            save(&path, &ring, valid_ring).unwrap();
            assert_eq!(fs::read(&backup).unwrap(), good);
            assert!(read(&path, valid_ring).unwrap().pin_ring);
            assert!(fs::read_dir(&dir).unwrap().flatten().any(|entry| {
                entry.path().extension().is_some_and(|v| v == "corrupt")
                    && fs::read_to_string(entry.path()).unwrap() == broken
            }));
        }
        fs::remove_dir_all(dir).unwrap();
    }
    #[test]
    fn old_profile_roundtrip_and_ring_migration() {
        let mut prefs:Settings=serde_json::from_str(r#"{"Rules":[{"Kind":"Application","Name":"应用","Target":"notepad.exe","Points":[{"X":22,"Y":45},{"X":105,"Y":45}]}]}"#).unwrap();
        assert!(prefs.prepare());
        assert_eq!(prefs.rules.len(), 2);
        assert_eq!(prefs.rules[0].kind, Kind::RingLauncher);
        assert!(prefs.prepare());
        assert_eq!(prefs.rules.len(), 2);
        let mut ring:Ring=serde_json::from_str(r#"{"Slots":[{"Index":2,"Name":"示例","LaunchTarget":"test.lnk"}],"PopupAtCursor":true}"#).unwrap();
        ring.normalize();
        ring.swap(2, 7);
        assert!(ring.popup_at_cursor);
        assert_eq!(ring.slots.len(), 8);
        assert_eq!(ring.slots[7].name, "示例");
        assert_eq!(ring.slots[7].index, 7);
        assert_eq!(
            normalize_exclusions("Code,code.exe; C:\\Demo\\APP.EXE"),
            ["code.exe", "app.exe"]
        );
    }
    #[test]
    fn rejects_invalid_launch_paths() {
        for forbidden in [
            "file:///C:/foo",
            "https://",
            "http:///foo",
            "javascript:abc",
            "https://a\0b",
        ] {
            assert!(!website(forbidden))
        }
        assert!(website("https://example.org/page?q=x"));
        assert!(target(&Rule {
            target: r"..\test.exe".into(),
            ..Default::default()
        })
        .is_none());
    }
}
