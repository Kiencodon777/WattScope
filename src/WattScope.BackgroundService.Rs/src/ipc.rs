use crate::models::{IpcRequest, IpcResponse, MAX_SERVER_INSTANCES, TELEMETRY_PIPE_NAME};
use crate::options::to_wide_null;
use crate::{log_err, log_info, log_warn};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_BROKEN_PIPE, ERROR_IO_PENDING, ERROR_MORE_DATA,
    ERROR_NO_DATA, ERROR_PIPE_CONNECTED, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0,
};
use windows_sys::Win32::Security::Authorization::{
    ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1,
};
use windows_sys::Win32::Security::{
    GetTokenInformation, TokenUser, PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES, TOKEN_QUERY,
    TOKEN_USER,
};
use windows_sys::Win32::Storage::FileSystem::{
    FlushFileBuffers, ReadFile, WriteFile, FILE_FLAG_OVERLAPPED, PIPE_ACCESS_DUPLEX,
};
use windows_sys::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE, PIPE_TYPE_BYTE,
    PIPE_WAIT,
};
use windows_sys::Win32::System::Threading::{
    CreateEventW, GetCurrentProcess, OpenProcessToken, ResetEvent, SetEvent, WaitForMultipleObjects,
};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};

const MAX_MESSAGE_BYTES: usize = 8 * 1024 * 1024;

pub type RequestHandler = Arc<dyn Fn(IpcRequest) -> IpcResponse + Send + Sync + 'static>;

pub struct NamedPipeIpcServer {
    shutdown_flag: Arc<AtomicBool>,
    shutdown_event: usize, // HANDLE stored as usize for Send+Sync
    workers: Vec<JoinHandle<()>>,
}

impl NamedPipeIpcServer {
    pub fn start(pipe_name: &str, handler: RequestHandler) -> Result<Self, String> {
        let shutdown_event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        if shutdown_event.is_null() {
            return Err("Failed to create IPC shutdown event".into());
        }

        let shutdown_flag = Arc::new(AtomicBool::new(false));
        let effective_pipe = if pipe_name.trim().is_empty() {
            TELEMETRY_PIPE_NAME
        } else {
            pipe_name.trim()
        };
        let pipe_path = format!(r"\\.\pipe\{effective_pipe}");
        let sddl = build_pipe_sddl();

        let mut workers = Vec::with_capacity(MAX_SERVER_INSTANCES);
        for worker_id in 0..MAX_SERVER_INSTANCES {
            let p_path = pipe_path.clone();
            let sddl_clone = sddl.clone();
            let h = Arc::clone(&handler);
            let flag = Arc::clone(&shutdown_flag);
            let ev_raw = shutdown_event as usize;

            let handle = thread::Builder::new()
                .name(format!("ipc-worker-{worker_id}"))
                .stack_size(512 * 1024)
                .spawn(move || {
                    worker_loop(worker_id, &p_path, &sddl_clone, h, flag, ev_raw as HANDLE);
                })
                .map_err(|e| format!("Failed to spawn IPC worker: {e}"))?;
            workers.push(handle);
        }

        log_info!(
            "NamedPipeIpcServer listening on pipe '{}' ({} workers)",
            effective_pipe,
            MAX_SERVER_INSTANCES
        );

        Ok(Self {
            shutdown_flag,
            shutdown_event: shutdown_event as usize,
            workers,
        })
    }

    pub fn stop(&mut self) {
        self.shutdown_flag.store(true, Ordering::SeqCst);
        let ev = self.shutdown_event as HANDLE;
        if !ev.is_null() {
            unsafe {
                SetEvent(ev);
            }
        }
        for w in self.workers.drain(..) {
            let _ = w.join();
        }
        if !ev.is_null() {
            unsafe {
                CloseHandle(ev);
            }
            self.shutdown_event = 0;
        }
    }
}

impl Drop for NamedPipeIpcServer {
    fn drop(&mut self) {
        self.stop();
    }
}

fn build_pipe_sddl() -> String {
    // Allow FullControl for SYSTEM (SY), Builtin Administrators (BA), plus current user SID if non-system/admin;
    // Allow ReadWrite (GRGW) for Authenticated Users (AU); Deny Network (NU).
    let mut sddl = String::from("D:(A;;GA;;;SY)(A;;GA;;;BA)");
    if let Some(user_sid) = get_current_user_sid_string() {
        if !user_sid.eq_ignore_ascii_case("S-1-5-18") {
            sddl.push_str(&format!("(A;;GA;;;{user_sid})"));
        }
    }
    sddl.push_str("(A;;GRGW;;;AU)(D;;GA;;;NU)");
    sddl
}

