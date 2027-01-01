use crate::{apps, settings};
use serde_json::{json, Value};
use std::{
    ffi::c_void,
    mem::size_of,
    panic::{catch_unwind, AssertUnwindSafe},
    path::PathBuf,
    ptr::{null, null_mut},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};
use windows::{
    core::{w, BSTR, HSTRING, PCWSTR},
    Win32::{
        Foundation::*,
        Networking::WinHttp::*,
        System::{
            Com::*,
            SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX},
            Threading::GetSystemTimes,
            Variant::*,
            Wmi::*,
        },
        UI::Shell::*,
    },
};

fn recent() -> Vec<PathBuf> {
    let Some(root) = apps::folder(FOLDERID_Recent) else {
        return vec![];
    };
    if root.to_string_lossy().starts_with(r"\\") {
        return vec![];
    }
    let mut files: Vec<_> = std::fs::read_dir(root)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|p| {
            p.path()
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("lnk"))
        })
        .filter_map(|p| Some((p.metadata().ok()?.modified().ok()?, p.path())))
        .collect();
    files.sort_unstable_by(|a, b| b.0.cmp(&a.0));
    let mut result: Vec<PathBuf> = vec![];
    for (_, p) in files.into_iter().take(120) {
        let Some(t) = apps::shortcut(&p) else {
            continue;
        };
        if !t.starts_with(std::env::temp_dir())
            && !result
                .iter()
                .any(|x| x.as_os_str().eq_ignore_ascii_case(t.as_os_str()))
            && t.is_dir()
        {
            result.push(t);
            if result.len() == 5 {
                break;
            }
        }
    }
    result
}

fn field(row: &IWbemClassObject, name: PCWSTR) -> Option<String> {
    unsafe {
        let mut v = VARIANT::default();
        row.Get(name, 0, &mut v, None, None).ok()?;
        let p = VariantToStringAlloc(&v);
        let _ = VariantClear(&mut v);
        let p = p.ok()?;
        let text = p.to_string().ok();
        CoTaskMemFree(Some(p.0.cast()));
        text
    }
}
fn sensor() -> Option<String> {
    const RPC_C_AUTHN_WINNT: u32 = 10;
    const RPC_C_AUTHZ_NONE: u32 = 0;
    // Limit the entire enumeration. Synchronous COM calls still run on a single worker.
    let deadline = Instant::now() + Duration::from_secs(2);
    unsafe {
        let locator: IWbemLocator =
            CoCreateInstance(&WbemLocator, None, CLSCTX_INPROC_SERVER).ok()?;
        let empty = BSTR::new();
        let mut best = (0, 0.0f64);
        for zone in [
            r"ROOT\LibreHardwareMonitor",
            r"ROOT\OpenHardwareMonitor",
            r"ROOT\CIMV2",
        ] {
            let thermal = zone.ends_with("CIMV2");
            if Instant::now() >= deadline || (thermal && best.0 >= 2) {
                break;
            }
            let Ok(service) = locator.ConnectServer(
                &BSTR::from(zone),
                &empty,
                &empty,
                &empty,
                WBEM_FLAG_CONNECT_USE_MAX_WAIT.0,
                &empty,
                None,
            ) else {
                continue;
            };
            if CoSetProxyBlanket(
                &service,
                RPC_C_AUTHN_WINNT,
                RPC_C_AUTHZ_NONE,
                PCWSTR::null(),
                RPC_C_AUTHN_LEVEL_CALL,
                RPC_C_IMP_LEVEL_IMPERSONATE,
                None,
                EOAC_NONE,
            )
            .is_err()
            {
                continue;
            }
            let query = if thermal {
                "SELECT HighPrecisionTemperature,Temperature FROM Win32_PerfRawData_Counters_ThermalZoneInformation"
            } else {
                "SELECT Identifier,Name,Value FROM Sensor WHERE SensorType='Temperature'"
            };
            if Instant::now() >= deadline {
                break;
            }
            let Ok(rows) = service.ExecQuery(
                &BSTR::from("WQL"),
                &BSTR::from(query),
                WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY,
                None,
            ) else {
                continue;
            };
            for _ in 0..100 {
                let mut row = [None];
                let mut n = 0;
                let wait = deadline
                    .saturating_duration_since(Instant::now())
                    .as_millis()
                    .min(500) as i32;
                if wait == 0 || rows.Next(wait, &mut row, &mut n).is_err() || n == 0 {
                    break;
                }
                let Some(r) = row[0].take() else { break };
                let num = |key| {
                    field(&r, key)
                        .and_then(|s| s.replace(',', ".").parse::<f64>().ok())
                        .unwrap_or(0.)
                };
                let (rank, temp) = if thermal {
                    let t = num(w!("HighPrecisionTemperature")) / 10. - 273.15;
                    (
                        1,
                        if t > 0. && t <= 125. {
                            t
                        } else {
                            num(w!("Temperature")) - 273.15
                        },
                    )
                } else {
                    let id = field(&r, w!("Identifier"))
                        .unwrap_or_default()
                        .to_lowercase();
                    let name = field(&r, w!("Name")).unwrap_or_default().to_lowercase();
                    let rank = if name.contains("distance") || name.contains("tjmax") {
                        0
                    } else if id.contains("cpu")
                        && ["package", "tdie", "tctl"].iter().any(|v| name.contains(v))
                    {
                        4
                    } else if id.contains("cpu") && (name.contains("core") || name == "cpu") {
                        3
                    } else if id.contains("gpu")
                        && matches!(name.as_str(), "gpu core" | "gpu temperature" | "gpu")
                    {
                        2
                    } else {
                        0
                    };
                    (rank, num(w!("Value")))
                };
                if temp > 0. && temp <= 125. && (rank, temp) > best {
                    best = (rank, temp)
                }
            }
            if best.0 >= 3 {
                break;
            }
        }
        let label = match best.0 {
            0 => return None,
            1 => "系统热区",
            2 => "GPU 温度",
            _ => "CPU 温度",
        };
        Some(format!("{label}  {:.0}°C", best.1))
    }
}

