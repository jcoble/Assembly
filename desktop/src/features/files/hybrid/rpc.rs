//! Socket RPC helpers for `HybridFilesPane`: remote `ExpectedRowSource` resolution/invalidation,
//! `files/observe` leases, `files/listBatch` primary path, and bounded `files/list` fallback for older remotes.

use std::collections::{HashMap, HashSet};

use gpui_kit::{App, AsyncApp, Entity};
use serde_json::{Value, json};

use crate::core::socket::call_failure::CallFailure;
use crate::core::socket::client::SocketClient;
use crate::core::socket::error_code::ErrorCode;
use crate::core::socket::outcome::Outcome;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::features::files::entry::{FileBatchListing, FileListing, FileOwnership, ObservedRoot};

/// Hard ceiling on follow-up `files/listBatch` chunks per restore to avoid runaway loops on malformed replies.
const MAX_BATCH_CHUNKS: usize = 16;
/// Maximum directories fetched when falling back to single-dir `files/list` on an older remote.
const MAX_FALLBACK_DIRS: usize = 64;
/// Bounded concurrency for older-remote `files/list` fallback chunks.
const FALLBACK_CONCURRENCY: usize = 8;

/// Structured failure returned by batch/observe helpers so callers know when to drop a stale remote source.
#[derive(Debug)]
pub(super) struct RpcFailure {
    pub message: String,
    pub invalidate_source: bool,
}

impl RpcFailure {
    pub fn from_call_failure(failure: CallFailure) -> Self {
        let invalidate_source = should_invalidate_source(&failure);
        Self {
            message: failure.message,
            invalidate_source,
        }
    }

    pub fn aborted(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            invalidate_source: true,
        }
    }
}

/// True ONLY when an older backend rejects `files/listBatch` as an unknown RPC method.
pub(super) fn is_missing_list_batch_error(failure: &CallFailure) -> bool {
    failure.code == ErrorCode::NotFound && failure.message.contains("listBatch")
}

/// True when a call failure indicates a stale remote source, closed file scope, or tunnel disconnect
/// so the pane clears cached `source`/`owner` before the next Retry or Refresh.
pub(super) fn should_invalidate_source(failure: &CallFailure) -> bool {
    if matches!(
        &failure.code,
        ErrorCode::ConnectionLost | ErrorCode::Unreachable { .. }
    ) {
        return true;
    }
    if let ErrorCode::Refused { code } = &failure.code
        && matches!(
            code.as_str(),
            "source_changed" | "checkout_root_changed" | "checkout_unavailable"
        )
    {
        return true;
    }
    let lower = failure.message.to_ascii_lowercase();
    lower.contains("source_changed")
        || lower.contains("files_scope_changed")
        || lower.contains("source changed")
        || lower.contains("disconnected")
        || lower.contains("unavailable")
}

pub(super) fn release_lease_now(lease: String, cx: &App) {
    if let Some(socket) = SocketClient::try_global(cx) {
        release_lease_on_socket(&socket, lease, cx);
    }
}

/// Releases `lease` directly through `socket` (used even if the owning `HybridFilesPane` was dropped mid-flight).
pub(super) fn release_lease_on_socket(socket: &Entity<SocketClient>, lease: String, cx: &App) {
    socket
        .read(cx)
        .call::<Value>("files", "unobserve", json!({ "lease": lease }), None)
        .ignore_reply();
}

