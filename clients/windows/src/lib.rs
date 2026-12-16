//! Freefall client for Windows.
//!
//! The session, protocol, safety and privacy rules come from
//! `freefall-client-core`. This crate adds the Windows backends:
//!
//! - capture: Windows.Graphics.Capture. Full screen (the default): one
//!   monitor item. Private mode (opt-in): one item per top-level window of
//!   the bound process (pid plus creation time), composited on black; no
//!   window, no frame ([`frame`], [`winlist`], `win::capture`).
//! - accessibility: UI Automation, one cache request on the target's own
//!   windows; password fields are never read ([`uia`], `win::ax`).
//! - input: UIA patterns (Invoke, Toggle, Select, Value, SetFocus) for
//!   element lines and posted window messages for raw lines in background
//!   mode, never moving the pointer ([`background`]); SendInput tagged with
//!   EVENT_TAG only in drive mode, refused while a modifier is held ([`keys`]).
//! - user monitor: low-level keyboard and mouse hooks; Esc twice stops
//!   everything, user input takes over ([`hooks`], `win::monitor`).
//!
//! Everything that decides something is OS-neutral and tested on any OS.
//! The `win` module only calls the Windows APIs and is compiled on Windows
//! (checked from a Mac with `make check-windows`).

pub mod background;
pub mod frame;
pub mod hooks;
pub mod keys;
pub mod launch;
pub mod uia;
pub mod winlist;

#[cfg(windows)]
pub mod win;

use freefall_client_core::app;
use freefall_client_core::backend::Backends;
use freefall_client_core::fakes;
use freefall_client_core::runner::{self, Args, FAKE_TARGET, RunHooks};

pub const CLIENT_NAME: &str = "freefall-windows/0.1";

/// Shown before the first frame: what is shared, with whom, and how to stop.
pub fn disclosure(a: &Args) -> String {
    let what = match &a.private {
        Some(name) => format!("only the windows of {name} (Private mode)"),
        None => "your full screen (display 1)".into(),
    };
    format!(
        "Freefall is sharing {what} with the brain at {} until this run ends. \
         Windows draws a yellow border around what is shared. Press Esc twice to stop everything. \
         Esc twice may not reach Freefall while a window running as administrator has focus; \
         click another window first, or close this terminal to stop.",
        a.brain
    )
}

/// The binary: `--fake` runs the fake backends on any OS; otherwise the real
/// Windows backends (Windows only).
pub fn main() -> i32 {
    let mut args: Vec<String> = std::env::args().skip(1).collect();
    // Freefall.exe (clients/windows/app) starts this binary with --app, and
    // adds --drive-consent only after the user said yes to its question.
    let app = take_flag(&mut args, "--app");
    let consent = take_flag(&mut args, "--drive-consent") && app;
    let a = match runner::parse_args_with(&args, consent) {
        Ok(a) => a,
        Err(e) => {
            eprintln!("{e}");
            return 2;
        }
    };
    if app {
        return runner::exit_code(run_app(&a, consent));
    }
    let print = |line: String| println!("{line}");
    let result = if a.fake {
        let backends = fakes::backends(a.private.as_ref().map(|_| FAKE_TARGET)).0;
        runner::run_with_output(CLIENT_NAME, &a, backends, RunHooks::fake(), print)
    } else {
        eprintln!("{}", disclosure(&a));
        real(&a, print)
    };
    runner::exit_code(result)
}

fn take_flag(args: &mut Vec<String>, flag: &str) -> bool {
    let before = args.len();
    args.retain(|a| a != flag);
    args.len() != before
}

/// `--app`: a session that stays open, driven by JSON lines on stdin.
fn run_app(a: &Args, drive_consent: bool) -> Result<(), String> {
    let (backends, hooks) = if a.fake {
        let target = a.private.as_ref().map(|_| FAKE_TARGET);
        (fakes::backends(target).0, RunHooks::fake())
    } else {
        real_parts(a)?
    };
    let mut cfg = runner::config(CLIENT_NAME, a, &backends, hooks.target)?;
    cfg.drive_consent = drive_consent;
    // From the environment: other programs can read a command line.
    cfg.owner_token = std::env::var("FREEFALL_OWNER_TOKEN").ok();
    app::run(
        cfg,
        &a.brain,
        backends,
        hooks.user_events,
        app::stdin_lines(),
        |event| println!("{event}"),
    )
}

#[cfg(windows)]
fn real(a: &Args, output: impl FnMut(String)) -> Result<(), String> {
    let (backends, hooks) = real_parts(a)?;
    runner::run_with_output(CLIENT_NAME, a, backends, hooks, output)
}

#[cfg(windows)]
fn real_parts(a: &Args) -> Result<(Backends, RunHooks), String> {
    win::init()?;
    let target = a.private.as_deref().map(win::find_target).transpose()?;
    let backends = win::backends(target, a.mode == freefall_client_core::protocol::Mode::Background)?;
    let monitor = win::monitor::Monitor::start()?;
    let hooks = RunHooks {
        // Unused without --private (full screen binds nothing).
        target: target.unwrap_or(FAKE_TARGET),
        // The session owns the monitor; the hooks come off when it ends.
        user_events: Box::new(move || monitor.drain()),
    };
    Ok((backends, hooks))
}

#[cfg(not(windows))]
fn real(a: &Args, _: impl FnMut(String)) -> Result<(), String> {
    real_parts(a).map(|_| ())
}

#[cfg(not(windows))]
fn real_parts(_: &Args) -> Result<(Backends, RunHooks), String> {
    Err("the real Windows backends run on Windows only; use --fake here".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_disclosure_names_what_is_shared() {
        let full = runner::parse_args(&["--fake".to_string()]).unwrap();
        assert!(disclosure(&full).contains("full screen"));
        assert!(disclosure(&full).contains("Esc twice"));
        assert!(
            disclosure(&full).contains("running as administrator has focus"),
            "the hooks' known gap is said"
        );
        let private = runner::parse_args(&["--private".to_string(), "notepad".to_string()]).unwrap();
        assert!(disclosure(&private).contains("only the windows of notepad"));
    }

    #[test]
    fn drive_needs_the_apps_consent() {
        let args = || vec!["--mode".to_string(), "drive".to_string()];
        assert!(runner::parse_args_with(&args(), false).is_err());
        assert!(runner::parse_args_with(&args(), true).is_ok());
        let mut with = args();
        with.push("--app".into());
        assert!(take_flag(&mut with, "--app") && !take_flag(&mut with, "--app"));
        assert_eq!(with, args());
    }

    #[test]
    fn real_backends_say_where_they_run() {
        #[cfg(not(windows))]
        assert!(
            real(&runner::parse_args(&[]).unwrap(), |_| {})
                .unwrap_err()
                .contains("Windows only")
        );
    }
}
