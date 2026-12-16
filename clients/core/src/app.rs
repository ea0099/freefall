//! A session that stays open for a desktop app.
//!
//! The app starts the client with `--app` and talks to it in JSON lines:
//!
//! - stdin: `{"do":"task","text":T}`, `{"do":"audio","pcm":HEX}`,
//!   `{"do":"audio_end"}`, `{"do":"confirm","id":ID,"approved":BOOL}`,
//!   `{"do":"stop"}`. End of file ends the session, so a client never
//!   outlives its app.
//! - stdout: one object per line with an `event` key: `ready`, `label`,
//!   `task`, `step`, `failed`, `say`, `confirm`, `error`, `killed`.

use std::io::BufRead;
use std::sync::mpsc::{Receiver, TryRecvError, channel};
use std::time::{Duration, Instant};

use serde::Deserialize;
use serde_json::{Value, json};

use crate::backend::Backends;
use crate::protocol::BrainEvent;
use crate::safety::ConfirmPolicy;
use crate::session::{Client, ClientConfig, UserMonitor};
use crate::transport::{Transport, WsTransport};

/// How often the screen is sent while a task runs.
const FRAME_EVERY: Duration = Duration::from_millis(500);
const POLL: Duration = Duration::from_millis(30);

#[derive(Deserialize)]
#[serde(tag = "do", rename_all = "snake_case")]
enum Request {
    Task { text: String },
    Audio { pcm: String },
    AudioEnd,
    Confirm { id: String, approved: bool },
    Stop,
}

/// Stdin, line by line, without blocking the session.
pub fn stdin_lines() -> Receiver<String> {
    let (tx, rx) = channel();
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(Result::ok) {
            if tx.send(line).is_err() {
                break;
            }
        }
    });
    rx
}

pub fn run(
    cfg: ClientConfig,
    brain: &str,
    backends: Backends,
    user_events: UserMonitor,
    input: Receiver<String>,
    output: impl FnMut(Value),
) -> Result<(), String> {
    let t = WsTransport::connect(brain, Duration::from_secs(5))?;
    run_on(cfg, t, backends, user_events, input, output)
}

/// [`run`] on an open transport.
pub fn run_on<T: Transport>(
    mut cfg: ClientConfig,
    t: T,
    backends: Backends,
    user_events: UserMonitor,
    input: Receiver<String>,
    mut output: impl FnMut(Value),
) -> Result<(), String> {
    cfg.confirm = ConfirmPolicy::Ask;
    let mut c = Client::new(cfg, t, backends);
    c.set_user_monitor(user_events);
    let created = c.start(Duration::from_secs(10))?;
    output(json!({"event": "ready", "provider": created.provider}));
    let mut working = false;
    let mut last_frame = Instant::now();
    loop {
        loop {
            match input.try_recv() {
                Ok(line) => match serde_json::from_str(&line).map_err(|e| format!("bad request: {e}"))? {
                    Request::Task { text } => {
                        // The planner needs a current picture before the request.
                        c.capture_once()?;
                        c.send_text(&text)?;
                        working = true;
                    }
                    Request::Audio { pcm } => c.send_audio(&unhex(&pcm)?)?,
                    Request::AudioEnd => {
                        c.capture_once()?;
                        c.end_audio()?;
                    }
                    Request::Confirm { id, approved } => c.reply_confirm(&id, approved)?,
                    Request::Stop => {
                        c.stop_task()?;
                        working = false;
                    }
                },
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => return Ok(()), // the app is gone; Drop lets go of everything
            }
        }
        c.poll_user()?;
        let event = c.pump(POLL)?;
        // Also set while a batch ran inside the pump.
        if c.stopped() {
            output(json!({"event": "killed"}));
            return Ok(());
        }
        match event {
            Some(BrainEvent::Label(l)) => output(json!({"event": "label", "label": l.label})),
            Some(BrainEvent::Say(s)) => output(json!({"event": "say", "text": s.text})),
            Some(BrainEvent::Error(e)) => output(json!({"event": "error", "code": e.code, "message": e.message})),
            Some(BrainEvent::Commands(b)) => {
                for cmd in b.cmds {
                    output(json!({"event": "step", "line": cmd.line}));
                }
            }
            Some(BrainEvent::ConfirmRequest(r)) => {
                output(json!({"event": "confirm", "id": r.confirm_id, "summary": r.summary, "seconds": r.countdown_s}))
            }
            Some(BrainEvent::TaskUpdated(t)) => {
                working = !matches!(t.state.as_str(), "done" | "stopped");
                output(json!({"event": "task", "state": t.state, "title": t.title}));
            }
            _ => {}
        }
        for r in std::mem::take(&mut c.results) {
            if !r.ok {
                output(json!({"event": "failed", "message": r.error}));
            }
        }
        if working && last_frame.elapsed() >= FRAME_EVERY {
            c.capture_once()?;
            last_frame = Instant::now();
        }
    }
}

