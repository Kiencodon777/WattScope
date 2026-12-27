use crate::models::*;
use crate::options::to_wide_null;
use chrono::{DateTime, Utc};
use std::collections::{HashMap, HashSet};
use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
};
use windows_sys::Win32::System::IO::DeviceIoControl;
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE,
    KEY_READ,
};
use windows_sys::Win32::System::SystemInformation::{
    GetSystemFirmwareTable, GetSystemInfo, GlobalMemoryStatusEx, MEMORYSTATUSEX, SYSTEM_INFO,
};

const RSMB_SIGNATURE: u32 = u32::from_be_bytes(*b"RSMB");
const IOCTL_STORAGE_QUERY_PROPERTY: u32 = 0x002D1400;

#[derive(Clone)]
struct DiskInfo {
    index: i32,
    model: String,
    category: i32,
    is_25_inch: bool,
}

#[derive(Clone, Default)]
struct StaticInventory {
    logical_cores: u32,
    dimm_count: u32,
    total_memory_gb: f64,
    memory_speed_mts: u32,
    ddr_generation: u32,
    motherboard_name: String,
    is_mobile: bool,
    non_gpu_pcie_count: u32,
    usb_hid_count: u32,
    disks: Vec<DiskInfo>,
}

pub struct NativeInventoryProvider {
    inv: StaticInventory,
}

impl NativeInventoryProvider {
    pub fn new() -> Self {
        Self {
            inv: StaticInventory::default(),
        }
    }

    pub fn initialize(&mut self) {
        self.inv = collect_static_inventory();
    }

