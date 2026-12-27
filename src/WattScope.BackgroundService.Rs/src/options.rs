use crate::models::{BACKGROUND_HOST_MUTEX_NAME, WINDOWS_SERVICE_NAME};
use chrono::Utc;
use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, HANDLE};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::System::ProcessStatus::{K32EmptyWorkingSet, K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
use windows_sys::Win32::System::Services::{
    CloseServiceHandle, OpenSCManagerW, OpenServiceW, QueryServiceStatus, SC_MANAGER_CONNECT,
    SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START_PENDING, SERVICE_STATUS,
};
use windows_sys::Win32::System::Threading::{
    CreateMutexW, GetCurrentProcess, OpenProcessToken, ReleaseMutex, SetProcessWorkingSetSize,
    WaitForSingleObject,
};

#[allow(dead_code)]
#[derive(Debug, Clone)]
pub struct HostRuntimeOptions {
    pub is_service_mode: bool,
    pub is_portable: bool,
    pub is_elevated: bool,
    pub isolated_test: bool,
    pub pipe_name: String,
    pub data_directory: PathBuf,
    pub database_path: PathBuf,
    pub logs_directory: PathBuf,
    pub backups_directory: PathBuf,
    pub secrets_file_path: PathBuf,
    pub tariff_cache_path: PathBuf,
    pub calibration_file_path: PathBuf,
    pub clean_shutdown_marker_path: PathBuf,
    pub runtime_state_path: PathBuf,
}

impl HostRuntimeOptions {
    pub fn parse(args: &[String], is_windows_service_override: Option<bool>) -> Self {
        let mut force_user_mode = false;
        let mut force_service_mode = false;
        let mut force_portable = false;
        let mut isolated_test = false;
        let mut explicit_data_dir: Option<String> = None;
        let mut pipe_name = crate::models::TELEMETRY_PIPE_NAME.to_string();

        let mut i = 0;
        while i < args.len() {
            let arg = &args[i];
            if arg.eq_ignore_ascii_case("--user-mode") {
                force_user_mode = true;
            } else if arg.eq_ignore_ascii_case("--service") {
                force_service_mode = true;
            } else if arg.eq_ignore_ascii_case("--portable") {
                force_portable = true;
            } else if arg.eq_ignore_ascii_case("--isolated") {
                isolated_test = true;
            } else if arg.eq_ignore_ascii_case("--pipe-name") && i + 1 < args.len() {
                i += 1;
                pipe_name = args[i].clone();
            } else if let Some(rest) = arg.strip_prefix("--pipe-name=") {
                pipe_name = rest.trim_matches('"').to_string();
            } else if arg.eq_ignore_ascii_case("--data-dir") && i + 1 < args.len() {
                i += 1;
                explicit_data_dir = Some(args[i].clone());
            } else if let Some(rest) = arg
                .strip_prefix("--data-dir=")
                .or_else(|| arg.strip_prefix("--DATA-DIR="))
            {
                explicit_data_dir = Some(rest.trim_matches('"').to_string());
            }
            i += 1;
        }

        let exe_dir = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(|d| d.to_path_buf()))
            .unwrap_or_else(|| PathBuf::from("."));

        let is_portable = force_portable || exe_dir.join("portable.flag").exists();
        let is_service_mode = if let Some(ov) = is_windows_service_override {
            ov
        } else if force_user_mode {
            false
        } else {
            force_service_mode
        };

        let program_data = std::env::var("ProgramData")
            .map(PathBuf::from)
            .unwrap_or_else(|_| PathBuf::from(r"C:\ProgramData"))
            .join("WattScope");

        let local_app_data = std::env::var("LOCALAPPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|_| program_data.clone())
            .join("WattScope");

        let data_directory = if let Some(dir) = explicit_data_dir.filter(|s| !s.trim().is_empty()) {
            PathBuf::from(dir)
        } else if is_portable {
            exe_dir.join("data")
        } else if is_service_mode || program_data.join("wattscope.db").exists() {
            program_data.clone()
        } else {
            local_app_data
        };

        let secrets_file_path = if is_service_mode {
            program_data.join("secrets.dat")
        } else {
            data_directory.join("user_secrets.dat")
        };

        Self {
            is_service_mode,
            is_portable,
            is_elevated: check_is_elevated(),
            isolated_test,
            pipe_name,
            database_path: data_directory.join("wattscope.db"),
            logs_directory: data_directory.join("logs"),
            backups_directory: data_directory.join("backups"),
            secrets_file_path,
            tariff_cache_path: data_directory.join("tariff-cache.json"),
            calibration_file_path: data_directory.join("calibration.json"),
            clean_shutdown_marker_path: data_directory.join("clean_shutdown.marker"),
            runtime_state_path: data_directory.join("runtime_state.json"),
            data_directory,
        }
    }

    pub fn collector_mode_label(&self) -> &'static str {
        if self.is_service_mode {
            "WindowsService"
        } else if self.is_portable {
            "Portable"
        } else {
            "UserMode"
        }
    }
}