pub(super) async fn resolve_source(
    socket: &Entity<SocketClient>,
    route_machine: Option<&str>,
    existing: Option<ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<Option<ExpectedRowSource>, RpcFailure> {
    if existing.is_some() {
        return Ok(existing);
    }
    let Some(machine) = route_machine else {
        return Ok(None);
    };
    let call = cx.update(|cx| {
        socket.read(cx).call::<ExpectedRowSource>(
            "sessions",
            "resolve_source",
            json!({ "routeMachine": machine }),
            None,
        )
    });
    match call.await {
        Outcome::Ok(source) => Ok(Some(source)),
        Outcome::Failed(error) => Err(RpcFailure::from_call_failure(error)),
        Outcome::Aborted => Err(RpcFailure::aborted(
            "The connection dropped while resolving the remote host.",
        )),
    }
}

pub(super) async fn acquire_observe(
    socket: &Entity<SocketClient>,
    session: &str,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<String, RpcFailure> {
    let call = cx.update(|cx| {
        socket.read(cx).call::<ObservedRoot>(
            "files",
            "observe",
            json!({ "session": session, "expectedSource": source }),
            None,
        )
    });
    match call.await {
        Outcome::Ok(observed) => Ok(observed.lease),
        Outcome::Failed(error) => Err(RpcFailure::from_call_failure(error)),
        Outcome::Aborted => Err(RpcFailure::aborted("The connection dropped.")),
    }
}

/// Resolves `FileOwnership` (`machine` + `checkoutRoot`) via local `files/owner` lookup.
/// For mirrored remote sessions, `.NET`'s `FileRemoteRoutes` answers directly from the local mirror row without
/// crossing SSH, giving `HybridFilesPane` the real remote `checkoutRoot` before `workspaces/read` and `openFile`.
pub(super) async fn resolve_owner(
    socket: &Entity<SocketClient>,
    session: &str,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<FileOwnership, RpcFailure> {
    let call = cx.update(|cx| {
        socket.read(cx).call::<FileOwnership>(
            "files",
            "owner",
            json!({ "session": session, "expectedSource": source }),
            None,
        )
    });
    match call.await {
        Outcome::Ok(owner) => Ok(owner),
        Outcome::Failed(error) => Err(RpcFailure::from_call_failure(error)),
        Outcome::Aborted => Err(RpcFailure::aborted(
            "The connection dropped while resolving the folder owner.",
        )),
    }
}

/// Fetches all requested directories via single-RTT `files/listBatch`, following any `remainingDirs` chunks.
/// Falls back cleanly to bounded parallel `files/list` ONLY if the first call gets `NotFound` for `listBatch`
/// (an older remote host that has not been upgraded yet).
pub(super) async fn fetch_all_batches(
    socket: &Entity<SocketClient>,
    session: &str,
    initial_dirs: Vec<String>,
    include_excluded: bool,
    descending: bool,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<(HashMap<String, FileListing>, Vec<String>), RpcFailure> {
    let mut directories = HashMap::new();
    let mut missing = Vec::new();
    let mut seen_missing = HashSet::new();
    let mut pending = initial_dirs;

    for chunk in 0..MAX_BATCH_CHUNKS {
        if pending.is_empty() {
            break;
        }
        let args = json!({
            "session": session,
            "dirs": pending,
            "includeExcluded": include_excluded,
            "descending": descending,
            "expectedSource": source,
        });
        let call = cx.update(|cx| {
            socket
                .read(cx)
                .call::<FileBatchListing>("files", "listBatch", args, None)
        });
        match call.await {
            Outcome::Ok(batch) => {
                directories.extend(batch.directories);
                for dir in batch.missing_dirs {
                    if seen_missing.insert(dir.clone()) {
                        missing.push(dir);
                    }
                }
                pending = batch.remaining_dirs;
            }
            Outcome::Failed(error) if chunk == 0 && is_missing_list_batch_error(&error) => {
                return fetch_via_single_list_fallback(
                    socket,
                    session,
                    &pending,
                    include_excluded,
                    descending,
                    source,
                    cx,
                )
                .await;
            }
            Outcome::Failed(error) => return Err(RpcFailure::from_call_failure(error)),
            Outcome::Aborted => {
                return Err(RpcFailure::aborted(
                    "The connection dropped; click Refresh to retry.",
                ));
            }
        }
    }
    Ok((directories, missing))
}

async fn fetch_via_single_list_fallback(
    socket: &Entity<SocketClient>,
    session: &str,
    dirs: &[String],
    include_excluded: bool,
    descending: bool,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<(HashMap<String, FileListing>, Vec<String>), RpcFailure> {
    let mut seen = HashSet::new();
    let mut unique = Vec::new();
    for dir in dirs {
        if seen.insert(dir.clone()) {
            unique.push(dir.clone());
            if unique.len() >= MAX_FALLBACK_DIRS {
                break;
            }
        }
    }

    let mut directories = HashMap::new();
    let mut missing = Vec::new();
    let mut seen_missing = HashSet::new();

    // Dispatch up to `FALLBACK_CONCURRENCY` single-directory `files/list` calls in flight per wave.
    for group in unique.chunks(FALLBACK_CONCURRENCY) {
        let calls: Vec<_> = cx.update(|cx| {
            let client = socket.read(cx);
            group
                .iter()
                .map(|dir| {
                    let args = json!({
                        "session": session,
                        "dir": dir,
                        "includeExcluded": include_excluded,
                        "descending": descending,
                        "expectedSource": source,
                    });
                    (
                        dir.clone(),
                        client.call::<FileListing>("files", "list", args, None),
                    )
                })
                .collect()
        });
        for (dir, call) in calls {
            match call.await {
                Outcome::Ok(listing) => {
                    directories.insert(dir, listing);
                }
                Outcome::Failed(error) if !dir.is_empty() && !should_invalidate_source(&error) => {
                    if seen_missing.insert(dir.clone()) {
                        missing.push(dir);
                    }
                }
                Outcome::Failed(error) => return Err(RpcFailure::from_call_failure(error)),
                Outcome::Aborted => {
                    return Err(RpcFailure::aborted(
                        "The connection dropped; click Refresh to retry.",
                    ));
                }
            }
        }
    }
    Ok((directories, missing))
}