fn unhex(s: &str) -> Result<Vec<u8>, String> {
    let digit = |b: u8| (b as char).to_digit(16).ok_or("bad request: audio is not hex");
    if s.len() % 2 != 0 {
        return Err("bad request: audio is not hex".into());
    }
    s.as_bytes()
        .chunks(2)
        .map(|p| Ok((digit(p[0])? * 16 + digit(p[1])?) as u8))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fakes;
    use crate::protocol::{Mode, encode, ev};
    use crate::transport::{Incoming, MemTransport, mem_pair};

    fn brain_says(brain: &mut MemTransport, kind: &str, data: Value) {
        brain.send_text(encode(kind, Some("s_1"), 1.0, 1, &data)).unwrap();
    }

    /// Run the app session over `lines` and brain `events`, then close stdin.
    fn session(events: &[(&str, Value)], lines: &[&str]) -> (Result<(), String>, Vec<Value>, Vec<Value>, Vec<u8>) {
        let (client, mut brain) = mem_pair();
        brain_says(
            &mut brain,
            ev::SESSION_CREATED,
            json!({"session": "s_1", "brain": "test"}),
        );
        for (kind, data) in events {
            brain_says(&mut brain, kind, data.clone());
        }
        let (tx, rx) = channel();
        for l in lines {
            tx.send(l.to_string()).unwrap();
        }
        let closer = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(300));
            drop(tx);
        });
        let mut cfg = ClientConfig::new("test");
        cfg.mode = Mode::DryRun;
        let mut out = Vec::new();
        let backends = fakes::backends(None).0;
        let end = run_on(cfg, client, backends, Box::new(Vec::new), rx, |v| out.push(v));
        closer.join().unwrap();
        let (mut sent, mut media) = (Vec::new(), Vec::new());
        while let Ok(Some(m)) = brain.recv(Duration::from_millis(10)) {
            match m {
                Incoming::Text(t) => sent.push(serde_json::from_str(&t).unwrap()),
                Incoming::Binary(b) => media.push(b[0]),
                Incoming::Closed => break,
            }
        }
        (end, out, sent, media)
    }

    fn find<'a>(sent: &'a [Value], kind: &str) -> Option<&'a Value> {
        sent.iter().find(|v| v["type"] == kind).map(|v| &v["data"])
    }

    #[test]
    fn a_confirmation_waits_for_the_user() {
        let ask = json!({"confirm_id": "k1", "summary": "Send the email", "countdown_s": 60});
        let (end, out, sent, _) = session(&[(ev::CONFIRM_REQUEST, ask.clone())], &[]);
        assert_eq!(end, Ok(()));
        assert!(out.iter().any(|v| v["event"] == "confirm" && v["id"] == "k1"));
        assert!(find(&sent, ev::CONFIRM_REPLY).is_none(), "never answered for the user");

        let (_, _, sent, _) = session(
            &[(ev::CONFIRM_REQUEST, ask)],
            &[r#"{"do":"confirm","id":"k1","approved":true}"#],
        );
        assert_eq!(
            find(&sent, ev::CONFIRM_REPLY),
            Some(&json!({"confirm_id": "k1", "approved": true}))
        );
    }

    #[test]
    fn tasks_voice_and_stop_reach_the_brain() {
        let (end, _, sent, media) = session(
            &[],
            &[
                r#"{"do":"task","text":"hi"}"#,
                r#"{"do":"audio","pcm":"00ff"}"#,
                r#"{"do":"audio_end"}"#,
                r#"{"do":"stop"}"#,
            ],
        );
        assert_eq!(end, Ok(()));
        assert_eq!(media, [1, 2, 1], "a frame, the voice, a frame");
        assert_eq!(find(&sent, ev::INPUT_TEXT_APPEND), Some(&json!({"text": "hi"})));
        assert!(find(&sent, ev::INPUT_AUDIO_END).is_some());
        assert_eq!(find(&sent, ev::INPUT_NACK).unwrap()["scope"], "user-input");
    }

    #[test]
    fn bad_requests_end_the_session() {
        assert!(session(&[], &["nonsense"]).0.is_err());
        assert!(session(&[], &[r#"{"do":"audio","pcm":"0g"}"#]).0.is_err());
        assert_eq!(unhex("00fF10").unwrap(), [0, 255, 16]);
        assert!(unhex("abc").is_err());
    }
}