pub fn to_wide_null(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
}

pub fn check_is_elevated() -> bool {
    unsafe {
        let mut token: HANDLE = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return false;
        }
        let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
        let mut ret_len: u32 = 0;
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            &mut elev as *mut _ as *mut _,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut ret_len,
        );
        CloseHandle(token);
        ok != 0 && elev.TokenIsElevated != 0
    }
}

pub fn is_windows_service_active_or_starting() -> bool {
    unsafe {
        let scm = OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT);
        if scm.is_null() {
            return false;
        }
        let name_w = to_wide_null(WINDOWS_SERVICE_NAME);
        let svc = OpenServiceW(scm, name_w.as_ptr(), SERVICE_QUERY_STATUS);
        if svc.is_null() {
            CloseServiceHandle(scm);
            return false;
        }
        let mut status: SERVICE_STATUS = std::mem::zeroed();
        let active = if QueryServiceStatus(svc, &mut status) != 0 {
            status.dwCurrentState == SERVICE_RUNNING || status.dwCurrentState == SERVICE_START_PENDING
        } else {
            false
        };
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
        active
    }
}

pub struct SingleInstanceMutexGuard {
    handle: HANDLE,
    owns: bool,
}

unsafe impl Send for SingleInstanceMutexGuard {}

impl SingleInstanceMutexGuard {
    pub fn try_acquire() -> Self {
        unsafe {
            let name_w = to_wide_null(BACKGROUND_HOST_MUTEX_NAME);
            let h = CreateMutexW(std::ptr::null(), 0, name_w.as_ptr());
            if h.is_null() {
                return Self {
                    handle: std::ptr::null_mut(),
                    owns: false,
                };
            }
            let already = GetLastError() == ERROR_ALREADY_EXISTS;
            let wait = WaitForSingleObject(h, 0);
            // WAIT_OBJECT_0 (0) or WAIT_ABANDONED (0x80)
            let owns = wait == 0 || wait == 0x80;
            if !owns && already {
                CloseHandle(h);
                return Self {
                    handle: std::ptr::null_mut(),
                    owns: false,
                };
            }
            Self { handle: h, owns }
        }
    }

    pub fn is_acquired(&self) -> bool {
        self.owns
    }
}

impl Drop for SingleInstanceMutexGuard {
    fn drop(&mut self) {
        unsafe {
            if !self.handle.is_null() {
                if self.owns {
                    ReleaseMutex(self.handle);
                }
                CloseHandle(self.handle);
                self.handle = std::ptr::null_mut();
            }
        }
    }
}

pub struct TrimStats {
    pub succeeded: bool,
    pub ws_before_bytes: usize,
    pub ws_after_bytes: usize,
    pub private_bytes: usize,
}

pub fn trim_working_set() -> TrimStats {
    unsafe {
        let proc = GetCurrentProcess();
        let mut before: PROCESS_MEMORY_COUNTERS = std::mem::zeroed();
        before.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        K32GetProcessMemoryInfo(proc, &mut before, before.cb);

        let mut ok = K32EmptyWorkingSet(proc) != 0;
        if !ok {
            ok = SetProcessWorkingSetSize(proc, usize::MAX, usize::MAX) != 0;
        }

        let mut after: PROCESS_MEMORY_COUNTERS = std::mem::zeroed();
        after.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        K32GetProcessMemoryInfo(proc, &mut after, after.cb);

        TrimStats {
            succeeded: ok,
            ws_before_bytes: before.WorkingSetSize,
            ws_after_bytes: after.WorkingSetSize,
            private_bytes: after.PagefileUsage,
        }
    }
}

// ---- Lightweight File Logger (zero Serilog overhead) ----

static LOG_DIR: OnceLock<Mutex<PathBuf>> = OnceLock::new();

pub fn init_logger(logs_dir: &Path) {
    let _ = fs::create_dir_all(logs_dir);
    let _ = LOG_DIR.set(Mutex::new(logs_dir.to_path_buf()));
}

pub fn log_line(level: &str, msg: &str) {
    let now = Utc::now();
    let ts = now.format("%Y-%m-%d %H:%M:%S%.3f +00:00");
    let line = format!("[{ts}] [{level}] {msg}\r\n");

    if let Some(m) = LOG_DIR.get() {
        if let Ok(dir) = m.lock() {
            let fname = format!("wattscope-service-{}.log", now.format("%Y%m%d"));
            let path = dir.join(fname);
            if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&path) {
                let _ = f.write_all(line.as_bytes());
            }
        }
    }
}

#[macro_export]
macro_rules! log_info {
    ($($arg:tt)*) => {
        $crate::options::log_line("INF", &format!($($arg)*))
    };
}

#[macro_export]
macro_rules! log_warn {
    ($($arg:tt)*) => {
        $crate::options::log_line("WRN", &format!($($arg)*))
    };
}

#[macro_export]
macro_rules! log_err {
    ($($arg:tt)*) => {
        $crate::options::log_line("ERR", &format!($($arg)*))
    };
}