struct Http(*mut c_void);
impl Drop for Http {
    fn drop(&mut self) {
        unsafe {
            let _ = WinHttpCloseHandle(self.0);
        }
    }
}
fn request(host: &str, path: &str) -> Option<Value> {
    let handle = |p: *mut c_void| (!p.is_null()).then(|| Http(p));
    unsafe {
        let session = handle(WinHttpOpen(
            w!("QingDesk/0.2"),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            PCWSTR::null(),
            PCWSTR::null(),
            0,
        ))?;
        WinHttpSetTimeouts(session.0, 5000, 5000, 5000, 8000).ok()?;
        let conn = handle(WinHttpConnect(session.0, &HSTRING::from(host), 443, 0))?;
        let req = handle(WinHttpOpenRequest(
            conn.0,
            w!("GET"),
            &HSTRING::from(path),
            PCWSTR::null(),
            PCWSTR::null(),
            null(),
            WINHTTP_FLAG_SECURE,
        ))?;
        WinHttpSendRequest(req.0, None, None, 0, 0, 0).ok()?;
        WinHttpReceiveResponse(req.0, null_mut()).ok()?;
        let mut data = vec![];
        let mut buf = [0u8; 8192];
        while data.len() < 1024 * 1024 {
            let mut n = 0;
            WinHttpReadData(req.0, buf.as_mut_ptr().cast(), buf.len() as u32, &mut n).ok()?;
            if n == 0 {
                return serde_json::from_slice(&data).ok();
            }
            data.extend_from_slice(&buf[..n as usize]);
        }
        None
    }
}
pub fn search(name: &str) -> Vec<Value> {
    let encoded: String = name
        .bytes()
        .take(200)
        .map(|v| format!("%{v:02X}"))
        .collect();
    request(
        "geocoding-api.open-meteo.com",
        &format!("/v1/search?name={encoded}&count=10&language=zh&format=json"),
    )
    .and_then(|x| x["results"].as_array().cloned())
    .unwrap_or_default()
    .into_iter()
    .filter(|v| v["name"].is_string() && v["latitude"].is_number() && v["longitude"].is_number())
    .collect()
}
pub fn city(data: &Value) -> (String, f64, f64) {
    (
        data["WeatherCity"].as_str().unwrap_or("北京").into(),
        data["WeatherLat"].as_f64().unwrap_or(39.9042),
        data["WeatherLon"].as_f64().unwrap_or(116.4074),
    )
}
fn condition(code: i64) -> &'static str {
    match code {
        0 => "晴",
        1 => "晴间多云",
        2 => "多云",
        3 => "阴",
        45 | 48 => "雾",
        51..=57 => "毛毛雨",
        61 => "小雨",
        63 => "中雨",
        65 => "大雨",
        66 | 67 => "冻雨",
        71..=77 | 85 | 86 => "降雪",
        80..=82 => "阵雨",
        95..=99 => "雷阵雨",
        _ => "天气",
    }
}
fn weather((name, lat, lon): (String, f64, f64)) -> Option<Value> {
    let result=request("api.open-meteo.com",&format!("/v1/forecast?latitude={lat:.4}&longitude={lon:.4}&current=temperature_2m,apparent_temperature,is_day,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1"))?;
    let c = &result["current"];
    let d = &result["daily"];
    let code = c["weather_code"].as_i64()?;
    let data = json!({"City":name,"Latitude":lat,"Longitude":lon,"ConditionText":condition(code),"WeatherCode":code,
        "TemperatureC":c["temperature_2m"].as_f64()?,"ApparentTempC":c["apparent_temperature"].as_f64()?,
        "HighTempC":d["temperature_2m_max"][0].as_f64()?,"LowTempC":d["temperature_2m_min"][0].as_f64()?,
        "IsDay":c["is_day"]==1,"UpdatedAt":chrono::Local::now().to_rfc3339()});
    let _ = settings::write(
        &settings::root().join("weather_cache.json"),
        data.to_string().as_bytes(),
    );
    Some(data)
}
fn times() -> Option<(u64, u64)> {
    let (mut idle, mut kernel, mut user) = (
        FILETIME::default(),
        FILETIME::default(),
        FILETIME::default(),
    );
    unsafe {
        GetSystemTimes(Some(&mut idle), Some(&mut kernel), Some(&mut user)).ok()?;
    }
    let n = |v: FILETIME| ((v.dwHighDateTime as u64) << 32) | v.dwLowDateTime as u64;
    Some((n(idle), n(kernel) + n(user)))
}
fn usage(old: (u64, u64), now: (u64, u64)) -> Option<u32> {
    let total = now.1.checked_sub(old.1)?;
    let idle = now.0.checked_sub(old.0)?;
    Some(
        (total
            .checked_sub(idle)?
            .saturating_mul(100)
            .checked_div(total)?) as u32,
    )
}

