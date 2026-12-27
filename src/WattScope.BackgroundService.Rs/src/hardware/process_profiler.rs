use crate::models::*;
use std::collections::{HashMap, HashSet};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::ProcessStatus::{K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
use windows_sys::Win32::System::SystemInformation::{GetSystemInfo, SYSTEM_INFO};
use windows_sys::Win32::System::Threading::{
    GetProcessIoCounters, GetProcessTimes, OpenProcess, IO_COUNTERS,
    PROCESS_QUERY_LIMITED_INFORMATION,
};

const CPU_WEIGHT: f64 = 0.55;
const GPU_WEIGHT: f64 = 0.30;
const DISK_WEIGHT: f64 = 0.10;
const MEM_WEIGHT: f64 = 0.05;

const SYSTEM_PROCESS_NAMES: &[&str] = &[
    "idle",
    "system",
    "registry",
    "secure system",
    "memory compression",
    "smss",
    "csrss",
    "wininit",
    "services",
    "lsass",
    "fontdrvhost",
    "dwm",
    "wmiprvse",
    "audiodg",
];

struct PrevProc {
    name: String,
    cpu_100ns: u64,
    io_bytes: u64,
    sampled: Instant,
}

struct ProcMetric {
    pid: i32,
    name: String,
    is_system: bool,
    cpu_pct: f64,
    gpu_pct: f64,
    disk_bps: f64,
    mem_mb: f64,
}

pub struct AppEnergyProfiler {
    prev: HashMap<u32, PrevProc>,
    logical_cores: f64,
}

impl AppEnergyProfiler {
    pub fn new() -> Self {
        let mut si: SYSTEM_INFO = unsafe { std::mem::zeroed() };
        unsafe { GetSystemInfo(&mut si) };
        Self {
            prev: HashMap::new(),
            logical_cores: (si.dwNumberOfProcessors.max(1)) as f64,
        }
    }

    pub fn sample_processes(
        &mut self,
        breakdown: &PowerBreakdown,
        delta: Duration,
    ) -> AppAttributionResult {
        let total_pc_ac = breakdown.p_pc_ac_watts.max(0.0);
        let hours = delta.as_secs_f64().max(0.0) / 3600.0;
        let metrics = self.collect_metrics();

        if metrics.is_empty() || total_pc_ac <= 0.0 {
            return AppAttributionResult {
                timestamp_utc: breakdown.timestamp_utc.clone(),
                total_pc_ac_watts: total_pc_ac,
                apps: Vec::new(),
                system_background_watts: 0.0,
                unallocated_watts: total_pc_ac,
            };
        }

        let (p_cpu, p_gpu, p_disk, p_ram) = extract_subsystem_powers(breakdown);
        let tot_cpu: f64 = metrics.iter().map(|m| m.cpu_pct.max(0.0)).sum();
        let tot_gpu: f64 = metrics.iter().map(|m| m.gpu_pct.max(0.0)).sum();
        let tot_disk: f64 = metrics.iter().map(|m| m.disk_bps.max(0.0)).sum();
        let tot_mem: f64 = metrics.iter().map(|m| m.mem_mb.max(0.0)).sum();

        let mut user_rows: Vec<(ProcMetric, f64)> = Vec::with_capacity(metrics.len());
        let mut sys_bg = 0.0f64;
        let mut sum_apps = 0.0f64;

        for m in metrics {
            let mut w = 0.0;
            if tot_cpu > 0.0 && p_cpu > 0.0 {
                w += CPU_WEIGHT * (m.cpu_pct / tot_cpu) * p_cpu;
            }
            if tot_gpu > 0.0 && p_gpu > 0.0 {
                w += GPU_WEIGHT * (m.gpu_pct / tot_gpu) * p_gpu;
            }
            if tot_disk > 0.0 && p_disk > 0.0 {
                w += DISK_WEIGHT * (m.disk_bps / tot_disk) * p_disk;
            }
            if tot_mem > 0.0 && p_ram > 0.0 {
                w += MEM_WEIGHT * (m.mem_mb / tot_mem) * p_ram;
            }

            if m.is_system {
                sys_bg += w;
            } else {
                sum_apps += w;
                user_rows.push((m, w));
            }
        }

        let tot_attr = sum_apps + sys_bg;
        if tot_attr > total_pc_ac && tot_attr > 0.0 {
            let scale = total_pc_ac / tot_attr;
            sys_bg *= scale;
            sum_apps *= scale;
            for item in &mut user_rows {
                item.1 *= scale;
            }
        }

        let unallocated = (total_pc_ac - sum_apps - sys_bg).max(0.0);
        let mut apps: Vec<AppEnergySample> = user_rows
            .into_iter()
            .map(|(m, w)| AppEnergySample {
                timestamp_utc: breakdown.timestamp_utc.clone(),
                process_name: m.name,
                pid: m.pid,
                cpu_percent: m.cpu_pct,
                gpu_percent: m.gpu_pct,
                disk_bytes_per_sec: m.disk_bps,
                memory_mb: m.mem_mb,
                attributed_watts: w,
                energy_wh: w * hours,
            })
            .collect();

        apps.sort_by(|a, b| {
            b.attributed_watts
                .partial_cmp(&a.attributed_watts)
                .unwrap_or(std::cmp::Ordering::Equal)
                .then_with(|| {
                    b.cpu_percent
                        .partial_cmp(&a.cpu_percent)
                        .unwrap_or(std::cmp::Ordering::Equal)
                })
        });

        AppAttributionResult {
            timestamp_utc: breakdown.timestamp_utc.clone(),
            total_pc_ac_watts: total_pc_ac,
            apps,
            system_background_watts: sys_bg,
            unallocated_watts: unallocated,
        }
    }

    fn collect_metrics(&mut self) -> Vec<ProcMetric> {
        let now = Instant::now();
        let mut out = Vec::new();
        let mut seen = HashSet::new();

        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return out;
            }
            let mut entry: PROCESSENTRY32W = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;

            if Process32FirstW(snap, &mut entry) != 0 {
                loop {
                    let pid = entry.th32ProcessID;
                    seen.insert(pid);
                    let end = entry
                        .szExeFile
                        .iter()
                        .position(|&c| c == 0)
                        .unwrap_or(entry.szExeFile.len());
                    let raw_name = String::from_utf16_lossy(&entry.szExeFile[..end]);
                    let name = raw_name
                        .strip_suffix(".exe")
                        .or_else(|| raw_name.strip_suffix(".EXE"))
                        .unwrap_or(&raw_name)
                        .to_string();
                    let lower = name.to_ascii_lowercase();
                    let mut is_system = pid == 0
                        || pid == 4
                        || SYSTEM_PROCESS_NAMES.iter().any(|&s| s == lower);

                    let mut cpu_pct = 0.0;
                    let mut disk_bps = 0.0;
                    let mut mem_mb = 0.0;

                    if pid > 4 {
                        let hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
                        if !hp.is_null() {
                            let mut pmc: PROCESS_MEMORY_COUNTERS = std::mem::zeroed();
                            pmc.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
                            if K32GetProcessMemoryInfo(hp, &mut pmc, pmc.cb) != 0 {
                                mem_mb = pmc.WorkingSetSize as f64 / (1024.0 * 1024.0);
                            }

                            let mut io: IO_COUNTERS = std::mem::zeroed();
                            let io_bytes = if GetProcessIoCounters(hp, &mut io) != 0 {
                                io.ReadTransferCount.saturating_add(io.WriteTransferCount)
                            } else {
                                0
                            };

                            let (mut ct, mut et, mut kt, mut ut): (FILETIME, FILETIME, FILETIME, FILETIME) =
                                std::mem::zeroed();
                            if GetProcessTimes(hp, &mut ct, &mut et, &mut kt, &mut ut) != 0 {
                                let cpu_100ns = ft_to_u64(kt).saturating_add(ft_to_u64(ut));
                                if let Some(prev) = self.prev.get(&pid) {
                                    if prev.name == name {
                                        let elapsed = now.duration_since(prev.sampled).as_secs_f64().max(0.05);
                                        let d_cpu_sec =
                                            cpu_100ns.saturating_sub(prev.cpu_100ns) as f64 * 1e-7;
                                        cpu_pct = (d_cpu_sec / (elapsed * self.logical_cores) * 100.0)
                                            .clamp(0.0, 100.0);
                                        if io_bytes >= prev.io_bytes {
                                            disk_bps = (io_bytes - prev.io_bytes) as f64 / elapsed;
                                        }
                                    }
                                }
                                self.prev.insert(
                                    pid,
                                    PrevProc {
                                        name: name.clone(),
                                        cpu_100ns,
                                        io_bytes,
                                        sampled: now,
                                    },
                                );
                            } else {
                                is_system = true;
                            }
                            CloseHandle(hp);
                        } else {
                            is_system = true;
                        }
                    }

                    out.push(ProcMetric {
                        pid: pid as i32,
                        name,
                        is_system,
                        cpu_pct,
                        gpu_pct: 0.0,
                        disk_bps,
                        mem_mb,
                    });

                    if Process32NextW(snap, &mut entry) == 0 {
                        break;
                    }
                }
            }
            CloseHandle(snap);
        }

        self.prev.retain(|pid, _| seen.contains(pid));
        out
    }
}

