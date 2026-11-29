//! `SessionClient` is what the session view needs from the socket: a session's rows from a seq on, and calls. The
//! window's is `SocketSessionClient`, over the socket client; tests use `FakeClient`. It answers off the main thread
//! and never blocks the window. Dropping a call's task cancels the call. Reconnect and the seq gap checks are the
//! socket client's.

use gpui_kit::*;
use serde::Deserialize;
use serde_json::Value;

pub use crate::core::socket::row_update::RowUpdate;

/// Live progress of a remote session's background SQLite history cache download, pushed on `historyDownload`.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HistoryDownloadUpdate {
    pub machine: String,
    pub route_machine: String,
    pub session_id: String,
    pub total_bytes: i64,
    pub covered_bytes: i64,
    pub phase: String,
    pub ready: bool,
    #[serde(default)]
    pub error: Option<String>,
}

impl HistoryDownloadUpdate {
    /// Whole-percent completion clamped to `0..=100` for display in the progress bar.
    pub fn percent(&self) -> u8 {
        if self.total_bytes <= 0 {
            return if self.ready { 100 } else { 0 };
        }
        let clamped = self.covered_bytes.clamp(0, self.total_bytes) as u128;
        ((clamped * 100) / (self.total_bytes as u128)).min(100) as u8
    }
}

pub trait SessionClient: 'static {
    /// Subscribes to a session's rows: `after` is the last seq held, `None` on a first open. Events arrive on the
    /// main thread until the subscription drops.
    fn subscribe_rows(
        &self,
        session: &str,
        after: Option<i64>,
        expected_source: Option<&crate::core::socket::row_source::ExpectedRowSource>,
        sink: RowsSink,
        cx: &App,
    ) -> Subscription;

    /// A known owner prompt's pushed Engine display state.
    fn subscribe_message(
        &self,
        message: &str,
        machine: Option<&str>,
        expected_source: Option<&crate::core::socket::row_source::ExpectedRowSource>,
        sink: MessageSink,
        cx: &App,
    ) -> Subscription;

    /// Subscribes to background remote-history download progress for `session` (`historyDownload` topic).
    /// Dropping the returned subscription unsubscribes.
    fn subscribe_history_download(
        &self,
        _session: &str,
        _sink: HistoryDownloadSink,
        _cx: &App,
    ) -> Subscription {
        Subscription::new(|| {})
    }

    /// One call, by feature and method (rows/page, rows/tool, send/send, attachments/begin, …). With `key`, a newer
    /// call with the same key answers this one `Aborted` and cancels it, so a fast switch never waits on a stale load.
    fn call(
        &self,
        feature: &str,
        method: &str,
        args: Value,
        key: Option<&str>,
        cx: &App,
    ) -> Task<Result<Value, CallError>>;

    /// The backend clock's seconds, as Unix milliseconds, until the subscription drops: what a "Working for" line
    /// counts by, so nothing ticks while nothing runs.
    fn clock(&self, sink: ClockSink, cx: &mut App) -> Subscription;
}

/// Where the clock's ticks go, on the main thread.
pub type ClockSink = Box<dyn FnMut(i64, &mut App)>;

/// Where a rows subscription's events go, on the main thread.
pub type MessageSink = Box<dyn FnMut(Result<Value, CallError>, &mut App)>;

pub type RowsSink = Box<dyn FnMut(RowUpdate, &mut App)>;

/// Where background remote-history download updates go, on the main thread.
pub type HistoryDownloadSink = Box<dyn FnMut(HistoryDownloadUpdate, &mut App)>;

/// Why a call has no result: the backend's error codes (SocketFrames.cs), with its message, or `Aborted` (a newer
/// call took its key, or it was cancelled), which shows nothing.
#[derive(Clone, Debug, PartialEq)]
pub enum CallError {
    NotFound(String),
    BadArgs(String),
    Failed(String),
    Timeout(String),
    Unreachable { machine: String },
    Uncertain { machine: String, message: String },
    Refused { code: String, message: String },
    Aborted,
}

impl CallError {
    /// Whether the owner refused the call because the session's source changed, so its captured source is no longer
    /// valid.
    pub fn is_source_changed(&self) -> bool {
        matches!(self, CallError::Refused { code, .. } if code == "source_changed")
    }

    /// Why, in words, for a line under what failed.
    pub fn reason(&self) -> String {
        match self {
            CallError::NotFound(message)
            | CallError::BadArgs(message)
            | CallError::Failed(message)
            | CallError::Timeout(message) => message.clone(),
            CallError::Refused { message, .. } => message.clone(),
            CallError::Uncertain { message, .. } => message.clone(),
            CallError::Unreachable { machine } => format!("{machine} is offline"),
            CallError::Aborted => "it was cancelled".into(),
        }
    }
}