fn get_current_user_sid_string() -> Option<String> {
    unsafe {
        let mut token: HANDLE = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let mut needed: u32 = 0;
        GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed);
        if needed == 0 {
            CloseHandle(token);
            return None;
        }
        let mut buf = vec![0u8; needed as usize];
        let ok = GetTokenInformation(
            token,
            TokenUser,
            buf.as_mut_ptr() as *mut _,
            needed,
            &mut needed,
        );
        CloseHandle(token);
        if ok == 0 {
            return None;
        }
        let tu = &*(buf.as_ptr() as *const TOKEN_USER);
        let mut sid_str_ptr: *mut u16 = std::ptr::null_mut();
        if ConvertSidToStringSidW(tu.User.Sid, &mut sid_str_ptr) == 0 || sid_str_ptr.is_null() {
            return None;
        }
        let mut len = 0usize;
        while *sid_str_ptr.add(len) != 0 {
            len += 1;
        }
        let s = String::from_utf16_lossy(std::slice::from_raw_parts(sid_str_ptr, len));
        LocalFree(sid_str_ptr as *mut _);
        Some(s)
    }
}

fn create_pipe_instance(pipe_path_w: &[u16], sddl_w: &[u16], with_acl: bool) -> HANDLE {
    unsafe {
        if with_acl {
            let mut sd: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
            if ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl_w.as_ptr(),
                SDDL_REVISION_1,
                &mut sd,
                std::ptr::null_mut(),
            ) != 0
            {
                let sa = SECURITY_ATTRIBUTES {
                    nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
                    lpSecurityDescriptor: sd,
                    bInheritHandle: 0,
                };
                let h = CreateNamedPipeW(
                    pipe_path_w.as_ptr(),
                    PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                    PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                    MAX_SERVER_INSTANCES as u32,
                    65536,
                    65536,
                    0,
                    &sa,
                );
                LocalFree(sd as *mut _);
                if h != INVALID_HANDLE_VALUE {
                    return h;
                }
            }
        }

        // Fallback without explicit SA (inherits first instance's DACL cleanly in non-elevated mode)
        CreateNamedPipeW(
            pipe_path_w.as_ptr(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            MAX_SERVER_INSTANCES as u32,
            65536,
            65536,
            0,
            std::ptr::null(),
        )
    }
}

fn worker_loop(
    worker_id: usize,
    pipe_path: &str,
    sddl: &str,
    handler: RequestHandler,
    shutdown_flag: Arc<AtomicBool>,
    shutdown_event: HANDLE,
) {
    let pipe_w = to_wide_null(pipe_path);
    let sddl_w = to_wide_null(sddl);
    let io_event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
    if io_event.is_null() {
        log_err!("IPC worker {worker_id}: CreateEventW failed");
        return;
    }

    while !shutdown_flag.load(Ordering::Acquire) {
        let pipe = create_pipe_instance(&pipe_w, &sddl_w, worker_id == 0);
        if pipe == INVALID_HANDLE_VALUE {
            let err = unsafe { GetLastError() };
            log_warn!("IPC worker {worker_id}: CreateNamedPipeW failed (err={err})");
            thread::sleep(std::time::Duration::from_millis(200));
            continue;
        }

        if wait_for_client(pipe, io_event, shutdown_event) {
            handle_client_session(pipe, io_event, shutdown_event, &handler, &shutdown_flag);
            unsafe {
                FlushFileBuffers(pipe);
                DisconnectNamedPipe(pipe);
            }
        }

        unsafe {
            CloseHandle(pipe);
        }
    }

    unsafe {
        CloseHandle(io_event);
    }
}

fn wait_for_client(pipe: HANDLE, io_event: HANDLE, shutdown_event: HANDLE) -> bool {
    unsafe {
        ResetEvent(io_event);
        let mut ov: OVERLAPPED = std::mem::zeroed();
        ov.hEvent = io_event;

        let ok = ConnectNamedPipe(pipe, &mut ov);
        if ok != 0 {
            return true;
        }
        let err = GetLastError();
        if err == ERROR_PIPE_CONNECTED {
            return true;
        }
        if err != ERROR_IO_PENDING {
            return false;
        }

        let handles = [io_event, shutdown_event];
        let wait = WaitForMultipleObjects(2, handles.as_ptr(), 0, u32::MAX);
        if wait == WAIT_OBJECT_0 {
            let mut transferred: u32 = 0;
            GetOverlappedResult(pipe, &ov, &mut transferred, 0) != 0
        } else {
            CancelIoEx(pipe, &ov);
            false
        }
    }
}

fn read_exact_overlapped(
    pipe: HANDLE,
    buf: &mut [u8],
    io_event: HANDLE,
    shutdown_event: HANDLE,
) -> Option<usize> {
    let mut total = 0usize;
    while total < buf.len() {
        unsafe {
            ResetEvent(io_event);
            let mut ov: OVERLAPPED = std::mem::zeroed();
            ov.hEvent = io_event;
            let mut read: u32 = 0;
            let ok = ReadFile(
                pipe,
                buf[total..].as_mut_ptr(),
                (buf.len() - total) as u32,
                &mut read,
                &mut ov,
            );
            if ok == 0 {
                let err = GetLastError();
                if err == ERROR_IO_PENDING {
                    let handles = [io_event, shutdown_event];
                    let wait = WaitForMultipleObjects(2, handles.as_ptr(), 0, u32::MAX);
                    if wait != WAIT_OBJECT_0 {
                        CancelIoEx(pipe, &ov);
                        return None;
                    }
                    if GetOverlappedResult(pipe, &ov, &mut read, 0) == 0 {
                        let gerr = GetLastError();
                        if gerr != ERROR_MORE_DATA {
                            return if total > 0 { Some(total) } else { None };
                        }
                    }
                } else if err == ERROR_BROKEN_PIPE || err == ERROR_NO_DATA {
                    return if total > 0 { Some(total) } else { None };
                } else if err != ERROR_MORE_DATA {
                    return None;
                }
            }
            if read == 0 {
                return if total > 0 { Some(total) } else { None };
            }
            total += read as usize;
        }
    }
    Some(total)
}

