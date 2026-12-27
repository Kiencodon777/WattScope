#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod billing;
mod collector;
mod database;
mod estimator;
mod hardware;
mod ipc;
mod models;
mod options;
mod tariff;

use collector::CollectorEngine;
use models::WINDOWS_SERVICE_NAME;
use options::{
    init_logger, is_windows_service_active_or_starting, HostRuntimeOptions,
    SingleInstanceMutexGuard,
};
use std::ffi::OsString;
use std::fs;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Duration;
use windows_service::service::{
    PowerEventParam, ServiceControl, ServiceControlAccept, ServiceExitCode, ServiceState,
    ServiceStatus, ServiceType,
};
use windows_service::service_control_handler::{self, ServiceControlHandlerResult};
use windows_service::{define_windows_service, service_dispatcher};

static SERVICE_ARGS: OnceLock<Vec<String>> = OnceLock::new();

define_windows_service!(ffi_service_main, windows_service_main);

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let explicit_user_mode = args.iter().any(|a| a.eq_ignore_ascii_case("--user-mode"));
    let explicit_service = args.iter().any(|a| a.eq_ignore_ascii_case("--service"));

    let _ = SERVICE_ARGS.set(args.clone());

    if !explicit_user_mode {
        // Attempt SCM service dispatch first (standard for Windows Service execution).
        // If launched interactively (console/Explorer), SCM returns ERROR_FAILED_SERVICE_CONTROLLER_CONNECT (1063),
        // in which case we fall back cleanly to user-mode execution.
        match service_dispatcher::start(WINDOWS_SERVICE_NAME, ffi_service_main) {
            Ok(()) => return,
            Err(_) if !explicit_service => {}
            Err(_) => {
                // Even if --service was passed manually in a terminal for debugging, allow user-mode run
            }
        }
    }

    run_host(&args, false);
}

fn windows_service_main(_scm_args: Vec<OsString>) {
    let args = SERVICE_ARGS.get().cloned().unwrap_or_default();
    let options = HostRuntimeOptions::parse(&args, Some(true));
    let _ = fs::create_dir_all(&options.data_directory);
    let _ = fs::create_dir_all(&options.logs_directory);
    let _ = fs::create_dir_all(&options.backups_directory);
    init_logger(&options.logs_directory);

    let stop_flag = Arc::new(AtomicBool::new(false));
    let engine = CollectorEngine::new(options, Arc::clone(&stop_flag));

    let stop_for_handler = Arc::clone(&stop_flag);
    let eng_for_handler = Arc::clone(&engine);

    let status_handle = match service_control_handler::register(
        WINDOWS_SERVICE_NAME,
        move |control_event| match control_event {
            ServiceControl::Stop | ServiceControl::Shutdown => {
                stop_for_handler.store(true, Ordering::SeqCst);
                ServiceControlHandlerResult::NoError
            }
            ServiceControl::PowerEvent(param) => {
                match param {
                    PowerEventParam::Suspend => eng_for_handler.on_power_suspend(),
                    PowerEventParam::ResumeSuspend | PowerEventParam::ResumeAutomatic => {
                        eng_for_handler.on_power_resume();
                    }
                    _ => {}
                }
                ServiceControlHandlerResult::NoError
            }
            ServiceControl::Interrogate => ServiceControlHandlerResult::NoError,
            _ => ServiceControlHandlerResult::NotImplemented,
        },
    ) {
        Ok(h) => h,
        Err(e) => {
            log_err!("Failed to register Windows Service control handler: {e}");
            return;
        }
    };

    let _ = status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::StartPending,
        controls_accepted: ServiceControlAccept::empty(),
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 1,
        wait_hint: Duration::from_secs(10),
        process_id: None,
    });

    let single_instance = SingleInstanceMutexGuard::try_acquire();
    if !single_instance.is_acquired() {
        log_info!("Another WattScope background host instance already holds mutex; exiting service.");
        let _ = status_handle.set_service_status(ServiceStatus {
            service_type: ServiceType::OWN_PROCESS,
            current_state: ServiceState::Stopped,
            controls_accepted: ServiceControlAccept::empty(),
            exit_code: ServiceExitCode::Win32(0),
            checkpoint: 0,
            wait_hint: Duration::default(),
            process_id: None,
        });
        return;
    }

    let _ = status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::Running,
        controls_accepted: ServiceControlAccept::STOP
            | ServiceControlAccept::SHUTDOWN
            | ServiceControlAccept::POWER_EVENT,
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 0,
        wait_hint: Duration::default(),
        process_id: None,
    });

    engine.run();

    let _ = status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::Stopped,
        controls_accepted: ServiceControlAccept::empty(),
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 0,
        wait_hint: Duration::default(),
        process_id: None,
    });
}

fn run_host(args: &[String], is_service_mode: bool) {
    let options = HostRuntimeOptions::parse(args, Some(is_service_mode));
    let _ = fs::create_dir_all(&options.data_directory);
    let _ = fs::create_dir_all(&options.logs_directory);
    let _ = fs::create_dir_all(&options.backups_directory);
    init_logger(&options.logs_directory);

    if !options.isolated_test {
        if !options.is_service_mode && is_windows_service_active_or_starting() {
            log_info!(
                "Windows Service '{}' is already running or starting; exiting user-mode host cleanly.",
                WINDOWS_SERVICE_NAME
            );
            return;
        }
    }

    let _single_instance = if !options.isolated_test {
        let guard = SingleInstanceMutexGuard::try_acquire();
        if !guard.is_acquired() {
            log_info!("Another WattScope background host instance already holds mutex; exiting cleanly.");
            return;
        }
        Some(guard)
    } else {
        None
    };

    let stop_flag = Arc::new(AtomicBool::new(false));
    let engine = CollectorEngine::new(options, stop_flag);
    engine.run();
}
