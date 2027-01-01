use serde_json::{json, Value};
use std::{
    collections::HashSet,
    fs,
    os::windows::fs::MetadataExt,
    path::{Path, PathBuf},
};
use windows::{
    core::{Interface, GUID, HSTRING},
    Win32::{
        Storage::FileSystem::{FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_SYSTEM},
        System::{
            Com::{CoCreateInstance, CoTaskMemFree, IPersistFile, CLSCTX_INPROC_SERVER, STGM_READ},
            Environment::ExpandEnvironmentStringsW,
        },
        UI::Shell::{
            FOLDERID_CommonPrograms, FOLDERID_Desktop, FOLDERID_LocalAppData,
            FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86, FOLDERID_Programs,
            FOLDERID_PublicDesktop, FOLDERID_System, FOLDERID_Windows, IShellLinkW,
            SHGetKnownFolderPath, ShellLink, KF_FLAG_DONT_VERIFY, SLGP_RAWPATH,
        },
    },
};

#[derive(Debug, Clone, Eq, PartialEq)]
pub struct App {
    pub name: String,
    pub path: String,
    pub icon: String,
}

pub fn folder(id: GUID) -> Option<PathBuf> {
    unsafe {
        let path = SHGetKnownFolderPath(&id, KF_FLAG_DONT_VERIFY, None).ok()?;
        let result = path.to_string().ok().map(PathBuf::from);
        CoTaskMemFree(Some(path.0.cast()));
        result.filter(|p| p.is_absolute())
    }
}

fn extension(path: &Path) -> String {
    path.extension()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase()
}

fn local(path: &Path) -> bool {
    crate::shell::local(path)
        && path
            .to_str()
            .is_some_and(|s| s.as_bytes().get(1) == Some(&b':') && !s.contains('\0'))
}

// Never call IShellLink::Resolve here. Validation must not prompt or rewrite the user's shortcut.
fn link_target(path: &Path) -> windows::core::Result<PathBuf> {
    unsafe {
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        link.cast::<IPersistFile>()?
            .Load(&HSTRING::from(path.as_os_str()), STGM_READ)?;
        let mut buf = vec![0u16; 32768];
        link.GetPath(&mut buf, std::ptr::null_mut(), SLGP_RAWPATH.0 as u32)?;
        let end = buf.iter().position(|&b| b == 0).unwrap_or(buf.len());
        let mut target = String::from_utf16_lossy(&buf[..end]);
        if target.contains('%') {
            let len = ExpandEnvironmentStringsW(&HSTRING::from(&target), Some(&mut buf)) as usize;
            if len > 0 && len <= buf.len() {
                target = String::from_utf16_lossy(&buf[..len - 1]);
            }
        }
        Ok(target.into())
    }
}

pub fn shortcut(path: &Path) -> Option<PathBuf> {
    link_target(path).ok().filter(|target| local(target))
}

pub fn launchable(path: &Path) -> bool {
    if !local(path) {
        return false;
    }
    let Ok(meta) = path.metadata() else {
        return false;
    };
    if meta.is_dir() || extension(path) != "lnk" {
        return true;
    }
    // Valid MSI and virtual-shell shortcuts can have no filesystem target.
    link_target(path)
        .is_ok_and(|target| target.as_os_str().is_empty() || (local(&target) && target.exists()))
}

pub fn app(path: &Path, directory: bool) -> Option<App> {
    let label = if !directory && matches!(extension(path).as_str(), "lnk" | "url" | "appref-ms") {
        path.file_stem()
    } else {
        path.file_name()
    };
    let name = label.unwrap_or(path.as_os_str()).to_str()?.to_owned();
    let path = path.to_str()?.to_owned();
    Some(App {
        name,
        icon: path.clone(),
        path,
    })
}

const BUILT_INS: [(&str, &str); 4] = [
    ("tia-v21.1", "博图 V21.1"),
    ("wincc", "西门子 WinCC"),
    ("orca", "Orca"),
    ("chrome", "Chrome"),
];