fn write_all_overlapped(
    pipe: HANDLE,
    buf: &[u8],
    io_event: HANDLE,
    shutdown_event: HANDLE,
) -> bool {
    let mut total = 0usize;
    while total < buf.len() {
        unsafe {
            ResetEvent(io_event);
            let mut ov: OVERLAPPED = std::mem::zeroed();
            ov.hEvent = io_event;
            let mut written: u32 = 0;
            let ok = WriteFile(
                pipe,
                buf[total..].as_ptr(),
                (buf.len() - total) as u32,
                &mut written,
                &mut ov,
            );
            if ok == 0 {
                let err = GetLastError();
                if err == ERROR_IO_PENDING {
                    let handles = [io_event, shutdown_event];
                    let wait = WaitForMultipleObjects(2, handles.as_ptr(), 0, 5000);
                    if wait != WAIT_OBJECT_0 {
                        CancelIoEx(pipe, &ov);
                        return false;
                    }
                    if GetOverlappedResult(pipe, &ov, &mut written, 0) == 0 {
                        return false;
                    }
                } else {
                    return false;
                }
            }
            if written == 0 {
                return false;
            }
            total += written as usize;
        }
    }
    true
}

fn handle_client_session(
    pipe: HANDLE,
    io_event: HANDLE,
    shutdown_event: HANDLE,
    handler: &RequestHandler,
    shutdown_flag: &AtomicBool,
) {
    while !shutdown_flag.load(Ordering::Acquire) {
        let mut header = [0u8; 4];
        match read_exact_overlapped(pipe, &mut header, io_event, shutdown_event) {
            Some(4) => {}
            _ => break,
        }

        let is_length_prefixed = header[0] == 0 || header[1] == 0 || header[2] == 0 || header[3] == 0;
        let (req_opt, newline_mode) = if is_length_prefixed {
            let len = i32::from_le_bytes(header) as usize;
            if len == 0 || len > MAX_MESSAGE_BYTES {
                let resp = IpcResponse::err(
                    format!("IPC request length {len} exceeds allowed bounds (1..{MAX_MESSAGE_BYTES} bytes)."),
                    String::new(),
                );
                let _ = write_response_frame(pipe, &resp, false, io_event, shutdown_event);
                break;
            }
            let mut payload = vec![0u8; len];
            match read_exact_overlapped(pipe, &mut payload, io_event, shutdown_event) {
                Some(n) if n == len => (serde_json::from_slice::<IpcRequest>(&payload).ok(), false),
                _ => break,
            }
        } else {
            let mut payload = Vec::from(header);
            let mut single = [0u8; 1];
            while payload.len() < MAX_MESSAGE_BYTES {
                match read_exact_overlapped(pipe, &mut single, io_event, shutdown_event) {
                    Some(1) => {
                        if single[0] == b'\n' {
                            break;
                        }
                        if single[0] != b'\r' {
                            payload.push(single[0]);
                        }
                    }
                    _ => break,
                }
            }
            (serde_json::from_slice::<IpcRequest>(&payload).ok(), true)
        };

        let resp = match req_opt {
            Some(req) => {
                let corr = req.correlation_id.clone();
                let mut r = handler(req);
                if r.correlation_id.is_empty() && !corr.is_empty() {
                    r.correlation_id = corr;
                }
                r
            }
            None => IpcResponse::err("Malformed IPC request payload.", String::new()),
        };

        if !write_response_frame(pipe, &resp, newline_mode, io_event, shutdown_event) {
            break;
        }
    }
}

fn write_response_frame(
    pipe: HANDLE,
    resp: &IpcResponse,
    newline_mode: bool,
    io_event: HANDLE,
    shutdown_event: HANDLE,
) -> bool {
    let Ok(json_bytes) = serde_json::to_vec(resp) else {
        return false;
    };
    if newline_mode {
        let mut framed = Vec::with_capacity(json_bytes.len() + 1);
        framed.extend_from_slice(&json_bytes);
        framed.push(b'\n');
        write_all_overlapped(pipe, &framed, io_event, shutdown_event)
    } else {
        let mut framed = Vec::with_capacity(4 + json_bytes.len());
        framed.extend_from_slice(&(json_bytes.len() as i32).to_le_bytes());
        framed.extend_from_slice(&json_bytes);
        write_all_overlapped(pipe, &framed, io_event, shutdown_event)
    }
}
