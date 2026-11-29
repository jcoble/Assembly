//! `SocketSessionClient` is the window's `SessionClient`: the socket client's rows and calls, with its outcomes read
//! as `CallError`s. The large calls (attachments/*, rows/page and rows/tool) go to the bulk client, on
//! `/socket/bulk`, the only socket the backend serves them on; every other call goes to the main one.

use gpui_kit::*;
use serde_json::Value;

use super::session_client::{CallError, ClockSink, RowsSink, SessionClient};
use crate::core::clock::backend_clock::BackendClock;
use crate::core::clock::tick::Tick;
use crate::core::socket::call_failure::CallFailure;
use crate::core::socket::client::SocketClient;
use crate::core::socket::error_code::ErrorCode;
use crate::core::socket::outcome::Outcome;

pub struct SocketSessionClient;

impl SessionClient for SocketSessionClient {
    fn subscribe_rows(
        &self,
        session: &str,
        after: Option<i64>,
        expected_source: Option<&crate::core::socket::row_source::ExpectedRowSource>,
        mut sink: RowsSink,
        cx: &App,
    ) -> Subscription {
        // Before the backend's first ready line there's no socket yet, and so no rows.
        let Some(socket) = SocketClient::try_global(cx) else {
            return Subscription::new(|| {});
        };
        let mut rows = socket
            .read(cx)
            .subscribe_rows(session, after, expected_source);
        // The task owns the topic subscription, so dropping it unsubscribes.
        let task = cx.spawn(async move |cx| {
            let mut refused = false;
            while let Ok(update) = rows.updates.recv().await {
                if matches!(&update, super::session_client::RowUpdate::Refused { .. }) {
                    refused = true;
                }
                cx.update(|cx| sink(update, cx));
            }
            if !refused {
                cx.update(|cx| {
                    sink(
                        super::session_client::RowUpdate::Refused {
                            code: "row_stream_ended".into(),
                            message: "The session row stream ended.".into(),
                        },
                        cx,
                    )
                });
            }
        });
        Subscription::new(move || drop(task))
    }

    fn subscribe_message(
        &self,
        message: &str,
        machine: Option<&str>,
        expected_source: Option<&crate::core::socket::row_source::ExpectedRowSource>,
        mut sink: super::session_client::MessageSink,
        cx: &App,
    ) -> Subscription {
        use crate::core::socket::engine_update::EngineUpdate;
        let Some(socket) = SocketClient::try_global(cx) else {
            return Subscription::new(|| {});
        };
        let mut updates =
            socket
                .read(cx)
                .subscribe_engine_message(message, machine, expected_source);
        let task = cx.spawn(async move |cx| {
            let mut refused = false;
            while let Ok(update) = updates.updates.recv().await {
                let items = match update {
                    EngineUpdate::Snapshot(items) | EngineUpdate::Events(items) => items,
                    EngineUpdate::Refused { code, message } => {
                        refused = true;
                        cx.update(|cx| sink(Err(CallError::Refused { code, message }), cx));
                        continue;
                    }
                    EngineUpdate::Scoped(_) => continue,
                };
                for item in items {
                    cx.update(|cx| sink(Ok(item), cx));
                }
            }
            if !refused {
                cx.update(|cx| {
                    sink(
                        Err(CallError::Failed("The owner message stream ended.".into())),
                        cx,
                    )
                });
            }
        });
        Subscription::new(move || drop(task))
    }

    fn subscribe_history_download(
        &self,
        session: &str,
        mut sink: super::session_client::HistoryDownloadSink,
        cx: &App,
    ) -> Subscription {
        let Some(socket) = SocketClient::try_global(cx) else {
            return Subscription::new(|| {});
        };
        let mut topic = socket.read(cx).subscribe("historyDownload", Some(session));
        // The task owns the topic subscription, so dropping it unsubscribes.
        let task = cx.spawn(async move |cx| {
            while let Ok(update) = topic.updates.recv().await {
                match update {
                    crate::core::socket::update::Update::State(items) => {
                        for (_, item) in items {
                            if let Ok(progress) = serde_json::from_value(item) {
                                cx.update(|cx| sink(progress, cx));
                            }
                        }
                    }
                    crate::core::socket::update::Update::Change { item, .. } => {
                        if let Ok(progress) = serde_json::from_value(item) {
                            cx.update(|cx| sink(progress, cx));
                        }
                    }
                }
            }
        });
        Subscription::new(move || drop(task))
    }

    fn call(
        &self,
        feature: &str,
        method: &str,
        args: Value,
        key: Option<&str>,
        cx: &App,
    ) -> Task<Result<Value, CallError>> {
        let bulk = feature == "attachments"
            || (feature == "rows" && matches!(method, "page" | "tool"))
            || (feature == "engine"
                && matches!(method, "session_title_chunk" | "owner_prompt_chunk"));
        let socket = if bulk {
            SocketClient::try_bulk(cx)
        } else {
            SocketClient::try_global(cx)
        };
        let Some(socket) = socket else {
            return Task::ready(Err(CallError::Failed("The backend isn't running.".into())));
        };
        let call = socket.read(cx).call::<Value>(feature, method, args, key);
        cx.foreground_executor().spawn(async move {
            match call.await {
                Outcome::Ok(result) => Ok(result),
                Outcome::Aborted => Err(CallError::Aborted),
                Outcome::Failed(failure) => Err(call_error(failure)),
            }
        })
    }

    fn clock(&self, mut sink: ClockSink, cx: &mut App) -> Subscription {
        if SocketClient::try_global(cx).is_none() {
            return Subscription::new(|| {});
        }
        let clock = cx.new(|cx| {
            let mut clock = BackendClock::new();
            clock.hold(cx);
            clock
        });
        let heard = cx.subscribe(&clock, move |_, tick: &Tick, cx| sink(tick.now, cx));
        Subscription::new(move || drop((heard, clock)))
    }
}

/// A failed call's code, with the backend's message; an unreachable machine says only which.
fn call_error(failure: CallFailure) -> CallError {
    match failure.code {
        ErrorCode::NotFound => CallError::NotFound(failure.message),
        ErrorCode::BadArgs => CallError::BadArgs(failure.message),
        ErrorCode::Failed | ErrorCode::ConnectionLost | ErrorCode::TerminalMissing => {
            CallError::Failed(failure.message)
        }
        ErrorCode::Timeout => CallError::Timeout(failure.message),
        ErrorCode::Refused { code } => CallError::Refused {
            code,
            message: failure.message,
        },
        ErrorCode::Uncertain { machine } => CallError::Uncertain {
            machine,
            message: failure.message,
        },
        ErrorCode::Unreachable { machine } => CallError::Unreachable { machine },
    }
}

#[cfg(test)]
#[path = "socket_session_client_tests.rs"]
mod tests;