fn installed(id: &str) -> Option<PathBuf> {
    let (names, program): (&[&str], &str) = match id {
        "tia-v21.1" => (
            &["TIA Portal V21.1.lnk"],
            r"Siemens Automation\TIA Portal V21.1.lnk",
        ),
        "wincc" => (
            &["SIMATIC WinCC Explorer.lnk", "WinCC Explorer.lnk"],
            r"Siemens Automation\SIMATIC\WINCC\WinCC Explorer.lnk",
        ),
        "orca" => (&["Orca.lnk"], "Orca.lnk"),
        "chrome" => (&["Google Chrome.lnk", "Chrome.lnk"], "Google Chrome.lnk"),
        _ => return None,
    };
    let desktop = [FOLDERID_Desktop, FOLDERID_PublicDesktop]
        .into_iter()
        .filter_map(folder)
        .flat_map(|dir| names.iter().map(move |name| dir.join(name)));
    let menu = [FOLDERID_CommonPrograms, FOLDERID_Programs]
        .into_iter()
        .filter_map(folder)
        .map(|dir| dir.join(program));
    if let Some(link) = desktop.chain(menu).find(|p| launchable(p) && p.is_file()) {
        return Some(link);
    }
    let (relative, roots): (&str, &[GUID]) = match id {
        "tia-v21.1" => (
            r"Siemens\Automation\Portal V21.1\Bin\Siemens.Automation.Portal.exe",
            &[FOLDERID_ProgramFiles],
        ),
        "wincc" => (
            r"Siemens\WinCC\bin\WinCCExplorer.exe",
            &[FOLDERID_ProgramFilesX86, FOLDERID_ProgramFiles],
        ),
        "orca" => (r"Programs\orca\Orca.exe", &[FOLDERID_LocalAppData]),
        "chrome" => (
            r"Google\Chrome\Application\chrome.exe",
            &[
                FOLDERID_ProgramFiles,
                FOLDERID_ProgramFilesX86,
                FOLDERID_LocalAppData,
            ],
        ),
        _ => return None,
    };
    roots
        .iter()
        .filter_map(|&root| folder(root))
        .map(|dir| dir.join(relative))
        .find(|p| p.is_file())
}

fn built_ins(find: impl Fn(&str) -> Option<PathBuf>) -> Vec<Value> {
    BUILT_INS
        .iter()
        .filter_map(|&(id, name)| {
            let path = find(id)?;
            Some(json!({"BuiltInId":id,"DisplayName":name,"Path":path}))
        })
        .collect()
}

pub fn default_entries(allow_generic: bool) -> Vec<Value> {
    let mut apps = built_ins(installed);
    if allow_generic && apps.is_empty() {
        for (id, exe, name) in [
            (FOLDERID_Windows, "explorer.exe", "文件资源管理器"),
            (FOLDERID_System, "notepad.exe", "记事本"),
        ] {
            if let Some(path) = folder(id).map(|p| p.join(exe)).filter(|p| p.is_file()) {
                apps.push(json!({"DisplayName":name,"Path":path}));
            }
        }
    }
    apps
}

fn local_path(value: &Value) -> Option<&Path> {
    let s = value.as_str()?.trim();
    // Avoid remote lookups and device paths while reading an old machine's settings.
    let p = Path::new(s);
    local(p).then_some(p)
}

// Keep original indices for repair/removal and skip invalid entries when reordering the visible Dock.
pub fn resolve(entries: &[Value]) -> Vec<Option<App>> {
    let mut seen = HashSet::new();
    let mut ids = HashSet::new();
    entries
        .iter()
        .map(|entry| {
            let id = entry["BuiltInId"]
                .as_str()
                .unwrap_or("")
                .trim()
                .to_ascii_lowercase();
            if ids.contains(&id) {
                return None;
            }
            let path = local_path(&entry["Path"])
                .filter(|p| launchable(p))
                .map(Path::to_owned)
                .or_else(|| installed(&id))?;
            let mut item = app(&path, path.is_dir())?;
            if !seen.insert(item.path.replace('/', "\\").to_lowercase()) {
                return None;
            }
            if !id.is_empty() {
                ids.insert(id);
            }
            if let Some(name) = entry["DisplayName"]
                .as_str()
                .map(str::trim)
                .filter(|s| !s.is_empty() && !s.contains('\0'))
            {
                item.name = name.to_owned();
            }
            if let Some(icon) = local_path(&entry["IconPath"]).filter(|p| {
                matches!(
                    extension(p).as_str(),
                    "ico" | "png" | "jpg" | "jpeg" | "bmp"
                ) && p.is_file()
            }) {
                item.icon = icon.to_string_lossy().into_owned();
            }
            Some(item)
        })
        .collect()
}

pub fn import(entries: &[Value]) -> Vec<App> {
    resolve(entries).into_iter().flatten().collect()
}

pub fn config(path: &Path) -> Option<Value> {
    parse_config(&fs::read(path).ok()?)
}

pub fn parse_config(bytes: &[u8]) -> Option<Value> {
    let text = std::str::from_utf8(bytes).ok()?;
    let root: Value = serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()?;
    (root.is_object() && (root["PinnedApps"].is_null() || root["PinnedApps"].is_array()))
        .then_some(root)
}

pub fn pins(settings: &Value) -> Vec<App> {
    // null selects the defaults. An empty array is an intentional empty Dock.
    match settings["PinnedApps"].as_array() {
        Some(entries) => import(entries),
        None => import(&default_entries(true)),
    }
}

fn visible(name: &str, attributes: u32) -> bool {
    !name.eq_ignore_ascii_case("desktop.ini")
        && !name.starts_with("~$")
        && attributes & (FILE_ATTRIBUTE_HIDDEN.0 | FILE_ATTRIBUTE_SYSTEM.0) == 0
}