    pub fn poll(
        &self,
        now_utc: DateTime<Utc>,
        ticks: i64,
        cpu_util_pct: f64,
        disk_busy: &HashMap<i32, f64>,
    ) -> Vec<TelemetrySample> {
        let now_iso = format_utc_rfc3339(now_utc);
        let mut samples = Vec::new();
        let mem_util = query_memory_utilization();

        // 1. RAM Estimation Sample
        if self.inv.dimm_count > 0 {
            let (p_base, p_dyn) = match self.inv.ddr_generation {
                3 => (1.5, 2.5),
                5 => (1.2, 2.8),
                _ => (1.0, 2.2),
            };
            let speed_factor = if self.inv.memory_speed_mts > 0 {
                (self.inv.memory_speed_mts as f64 / 3200.0).clamp(0.75, 1.5)
            } else {
                1.0
            };
            let ram_w = (self.inv.dimm_count as f64) * (p_base + p_dyn * speed_factor * mem_util);

            let mut extra = HashMap::new();
            extra.insert("dimm_count".into(), self.inv.dimm_count as f64);
            extra.insert("ddr_gen".into(), self.inv.ddr_generation as f64);
            extra.insert("ddr_generation".into(), self.inv.ddr_generation as f64);
            extra.insert("speed_mts".into(), self.inv.memory_speed_mts as f64);
            extra.insert("memory_speed_mts".into(), self.inv.memory_speed_mts as f64);
            extra.insert("memory_gb".into(), self.inv.total_memory_gb);
            extra.insert("mem_util".into(), round_n(mem_util, 4));
            extra.insert("memory_utilization_pct".into(), round_n(mem_util * 100.0, 1));
            extra.insert("cpu_utilization_pct".into(), round_n(cpu_util_pct, 1));

            samples.push(TelemetrySample {
                device_id: "inventory:ram".into(),
                component_id: "inventory:ram".into(),
                sensor_id: "inventory:ram:estimated_power".into(),
                sensor_name: format!(
                    "{}x DDR{} ({:.0} GB @ {} MT/s)",
                    self.inv.dimm_count,
                    self.inv.ddr_generation,
                    self.inv.total_memory_gb,
                    self.inv.memory_speed_mts
                ),
                provider: "NativeInventoryProvider".into(),
                category: category::RAM,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks: ticks,
                power_watts: Some(round_n(ram_w, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::COMPONENT,
                measurement_type: measurement_type::ESTIMATED,
                confidence: ConfidenceInfo::medium(
                    25.0,
                    format!(
                        "RAM model: {} DIMMs DDR{} ({p_base:.1}W idle + {p_dyn:.1}W*speed*util)",
                        self.inv.dimm_count, self.inv.ddr_generation
                    ),
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(format!(
                    "SMBIOS Type 17 ({} DIMMs, {:.1} GB, DDR{}-{})",
                    self.inv.dimm_count,
                    self.inv.total_memory_gb,
                    self.inv.ddr_generation,
                    self.inv.memory_speed_mts
                )),
                extra_metrics: Some(extra),
            });
        }

        // 2. Motherboard / Chipset / VRM (full k_vrm*(P_cpu+P_ram) added by estimator)
        let chipset_idle = if self.inv.is_mobile { 4.0 } else { 12.0 };
        let mut mb_extra = HashMap::new();
        mb_extra.insert("is_mobile".into(), if self.inv.is_mobile { 1.0 } else { 0.0 });
        mb_extra.insert("chipset_idle_watts".into(), chipset_idle);
        mb_extra.insert("active_pcie_non_gpu".into(), self.inv.non_gpu_pcie_count as f64);
        mb_extra.insert("pcie_non_gpu_count".into(), self.inv.non_gpu_pcie_count as f64);
        mb_extra.insert("cpu_utilization_pct".into(), round_n(cpu_util_pct, 1));
        mb_extra.insert("cpu_logical_cores".into(), self.inv.logical_cores as f64);

        samples.push(TelemetrySample {
            device_id: "inventory:motherboard".into(),
            component_id: "inventory:motherboard".into(),
            sensor_id: "inventory:motherboard:estimated_power".into(),
            sensor_name: if self.inv.motherboard_name.is_empty() {
                "Motherboard / Chipset".into()
            } else {
                self.inv.motherboard_name.clone()
            },
            provider: "NativeInventoryProvider".into(),
            category: category::MOTHERBOARD,
            timestamp_utc: now_iso.clone(),
            monotonic_ticks: ticks,
            power_watts: None,
            apparent_power_va: None,
            power_factor: None,
            voltage_volts: None,
            current_amps: None,
            cumulative_energy_wh: None,
            measurement_scope: scope::COMPONENT,
            measurement_type: measurement_type::ESTIMATED,
            confidence: ConfidenceInfo::low(
                30.0,
                format!(
                    "Chipset baseline ({chipset_idle:.0}W) + {} non-GPU PCIe slots (2W/slot) + k_vrm*(P_cpu+P_ram)",
                    self.inv.non_gpu_pcie_count
                ),
            ),
            sample_age: "00:00:00".into(),
            status: sensor_status::OK,
            calibration_version: "uncalibrated-v1".into(),
            diagnostic_detail: Some(format!(
                "SMBIOS BaseBoard '{}', FormFactor={}, NonGpuPCIe={}",
                self.inv.motherboard_name,
                if self.inv.is_mobile { "Mobile" } else { "Desktop" },
                self.inv.non_gpu_pcie_count
            )),
            extra_metrics: Some(mb_extra),
        });

        // 3. Storage Drives
        for disk in &self.inv.disks {
            let busy_pct = disk_busy.get(&disk.index).copied().unwrap_or(0.0).clamp(0.0, 100.0);
            let active_ratio = busy_pct / 100.0;
            let disk_w = match disk.category {
                category::STORAGE_NVME => (0.8 + 3.5 * active_ratio).min(6.5),
                category::STORAGE_SATA_SSD => 0.5 + 2.0 * active_ratio,
                category::STORAGE_EXTERNAL => 1.0 + 2.0 * active_ratio,
                _ => {
                    if disk.is_25_inch {
                        1.2 + 1.5 * active_ratio
                    } else {
                        4.5 + 3.0 * active_ratio
                    }
                }
            };

            let mut dextra = HashMap::new();
            dextra.insert("disk_index".into(), disk.index as f64);
            dextra.insert("active_ratio".into(), active_ratio);
            dextra.insert("disk_active_ratio".into(), active_ratio);
            dextra.insert("form_factor".into(), if disk.is_25_inch { 2.5 } else { 3.5 });

            samples.push(TelemetrySample {
                device_id: format!("inventory:disk:{}", disk.index),
                component_id: disk.model.clone(),
                sensor_id: format!("inventory:disk:{}:power", disk.index),
                sensor_name: disk.model.clone(),
                provider: "NativeInventoryProvider".into(),
                category: disk.category,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks: ticks,
                power_watts: Some(round_n(disk_w, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::COMPONENT,
                measurement_type: measurement_type::ESTIMATED,
                confidence: ConfidenceInfo::low(
                    30.0,
                    "Storage activity model using PhysicalDisk % Disk Time",
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(format!(
                    "PhysicalDrive{} ({}), Busy={busy_pct:.1}%",
                    disk.index, disk.model
                )),
                extra_metrics: Some(dextra),
            });
        }

        // 4. PSU-powered USB / HID Peripherals
        if self.inv.usb_hid_count > 0 {
            let extra_usb = self.inv.usb_hid_count.saturating_sub(2) as f64;
            let periph_w = 1.0 + extra_usb * 0.75;
            let mut pextra = HashMap::new();
            pextra.insert("usb_hid_count".into(), self.inv.usb_hid_count as f64);

            samples.push(TelemetrySample {
                device_id: "inventory:peripherals:usb".into(),
                component_id: "inventory:peripherals:usb".into(),
                sensor_id: "inventory:peripherals:usb:estimated_power".into(),
                sensor_name: format!("PSU-Powered USB/HID Peripherals ({} devices)", self.inv.usb_hid_count),
                provider: "NativeInventoryProvider".into(),
                category: category::PERIPHERAL_INTERNAL,
                timestamp_utc: now_iso,
                monotonic_ticks: ticks,
                power_watts: Some(round_n(periph_w, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::COMPONENT,
                measurement_type: measurement_type::ESTIMATED,
                confidence: ConfidenceInfo::low(
                    35.0,
                    format!("Base HID (1.0W) + {extra_usb:.0} additional USB HID/hub endpoints (0.75W avg)"),
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(format!(
                    "Enumerated {} unique USB/HID VID/PID endpoints from Registry",
                    self.inv.usb_hid_count
                )),
                extra_metrics: Some(pextra),
            });
        }

        samples
    }
}

fn query_memory_utilization() -> f64 {
    unsafe {
        let mut st: MEMORYSTATUSEX = std::mem::zeroed();
        st.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
        if GlobalMemoryStatusEx(&mut st) != 0 && st.ullTotalPhys > 0 {
            let used = st.ullTotalPhys.saturating_sub(st.ullAvailPhys) as f64;
            return (used / (st.ullTotalPhys as f64)).clamp(0.05, 1.0);
        }
    }
    0.25
}

fn collect_static_inventory() -> StaticInventory {
    let mut inv = StaticInventory::default();
    unsafe {
        let mut si: SYSTEM_INFO = std::mem::zeroed();
        GetSystemInfo(&mut si);
        inv.logical_cores = si.dwNumberOfProcessors.max(1);
    }

    // Parse SMBIOS (Type 2 BaseBoard, Type 3 Chassis, Type 17 Memory Device) — Zero WMI!
    parse_smbios(&mut inv);

    // Fallback memory total from GlobalMemoryStatusEx if SMBIOS unavailable
    if inv.dimm_count == 0 {
        unsafe {
            let mut st: MEMORYSTATUSEX = std::mem::zeroed();
            st.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
            if GlobalMemoryStatusEx(&mut st) != 0 && st.ullTotalPhys > 0 {
                inv.dimm_count = 2;
                inv.total_memory_gb = (st.ullTotalPhys as f64) / (1024.0 * 1024.0 * 1024.0);
                inv.ddr_generation = 4;
                inv.memory_speed_mts = 3200;
            }
        }
    }

    // Fallback baseboard name from Registry BIOS key if SMBIOS empty
    if inv.motherboard_name.is_empty() {
        let mfg = read_reg_sz(
            HKEY_LOCAL_MACHINE,
            r"HARDWARE\DESCRIPTION\System\BIOS",
            "BaseBoardManufacturer",
        )
        .unwrap_or_default();
        let prod = read_reg_sz(
            HKEY_LOCAL_MACHINE,
            r"HARDWARE\DESCRIPTION\System\BIOS",
            "BaseBoardProduct",
        )
        .unwrap_or_default();
        inv.motherboard_name = format!("{mfg} {prod}").trim().to_string();
    }

    inv.disks = enumerate_physical_drives();
    inv.non_gpu_pcie_count = count_registry_non_gpu_pcie();
    inv.usb_hid_count = count_registry_unique_hid();
    inv
}

fn parse_smbios(inv: &mut StaticInventory) {
    let buf = unsafe {
        let sz = GetSystemFirmwareTable(RSMB_SIGNATURE, 0, std::ptr::null_mut(), 0);
        if sz <= 8 {
            return;
        }
        let mut b = vec![0u8; sz as usize];
        let got = GetSystemFirmwareTable(RSMB_SIGNATURE, 0, b.as_mut_ptr(), sz);
        if got <= 8 {
            return;
        }
        b
    };

    // RawSMBIOSData header is 8 bytes: Used20CallingMethod(1), Major(1), Minor(1), DmiRevision(1), Length(4)
    let table = &buf[8..];
    let mut pos = 0usize;
    let mut total_mb: u64 = 0;
    let mut dimms: u32 = 0;
    let mut max_speed: u32 = 0;
    let mut ddr_gen: u32 = 4;

    while pos + 4 <= table.len() {
        let stype = table[pos];
        let slen = table[pos + 1] as usize;
        if slen < 4 || pos + slen > table.len() {
            break;
        }
        let struct_bytes = &table[pos..pos + slen];

        // Collect NUL-terminated string table right after formatted structure
        let mut strings: Vec<String> = Vec::new();
        let mut spos = pos + slen;
        while spos < table.len() {
            if table[spos] == 0 {
                if spos + 1 < table.len() && table[spos + 1] == 0 {
                    spos += 2;
                    break;
                }
                if strings.is_empty() {
                    spos += 1;
                    if spos < table.len() && table[spos] == 0 {
                        spos += 1;
                        break;
                    }
                    continue;
                }
                spos += 1;
                break;
            }
            let start = spos;
            while spos < table.len() && table[spos] != 0 {
                spos += 1;
            }
            strings.push(String::from_utf8_lossy(&table[start..spos]).trim().to_string());
            if spos < table.len() {
                spos += 1; // skip NUL
            }
            if spos < table.len() && table[spos] == 0 {
                spos += 1; // double-NUL terminator
                break;
            }
        }

        let get_str = |idx: u8| -> String {
            if idx == 0 {
                String::new()
            } else {
                strings.get((idx - 1) as usize).cloned().unwrap_or_default()
            }
        };

        match stype {
            2 if slen >= 6 => {
                // Baseboard Information
                let mfg = get_str(struct_bytes[4]);
                let prod = get_str(struct_bytes[5]);
                let combined = format!("{mfg} {prod}").trim().to_string();
                if !combined.is_empty() {
                    inv.motherboard_name = combined;
                }
            }
            3 if slen >= 6 => {
                // System Enclosure / Chassis Type (8=Portable, 9=Laptop, 10=Notebook, 14=SubNotebook, 31=Convertible, 32=Detachable)
                let chassis = struct_bytes[5] & 0x7F;
                if matches!(chassis, 8 | 9 | 10 | 14 | 31 | 32) {
                    inv.is_mobile = true;
                }
            }
            17 if slen >= 0x17 => {
                // Memory Device
                let size_raw = u16::from_le_bytes([struct_bytes[0x0C], struct_bytes[0x0D]]);
                let size_mb: u64 = if size_raw == 0 || size_raw == 0xFFFF {
                    0
                } else if size_raw == 0x7FFF && slen >= 0x20 {
                    u32::from_le_bytes([
                        struct_bytes[0x1C],
                        struct_bytes[0x1D],
                        struct_bytes[0x1E],
                        struct_bytes[0x1F],
                    ]) as u64
                } else if (size_raw & 0x8000) != 0 {
                    ((size_raw & 0x7FFF) as u64) / 1024
                } else {
                    size_raw as u64
                };

                if size_mb > 0 {
                    dimms += 1;
                    total_mb += size_mb;
                    let mem_type = struct_bytes[0x12];
                    let speed = u16::from_le_bytes([struct_bytes[0x15], struct_bytes[0x16]]) as u32;
                    let cfg_speed = if slen >= 0x22 {
                        u16::from_le_bytes([struct_bytes[0x20], struct_bytes[0x21]]) as u32
                    } else {
                        0
                    };
                    let eff_speed = if cfg_speed > 0 && cfg_speed != 0xFFFF {
                        cfg_speed
                    } else if speed != 0xFFFF {
                        speed
                    } else {
                        0
                    };
                    if eff_speed > max_speed {
                        max_speed = eff_speed;
                    }
                    ddr_gen = match mem_type {
                        24 => 3,
                        26 => 4,
                        34 | 35 => 5,
                        _ if eff_speed >= 4400 => 5,
                        _ if eff_speed > 0 && eff_speed <= 2133 => 3,
                        _ => 4,
                    };
                }
            }
            127 => break, // End-of-table
            _ => {}
        }

        pos = spos;
    }

    if dimms > 0 {
        inv.dimm_count = dimms;
        inv.total_memory_gb = (total_mb as f64) / 1024.0;
        inv.memory_speed_mts = max_speed;
        inv.ddr_generation = ddr_gen;
    }
}

#[repr(C)]
struct StoragePropertyQuery {
    property_id: u32,
    query_type: u32,
    additional_parameters: [u8; 4],
}

#[repr(C)]
struct DeviceSeekPenaltyDescriptor {
    version: u32,
    size: u32,
    incurs_seek_penalty: u8,
}

fn enumerate_physical_drives() -> Vec<DiskInfo> {
    let mut disks = Vec::new();
    for idx in 0..16 {
        let path = format!(r"\\.\PhysicalDrive{idx}");
        let w = to_wide_null(&path);
        let h = unsafe {
            CreateFileW(
                w.as_ptr(),
                0, // Metadata-only query: zero privileges needed, never wakes sleeping disks!
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                std::ptr::null(),
                OPEN_EXISTING,
                0,
                std::ptr::null_mut(),
            )
        };
        if h == INVALID_HANDLE_VALUE {
            continue;
        }

        let (model, bus_type) = query_storage_device_descriptor(h)
            .unwrap_or_else(|| (format!("Disk {idx}"), 0));
        let incurs_seek = query_seek_penalty(h);
        unsafe {
            CloseHandle(h);
        }

        let up = model.to_ascii_uppercase();
        let cat = if bus_type == 7 {
            category::STORAGE_EXTERNAL
        } else if bus_type == 17 || up.contains("NVME") {
            category::STORAGE_NVME
        } else if incurs_seek == Some(false) || up.contains("SSD") || up.contains("T253") {
            category::STORAGE_SATA_SSD
        } else {
            category::STORAGE_HDD
        };
        let is_25 = cat == category::STORAGE_HDD && up.contains("2.5");
        disks.push(DiskInfo {
            index: idx,
            model,
            category: cat,
            is_25_inch: is_25,
        });
    }
    disks
}

fn query_storage_device_descriptor(handle: windows_sys::Win32::Foundation::HANDLE) -> Option<(String, u32)> {
    let query = StoragePropertyQuery {
        property_id: 0, // StorageDeviceProperty
        query_type: 0,  // PropertyStandardQuery
        additional_parameters: [0; 4],
    };
    let mut buf = [0u8; 1024];
    let mut returned: u32 = 0;
    let ok = unsafe {
        DeviceIoControl(
            handle,
            IOCTL_STORAGE_QUERY_PROPERTY,
            &query as *const _ as *const _,
            std::mem::size_of::<StoragePropertyQuery>() as u32,
            buf.as_mut_ptr() as *mut _,
            buf.len() as u32,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 || (returned as usize) < 36 {
        return None;
    }

    let vendor_off = u32::from_le_bytes([buf[12], buf[13], buf[14], buf[15]]) as usize;
    let product_off = u32::from_le_bytes([buf[16], buf[17], buf[18], buf[19]]) as usize;
    let bus_type = u32::from_le_bytes([buf[28], buf[29], buf[30], buf[31]]);

    let read_cstr = |off: usize| -> String {
        if off == 0 || off >= returned as usize {
            return String::new();
        }
        let slice = &buf[off..returned as usize];
        let end = slice.iter().position(|&b| b == 0).unwrap_or(slice.len());
        String::from_utf8_lossy(&slice[..end]).trim().to_string()
    };

    let vendor = read_cstr(vendor_off);
    let product = read_cstr(product_off);
    let model = if !vendor.is_empty() && !product.to_ascii_lowercase().starts_with(&vendor.to_ascii_lowercase()) {
        format!("{vendor} {product}").trim().to_string()
    } else {
        product
    };
    Some((if model.is_empty() { "Storage Drive".into() } else { model }, bus_type))
}

fn query_seek_penalty(handle: windows_sys::Win32::Foundation::HANDLE) -> Option<bool> {
    let query = StoragePropertyQuery {
        property_id: 7, // StorageDeviceSeekPenaltyProperty
        query_type: 0,
        additional_parameters: [0; 4],
    };
    let mut desc = DeviceSeekPenaltyDescriptor {
        version: 0,
        size: 0,
        incurs_seek_penalty: 1,
    };
    let mut returned: u32 = 0;
    let ok = unsafe {
        DeviceIoControl(
            handle,
            IOCTL_STORAGE_QUERY_PROPERTY,
            &query as *const _ as *const _,
            std::mem::size_of::<StoragePropertyQuery>() as u32,
            &mut desc as *mut _ as *mut _,
            std::mem::size_of::<DeviceSeekPenaltyDescriptor>() as u32,
            &mut returned,
            std::ptr::null_mut(),
        )
    };
    if ok != 0 && returned as usize >= std::mem::size_of::<DeviceSeekPenaltyDescriptor>() {
        Some(desc.incurs_seek_penalty != 0)
    } else {
        None
    }
}

fn count_registry_non_gpu_pcie() -> u32 {
    let mut count = 0u32;
    let base = r"SYSTEM\CurrentControlSet\Enum\PCI";
    for dev_key in enum_subkeys(HKEY_LOCAL_MACHINE, base) {
        let dev_path = format!(r"{base}\{dev_key}");
        for inst_key in enum_subkeys(HKEY_LOCAL_MACHINE, &dev_path) {
            let inst_path = format!(r"{dev_path}\{inst_key}");
            if let Some(cls) = read_reg_sz(HKEY_LOCAL_MACHINE, &inst_path, "Class") {
                if !cls.eq_ignore_ascii_case("Display") && !cls.eq_ignore_ascii_case("System") {
                    count += 1;
                    if count >= 6 {
                        return count;
                    }
                }
            }
        }
    }
    count.min(16)
}

fn count_registry_unique_hid() -> u32 {
    let mut unique = HashSet::new();
    let base = r"SYSTEM\CurrentControlSet\Enum\HID";
    for dev_key in enum_subkeys(HKEY_LOCAL_MACHINE, base) {
        let up = dev_key.to_ascii_uppercase();
        if let Some(vid_idx) = up.find("VID_") {
            let slice = &up[vid_idx..];
            let cut = slice
                .find('&')
                .and_then(|first_amp| slice[first_amp + 1..].find('&').map(|s| first_amp + 1 + s))
                .unwrap_or(slice.len());
            unique.insert(slice[..cut].to_string());
        }
    }
    (unique.len() as u32).min(16)
}

pub fn enum_subkeys(root: HKEY, subkey: &str) -> Vec<String> {
    let mut out = Vec::new();
    let w = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(root, w.as_ptr(), 0, KEY_READ, &mut hkey) } != 0 {
        return out;
    }
    let mut idx: u32 = 0;
    let mut name_buf = [0u16; 256];
    loop {
        let mut len = name_buf.len() as u32;
        let rc = unsafe {
            RegEnumKeyExW(
                hkey,
                idx,
                name_buf.as_mut_ptr(),
                &mut len,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if rc != 0 {
            break;
        }
        out.push(String::from_utf16_lossy(&name_buf[..len as usize]));
        idx += 1;
    }
    unsafe {
        RegCloseKey(hkey);
    }
    out
}

pub fn read_reg_sz(root: HKEY, subkey: &str, value_name: &str) -> Option<String> {
    let sw = to_wide_null(subkey);
    let vw = to_wide_null(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(root, sw.as_ptr(), 0, KEY_READ, &mut hkey) } != 0 {
        return None;
    }
    let mut bytes: u32 = 0;
    let mut rtype: u32 = 0;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut rtype,
            std::ptr::null_mut(),
            &mut bytes,
        )
    };
    if rc != 0 || bytes < 2 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u16; (bytes as usize + 1) / 2];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut rtype,
            buf.as_mut_ptr() as *mut u8,
            &mut bytes,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc2 != 0 {
        return None;
    }
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    Some(String::from_utf16_lossy(&buf[..end]).trim().to_string())
}

pub fn read_reg_binary(root: HKEY, subkey: &str, value_name: &str) -> Option<Vec<u8>> {
    let sw = to_wide_null(subkey);
    let vw = to_wide_null(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(root, sw.as_ptr(), 0, KEY_READ, &mut hkey) } != 0 {
        return None;
    }
    let mut bytes: u32 = 0;
    let mut rtype: u32 = 0;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut rtype,
            std::ptr::null_mut(),
            &mut bytes,
        )
    };
    if rc != 0 || bytes == 0 || bytes > 4096 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u8; bytes as usize];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut rtype,
            buf.as_mut_ptr(),
            &mut bytes,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc2 == 0 {
        Some(buf)
    } else {
        None
    }
}