fn ft_to_u64(ft: FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

fn extract_subsystem_powers(bd: &PowerBreakdown) -> (f64, f64, f64, f64) {
    let excluded: HashSet<String> = bd
        .excluded_sensor_ids
        .iter()
        .map(|s| s.to_ascii_lowercase())
        .collect();
    let (mut cpu_pkg, mut cpu_sub, mut gpu_board, mut gpu_sub, mut disk, mut ram) =
        (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
    let (mut has_cpu_pkg, mut has_gpu_board) = (false, false);

    for s in &bd.component_samples {
        if excluded.contains(&s.sensor_id.to_ascii_lowercase()) {
            continue;
        }
        let Some(w) = s.power_watts.filter(|v| v.is_finite() && *v >= 0.0) else {
            continue;
        };
        match s.category {
            category::CPU_PACKAGE => {
                cpu_pkg += w;
                has_cpu_pkg = true;
            }
            category::CPU_CORE | category::CPU_UNCORE | category::CPU_IGPU => cpu_sub += w,
            category::GPU_BOARD => {
                gpu_board += w;
                has_gpu_board = true;
            }
            category::GPU_CORE | category::GPU_VRAM => gpu_sub += w,
            category::STORAGE_NVME
            | category::STORAGE_SATA_SSD
            | category::STORAGE_HDD
            | category::STORAGE_EXTERNAL => disk += w,
            category::CPU_DRAM | category::RAM => ram += w,
            _ => {}
        }
    }

    (
        if has_cpu_pkg { cpu_pkg } else { cpu_sub },
        if has_gpu_board { gpu_board } else { gpu_sub },
        disk,
        ram,
    )
}