enum Data {
    Recent(Vec<PathBuf>),
    Temp(Option<String>),
    Weather(Option<Value>),
    Cities(Vec<Value>),
    Failed(usize),
}
const RETRY: Duration = Duration::from_secs(20);
const WEATHER_INTERVAL: Duration = Duration::from_secs(900);
const SENSOR_INTERVAL: Duration = Duration::from_secs(30);
const SENSOR_RETRY: Duration = Duration::from_secs(60);
const SENSOR_MAX_RETRY: Duration = Duration::from_secs(900);
pub struct Feeds {
    pub cpu: Vec<u32>,
    pub ram: u32,
    pub ram_used: String,
    pub temp: Option<String>,
    pub folders: Vec<PathBuf>,
    pub weather: Value,
    pub cities: Option<Vec<Value>>,
    tx: mpsc::Sender<Data>,
    rx: Receiver<Data>,
    last: Option<(u64, u64)>,
    due: [Instant; 3],
    weather_retry: Duration,
    sensor_retry: Duration,
    active: [bool; 4],
    sample: Instant,
}
impl Feeds {
    pub fn new() -> Self {
        let root = settings::root();
        let weather = [root.clone(), root.with_file_name("QingDesk")]
            .into_iter()
            .find_map(|dir| {
                let text = std::fs::read_to_string(dir.join("weather_cache.json")).ok()?;
                serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()
            })
            .unwrap_or_default();
        Self::with_weather(weather)
    }
    fn with_weather(weather: Value) -> Self {
        let (tx, rx) = mpsc::channel();
        Self {
            cpu: vec![],
            ram: 0,
            ram_used: String::new(),
            temp: None,
            folders: vec![],
            weather,
            cities: None,
            tx,
            rx,
            last: times(),
            due: [Instant::now(); 3],
            weather_retry: RETRY,
            sensor_retry: SENSOR_RETRY,
            active: [false; 4],
            sample: Instant::now(),
        }
    }
    pub fn refresh(&mut self) {
        self.sample = Instant::now();
        self.due = [self.sample; 3];
        self.sensor_retry = SENSOR_RETRY;
        self.weather_retry = RETRY;
    }
    pub fn resume(&mut self) {
        self.last = times();
        self.refresh();
    }
    pub fn reset_weather(&mut self) {
        self.weather = Value::Null;
        self.due[2] = Instant::now();
        self.weather_retry = RETRY;
    }
    fn spawn(&mut self, i: usize, job: impl FnOnce() -> Data + Send + 'static) {
        if self.active[i] {
            return;
        }
        let tx = self.tx.clone();
        self.active[i] = true;
        if std::thread::Builder::new()
            .spawn(move || unsafe {
                let init = CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok();
                let data = catch_unwind(AssertUnwindSafe(job)).unwrap_or(Data::Failed(i));
                if init {
                    CoUninitialize();
                }
                let _ = tx.send(data);
            })
            .is_err()
        {
            let _ = self.tx.send(Data::Failed(i));
        }
    }
    pub fn find(&mut self, name: String) {
        self.spawn(3, move || Data::Cities(search(&name)))
    }
    // The first three windows in panels::KEYS are weather, recent folders and hardware.
    pub fn tick(&mut self, config: &Value) -> [bool; 3] {
        let now = Instant::now();
        let mut changed = [false; 3];
        let city = city(config);
        let current_city =
            |w: &Value| w["City"] == city.0 && w["Latitude"] == city.1 && w["Longitude"] == city.2;
        if !self.weather.is_null() && !current_city(&self.weather) {
            self.reset_weather();
            changed[0] = true;
        }
        while let Ok(data) = self.rx.try_recv() {
            match data {
                Data::Recent(paths) => {
                    self.active[0] = false;
                    changed[1] |= self.folders != paths;
                    self.folders = paths
                }
                Data::Temp(Some(t)) => {
                    self.active[1] = false;
                    self.due[1] = now + SENSOR_INTERVAL;
                    self.sensor_retry = SENSOR_RETRY;
                    changed[2] |= self.temp.as_ref() != Some(&t);
                    self.temp = Some(t);
                }
                Data::Temp(None) | Data::Failed(1) => {
                    self.active[1] = false;
                    self.due[1] = now + self.sensor_retry;
                    self.sensor_retry = (self.sensor_retry * 2).min(SENSOR_MAX_RETRY);
                    changed[2] |= self.temp.take().is_some();
                }
                Data::Weather(Some(w)) => {
                    self.active[2] = false;
                    self.weather_retry = RETRY;
                    if current_city(&w) {
                        changed[0] |= self.weather != w;
                        self.weather = w
                    } else {
                        self.due[2] = now;
                    }
                }
                Data::Weather(None) | Data::Failed(2) => {
                    self.active[2] = false;
                    if self.weather.is_null() {
                        self.due[2] = self.due[2].min(now + self.weather_retry);
                        self.weather_retry = (self.weather_retry * 2).min(WEATHER_INTERVAL);
                    }
                }
                Data::Cities(list) => {
                    self.active[3] = false;
                    self.cities = Some(list)
                }
                Data::Failed(i) => {
                    self.active[i] = false;
                    if i == 3 {
                        self.cities = Some(vec![]);
                    }
                }
            }
        }
        let on = |key: &str| config["Widgets"][key]["Visible"] != false;
        if now >= self.due[0] && on("recentFolders") && !self.active[0] {
            self.spawn(0, || Data::Recent(recent()));
            self.due[0] = now + Duration::from_secs(25)
        }
        if now >= self.due[1] && on("hardware") && !self.active[1] {
            self.spawn(1, || Data::Temp(sensor()));
        }
        if now >= self.due[2] && on("weather") && !self.active[2] {
            self.spawn(2, move || Data::Weather(weather(city)));
            self.due[2] = now + WEATHER_INTERVAL
        }
        if now >= self.sample && on("hardware") {
            self.sample = now + Duration::from_millis(1800);
            let curr = times();
            if let Some(n) = self.last.zip(curr).and_then(|(a, b)| usage(a, b)) {
                changed[2] |= self.cpu.len() < 30 || self.cpu.iter().any(|&v| v != n);
                if self.cpu.len() >= 30 {
                    self.cpu.remove(0);
                }
                self.cpu.push(n)
            }
            self.last = curr;
            let mut m = MEMORYSTATUSEX {
                dwLength: size_of::<MEMORYSTATUSEX>() as u32,
                ..Default::default()
            };
            if unsafe { GlobalMemoryStatusEx(&mut m) }.is_ok() {
                let used = format!(
                    "{:.1} / {:.1} GB",
                    (m.ullTotalPhys - m.ullAvailPhys) as f64 / 1073741824.,
                    m.ullTotalPhys as f64 / 1073741824.
                );
                changed[2] |= self.ram != m.dwMemoryLoad || self.ram_used != used;
                self.ram = m.dwMemoryLoad;
                self.ram_used = used;
            }
        }
        changed
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn offline() -> Value {
        json!({"Widgets":{"hardware":{"Visible":false},"weather":{"Visible":false},"recentFolders":{"Visible":false}}})
    }
    #[test]
    fn each_feed_invalidates_only_its_own_widget_on_change() {
        let config = offline();
        let mut feeds = Feeds::with_weather(Value::Null);
        let (name, lat, lon) = city(&config);
        let weather = json!({"City":name,"Latitude":lat,"Longitude":lon});
        for i in 0..2 {
            feeds.tx.send(Data::Temp(Some("40°C".into()))).unwrap();
            assert_eq!(feeds.tick(&config), [false, false, i == 0]);
            feeds.tx.send(Data::Recent(vec!["test".into()])).unwrap();
            assert_eq!(feeds.tick(&config), [false, i == 0, false]);
            feeds.tx.send(Data::Weather(Some(weather.clone()))).unwrap();
            assert_eq!(feeds.tick(&config), [i == 0, false, false]);
        }
        let previous = feeds.due;
        feeds.reset_weather();
        assert_eq!(previous[..2], feeds.due[..2]);
    }
    #[test]
    fn missing_sensor_backs_off_until_success_or_resume() {
        let config = offline();
        let mut feeds = Feeds::with_weather(Value::Null);
        for seconds in [60, 120, 240, 480, 900, 900] {
            let now = Instant::now();
            feeds.active[1] = true;
            feeds.tx.send(Data::Temp(None)).unwrap();
            assert_eq!(feeds.tick(&config), [false; 3]);
            assert!(!feeds.active[1]);
            let interval = Duration::from_secs(seconds);
            assert!(feeds.due[1] >= now + interval);
            assert!(feeds.due[1] <= Instant::now() + interval);
        }
        let now = Instant::now();
        feeds.tx.send(Data::Temp(Some("40°C".into()))).unwrap();
        assert_eq!(feeds.tick(&config), [false, false, true]);
        assert!(feeds.due[1] >= now + SENSOR_INTERVAL);
        assert!(feeds.due[1] <= Instant::now() + SENSOR_INTERVAL);
        assert_eq!(feeds.sensor_retry, SENSOR_RETRY);
        feeds.tx.send(Data::Failed(1)).unwrap();
        assert_eq!(feeds.tick(&config), [false, false, true]);
        assert_eq!(feeds.sensor_retry, SENSOR_RETRY * 2);
        feeds.active[1] = true;
        feeds.resume();
        assert!(feeds.active[1]);
        assert!(feeds.due.iter().all(|due| *due <= Instant::now()));
        assert_eq!(feeds.sensor_retry, SENSOR_RETRY);
        assert_eq!(feeds.tick(&config), [false; 3]);
    }
    #[test]
    fn weather_retries_early_until_success_and_drops_old_city() {
        let config = offline();
        let mut feeds = Feeds::with_weather(Value::Null);
        for seconds in [20, 40, 80, 160, 320, 640, 900, 900] {
            let now = Instant::now();
            feeds.due[2] = now + WEATHER_INTERVAL;
            feeds.active[2] = true;
            feeds.tx.send(Data::Weather(None)).unwrap();
            feeds.tick(&config);
            let interval = Duration::from_secs(seconds);
            assert!(feeds.due[2] >= now + interval);
            assert!(feeds.due[2] <= Instant::now() + interval);
            assert!(!feeds.active[2]);
        }
        let (name, lat, lon) = city(&config);
        let data = json!({"City":name,"Latitude":lat,"Longitude":lon});
        feeds.tx.send(Data::Weather(Some(data.clone()))).unwrap();
        feeds.tick(&config);
        assert_eq!(feeds.weather_retry, RETRY);
        assert_eq!(feeds.weather, data);
        feeds
            .tx
            .send(Data::Weather(Some(json!({"City":"旧城市"}))))
            .unwrap();
        feeds.tick(&config);
        assert_eq!(feeds.weather, data);
        assert!(feeds.due[2] <= Instant::now());
    }
    #[test]
    fn worker_panic_releases_slot_and_next_refresh_can_run() {
        let config = offline();
        let mut feeds = Feeds::with_weather(Value::Null);
        let finish = |feeds: &mut Feeds| {
            let deadline = Instant::now() + Duration::from_secs(5);
            while feeds.active[1] && Instant::now() < deadline {
                feeds.tick(&config);
                std::thread::sleep(Duration::from_millis(5));
            }
            assert!(!feeds.active[1]);
        };
        feeds.spawn(1, || panic!("模拟温度读取失败"));
        finish(&mut feeds);
        feeds.spawn(1, || Data::Temp(Some("正常".into())));
        finish(&mut feeds);
        assert_eq!(feeds.temp.as_deref(), Some("正常"));
    }
    #[test]
    fn handles_counter_resets() {
        assert_eq!(usage((5, 12), (10, 32)), Some(75));
        assert_eq!(usage((3, 8), (5, 8)), None);
        assert_eq!(usage((7, 8), (2, 3)), None);
    }
    #[test]
    fn weather_codes() {
        assert_eq!(condition(95), "雷阵雨");
        assert_eq!(condition(65), "大雨");
        assert_eq!(condition(71), "降雪");
    }
}