pub fn desktop() -> Vec<App> {
    let mut apps = Vec::new();
    let mut shortcuts = HashSet::new();
    let mut dirs = HashSet::new();
    for dir in [FOLDERID_Desktop, FOLDERID_PublicDesktop]
        .into_iter()
        .filter_map(folder)
    {
        if !dirs.insert(dir.to_string_lossy().to_lowercase()) {
            continue;
        }
        let Ok(entries) = fs::read_dir(dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let Ok(meta) = entry.metadata() else { continue };
            if !visible(&entry.file_name().to_string_lossy(), meta.file_attributes()) {
                continue;
            }
            let path = entry.path();
            let Some(item) = app(&path, meta.is_dir()) else {
                continue;
            };
            // Prefer a user's own shortcuts over identical public shortcuts, never over documents.
            if !meta.is_dir()
                && matches!(
                    extension(&path).as_str(),
                    "lnk" | "exe" | "appref-ms" | "bat" | "cmd" | "msc"
                )
                && !shortcuts.insert(item.name.to_lowercase())
            {
                continue;
            }
            apps.push(item);
        }
    }
    apps.sort_by_cached_key(|item| item.name.to_lowercase());
    apps
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn default_rows_keep_their_ids_and_order_even_when_some_apps_are_missing() {
        let rows = built_ins(|id| (id != "wincc").then(|| PathBuf::from(format!(r"C:\{id}.exe"))));
        assert_eq!(rows.len(), 3);
        assert_eq!(rows[0]["BuiltInId"], "tia-v21.1");
        assert_eq!(rows[1]["BuiltInId"], "orca");
        assert_eq!(rows[2]["BuiltInId"], "chrome");
        assert!(built_ins(|_| None).is_empty());
    }

    #[test]
    fn broken_local_shortcuts_do_not_render_but_recover_when_the_target_returns() {
        use windows::Win32::System::Com::{
            CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED,
        };
        let root = std::env::temp_dir().join(format!("qingdesk-shortcut-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        let file = root.join("示例.txt");
        let link = root.join("示例.lnk");
        fs::write(&file, b"demo").unwrap();
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().unwrap();
            let shell: IShellLinkW =
                CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER).unwrap();
            shell.SetPath(&HSTRING::from(file.as_os_str())).unwrap();
            shell
                .cast::<IPersistFile>()
                .unwrap()
                .Save(&HSTRING::from(link.as_os_str()), true)
                .unwrap();
        }
        let rows = [json!({"Path":link})];
        assert_eq!(shortcut(&link).as_deref(), Some(file.as_path()));
        assert_eq!(import(&rows).len(), 1);
        fs::remove_file(&file).unwrap();
        assert!(!launchable(&link));
        assert!(import(&rows).is_empty());
        fs::write(&file, b"restored").unwrap();
        assert!(launchable(&link));
        fs::write(&link, b"damaged").unwrap();
        assert!(!launchable(&link));
        unsafe {
            CoUninitialize();
        }
        fs::remove_file(&file).unwrap();
        fs::remove_file(&link).unwrap();
        fs::remove_dir(root).unwrap();
    }

    #[test]
    fn import_respects_order_empty_lists_and_missing_icons() {
        assert!(import(&[]).is_empty());
        let exe = std::env::current_exe().unwrap();
        let dir = exe.parent().unwrap();
        let apps = import(&[
            Value::Null,
            json!({"Path":"cmd.exe"}),
            json!({"Path":exe, "DisplayName":"  测试  ", "IconPath":"missing.png"}),
            json!({"Path":exe, "DisplayName":"重复"}),
            json!({"Path":dir}),
        ]);
        assert_eq!(apps.len(), 2);
        assert_eq!(apps[0].name, "测试");
        assert_eq!(apps[0].icon, apps[0].path);
        assert_eq!(apps[1].path, dir.to_str().unwrap());
        assert!(local_path(&json!(r"\\server\share\file.exe")).is_none());
    }

    #[test]
    fn desktop_hides_metadata_and_only_strips_shortcut_extensions() {
        assert!(!visible("DESKTOP.INI", 0));
        assert!(!visible("~$work.xlsx", 0));
        assert!(!visible("secret", FILE_ATTRIBUTE_HIDDEN.0));
        assert!(!visible("system", FILE_ATTRIBUTE_SYSTEM.0));
        assert!(visible("设计图.dwg", 0));
        assert_eq!(
            app(Path::new("快捷方式.LNK"), false).unwrap().name,
            "快捷方式"
        );
        assert_eq!(app(Path::new("文档.pdf"), false).unwrap().name, "文档.pdf");
        assert_eq!(
            app(Path::new("文件夹.url"), true).unwrap().name,
            "文件夹.url"
        );
    }
}
