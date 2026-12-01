//! Async backend loading, warm/cold `files/listBatch` restore, `files/observe` leases, single-folder lazy loads,
//! and debounced `workspaces/save` persistence for `HybridFilesPane`.
//!
//! All async tasks live in owned fields on `HybridFilesPane` and check `pane.accepts_reply(generation)` before
//! mutating state so rapid session switching drops stale replies and releases leaked leases immediately.

use std::collections::{HashMap, HashSet};

use gpui_kit::*;
use serde_json::{Value, json};

use super::pane::{HybridFilesPane, is_unmaterialized_error};
use super::persistence::{SAVE_DEBOUNCE, read_workspace_tree, save_workspace_tree};
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::state::selected_session::SelectedSession;
use crate::features::files::entry::{FileBatchListing, FileListing, ObservedRoot, PageCursor};
use crate::features::files::file_tree::FileTree;

/// Hard ceiling on follow-up `files/listBatch` chunks per restore to avoid runaway loops on malformed replies.
const MAX_BATCH_CHUNKS: usize = 16;

impl HybridFilesPane {
    pub(super) fn sync_source_from_selected(
        &mut self,
        selected_session_id: Option<&str>,
        selected_source: Option<ExpectedRowSource>,
        cx: &mut Context<Self>,
    ) {
        if self.target.is_folder_view() || self.target.is_local() {
            return;
        }
        let Some(session_id) = self.target.session_id.as_deref() else {
            return;
        };
        if selected_session_id != Some(session_id) {
            return;
        }
        if let Some(source) = selected_source
            && source.generation > 0
            && source.route_machine.as_deref() == self.target.machine.as_deref()
            && self.source.as_ref() != Some(&source)
        {
            self.source = Some(source);
            if self.visible && !self.tree.is_root_loaded() && self.batch_task.is_none() {
                self.activate_current_target(cx);
            }
        }
    }

    pub(super) fn activate_current_target(&mut self, cx: &mut Context<Self>) {
        let Some(cache_key) = self.target.cache_key() else {
            return;
        };
        if let Some(cached) = self.cache.get(&cache_key) {
            // Warm switch: paint saved expanded tree, selection, and scroll offset immediately on frame 1.
            self.unmaterialized = false;
            self.include_excluded = cached.include_excluded;
            self.descending = cached.descending;
            self.tree
                .restore_atomic(cached.listings, cached.expanded_paths);
            self.selected = cached.selected_path;
            self.set_scroll_y(cached.scroll_y);
            self.emit_selected_path(cx);
            self.revalidate_in_background(cx);
            cx.notify();
            return;
        }
        // Cold switch: read persisted workspace tree and fetch root + expanded folders in one batched call.
        self.load_workspace_cold(cx);
    }

    fn load_workspace_cold(&mut self, cx: &mut Context<Self>) {
        let Some(session) = self.target.rpc_session().map(str::to_owned) else {
            return;
        };
        let Some(socket) = SocketClient::try_global(cx) else {
            return;
        };
        let bulk = SocketClient::try_bulk(cx).unwrap_or_else(|| socket.clone());
        let generation = self.generation;
        let workspace_key = self.target.workspace_key();
        let route_machine = (!self.target.is_folder_view() && !self.target.is_local())
            .then(|| self.target.machine.clone())
            .flatten();
        let initial_source = self.current_known_source(cx);
        let default_prefs = self.current_prefs();
        self.unmaterialized = false;
        self.tree.start();
        cx.notify();

        self.batch_task = Some(cx.spawn(async move |pane, cx| {
            let loaded_ws = match workspace_key {
                Some(key) => read_workspace_tree(bulk, key, cx).await,
                None => None,
            };
            let prefs = loaded_ws
                .as_ref()
                .and_then(|ws| ws.prefs)
                .unwrap_or(default_prefs);
            let saved_tree = loaded_ws
                .as_ref()
                .map(|ws| ws.tree.clone())
                .unwrap_or_default();

            let source =
                match resolve_source(&socket, route_machine.as_deref(), initial_source, cx).await {
                    Ok(source) => source,
                    Err(error) => {
                        let _ = pane.update(cx, |pane, cx| {
                            if pane.accepts_reply(generation) {
                                pane.batch_task = None;
                                pane.apply_root_error(error, cx);
                            }
                        });
                        return;
                    }
                };

            let lease_id = match acquire_observe(&socket, &session, source.as_ref(), cx).await {
                Ok(id) => Some(id),
                Err(error) if is_unmaterialized_error(&error) => {
                    let _ = pane.update(cx, |pane, cx| {
                        if pane.accepts_reply(generation) {
                            pane.batch_task = None;
                            pane.unmaterialized = true;
                            pane.tree = FileTree::default();
                            cx.notify();
                        }
                    });
                    return;
                }
                Err(_) => None,
            };

            let mut dirs = Vec::with_capacity(saved_tree.expanded_paths.len() + 1);
            dirs.push(String::new());
            dirs.extend(saved_tree.expanded_paths.iter().cloned());

            let batch = fetch_all_batches(
                &socket,
                &session,
                dirs,
                prefs.include_excluded,
                prefs.descending,
                source.as_ref(),
                cx,
            )
            .await;

            let _ = pane.update(cx, |pane, cx| {
                if !pane.accepts_reply(generation) {
                    if let Some(id) = lease_id {
                        release_lease_now(id, cx);
                    }
                    return;
                }
                pane.batch_task = None;
                pane.source = source;
                if let Some(id) = lease_id {
                    pane.replace_lease(Some(id), cx);
                }
                if let Some(ws) = loaded_ws {
                    pane.workspace_revision = ws.revision;
                    pane.workspace_snapshot = ws.raw_snapshot;
                    pane.workspace_loaded = true;
                }
                pane.include_excluded = prefs.include_excluded;
                pane.descending = prefs.descending;
                match batch {
                    Ok((directories, _missing)) => {
                        pane.unmaterialized = false;
                        pane.tree
                            .restore_atomic(directories, saved_tree.expanded_paths);
                        pane.selected = saved_tree
                            .selected_path
                            .filter(|path| pane.tree.entry_state(path).is_some());
                        pane.set_scroll_y(saved_tree.scroll);
                        pane.snapshot_into_cache();
                        pane.emit_selected_path(cx);
                        pane.continue_reveal(cx);
                    }
                    Err(error) => pane.apply_root_error(error, cx),
                }
                cx.notify();
            });
        }));
    }

    pub(super) fn revalidate_in_background(&mut self, cx: &mut Context<Self>) {
        let Some(session) = self.target.rpc_session().map(str::to_owned) else {
            return;
        };
        let Some(socket) = SocketClient::try_global(cx) else {
            return;
        };
        let bulk = SocketClient::try_bulk(cx).unwrap_or_else(|| socket.clone());
        let generation = self.generation;
        let workspace_key = (!self.workspace_loaded)
            .then(|| self.target.workspace_key())
            .flatten();
        let need_lease = self.lease.is_none();
        let route_machine = (!self.target.is_folder_view() && !self.target.is_local())
            .then(|| self.target.machine.clone())
            .flatten();
        let initial_source = self.current_known_source(cx);
        let include_excluded = self.include_excluded;
        let descending = self.descending;
        let mut dirs = vec![String::new()];
        dirs.extend(self.tree.expanded_paths());

        self.batch_task = Some(cx.spawn(async move |pane, cx| {
            let loaded_ws = match workspace_key {
                Some(key) => read_workspace_tree(bulk, key, cx).await,
                None => None,
            };
            let source =
                match resolve_source(&socket, route_machine.as_deref(), initial_source, cx).await {
                    Ok(source) => source,
                    Err(error) => {
                        let _ = pane.update(cx, |pane, cx| {
                            if pane.accepts_reply(generation) {
                                pane.batch_task = None;
                                pane.action_error = Some(error);
                                cx.notify();
                            }
                        });
                        return;
                    }
                };
            let lease_id = if need_lease {
                acquire_observe(&socket, &session, source.as_ref(), cx)
                    .await
                    .ok()
            } else {
                None
            };
            let batch = fetch_all_batches(
                &socket,
                &session,
                dirs,
                include_excluded,
                descending,
                source.as_ref(),
                cx,
            )
            .await;

            let _ = pane.update(cx, |pane, cx| {
                if !pane.accepts_reply(generation) {
                    if let Some(id) = lease_id {
                        release_lease_now(id, cx);
                    }
                    return;
                }
                pane.batch_task = None;
                pane.source = source;
                if let Some(id) = lease_id {
                    pane.replace_lease(Some(id), cx);
                }
                if let Some(ws) = loaded_ws
                    && !pane.workspace_loaded
                {
                    pane.workspace_revision = ws.revision;
                    pane.workspace_snapshot = ws.raw_snapshot;
                    pane.workspace_loaded = true;
                }
                match batch {
                    Ok((directories, missing)) => {
                        pane.unmaterialized = false;
                        pane.tree.merge_listings(directories, &missing);
                        if pane
                            .selected
                            .as_deref()
                            .is_some_and(|path| pane.tree.entry_state(path).is_none())
                        {
                            pane.selected = None;
                            pane.emit_selected_path(cx);
                        }
                        pane.snapshot_into_cache();
                    }
                    Err(error) if is_unmaterialized_error(&error) => {
                        pane.unmaterialized = true;
                        pane.tree = FileTree::default();
                    }
                    Err(error) => pane.action_error = Some(error),
                }
                cx.notify();
            });
        }));
    }

    pub(super) fn load_dir(
        &mut self,
        dir: String,
        cursor: Option<PageCursor>,
        cx: &mut Context<Self>,
    ) {
        let (Some(session), Some(socket)) = (
            self.target.rpc_session().map(str::to_owned),
            SocketClient::try_global(cx),
        ) else {
            self.tree
                .loaded(&dir, Err("The backend isn't running.".into()));
            return;
        };
        if !self.visible {
            return;
        }
        let generation = self.generation;
        let args = json!({
            "session": session,
            "dir": dir,
            "includeExcluded": self.include_excluded,
            "descending": self.descending,
            "cursor": cursor,
            "expectedSource": self.source,
            "expectedOwner": self.owner,
        });
        let call = socket
            .read(cx)
            .call::<FileListing>("files", "list", args, None);
        let at = dir.clone();
        let task = cx.spawn(async move |pane, cx| {
            let outcome = call.await;
            let _ = pane.update(cx, |pane, cx| {
                if !pane.accepts_reply(generation) {
                    return;
                }
                pane.loads.remove(&at);
                let answer = match outcome {
                    Outcome::Ok(listing) => Ok(listing),
                    Outcome::Failed(failure) if failure.message.contains("cursor_changed") => {
                        pane.refresh_keeping_state(cx);
                        return;
                    }
                    Outcome::Failed(failure) => Err(failure.message),
                    Outcome::Aborted => {
                        Err("The connection dropped; reopen this folder to retry.".into())
                    }
                };
                pane.tree.loaded(&at, answer);
                pane.snapshot_into_cache();
                pane.continue_reveal(cx);
                cx.notify();
            });
        });
        self.loads.insert(dir, task);
    }

    pub(super) fn mark_workspace_dirty(&mut self, cx: &mut Context<Self>) {
        self.snapshot_into_cache();
        let Some(key) = self.target.workspace_key() else {
            return;
        };
        let Some(socket) = SocketClient::try_bulk(cx).or_else(|| SocketClient::try_global(cx))
        else {
            return;
        };
        self.save_dirty = true;
        let tree = self.current_tree_snapshot();
        let prefs = self.current_prefs();
        let revision = self.workspace_revision;
        let base_snapshot = self.workspace_snapshot.clone();
        let generation = self.generation;
        self.save_task = Some(cx.spawn(async move |pane, cx| {
            cx.background_executor().timer(SAVE_DEBOUNCE).await;
            let saved = save_workspace_tree(
                socket,
                key.clone(),
                revision,
                base_snapshot,
                tree,
                prefs,
                cx,
            )
            .await;
            let _ = pane.update(cx, |pane, _| {
                if pane.generation == generation
                    && pane.target.workspace_key().as_ref() == Some(&key)
                {
                    pane.save_task = None;
                    if let Some((next_rev, merged)) = saved {
                        pane.workspace_revision = next_rev;
                        pane.workspace_snapshot = Some(merged);
                        pane.workspace_loaded = true;
                        pane.save_dirty = false;
                    }
                }
            });
        }));
    }

    /// Immediately flushes a pending debounced save when hiding or switching sessions.
    pub(super) fn flush_save_now(&mut self, cx: &mut Context<Self>) {
        if !self.save_dirty {
            return;
        }
        self.save_dirty = false;
        let Some(key) = self.target.workspace_key() else {
            self.save_task = None;
            return;
        };
        let Some(socket) = SocketClient::try_bulk(cx).or_else(|| SocketClient::try_global(cx))
        else {
            self.save_task = None;
            return;
        };
        let tree = self.current_tree_snapshot();
        let prefs = self.current_prefs();
        let revision = self.workspace_revision;
        let base_snapshot = self.workspace_snapshot.clone();
        self.save_task = Some(cx.spawn(async move |pane, cx| {
            let saved = save_workspace_tree(
                socket,
                key.clone(),
                revision,
                base_snapshot,
                tree,
                prefs,
                cx,
            )
            .await;
            let _ = pane.update(cx, |pane, _| {
                if pane.target.workspace_key().as_ref() == Some(&key)
                    && let Some((next_rev, merged)) = saved
                {
                    pane.workspace_revision = next_rev;
                    pane.workspace_snapshot = Some(merged);
                    pane.workspace_loaded = true;
                }
            });
        }));
    }

    pub(super) fn replace_lease(&mut self, next: Option<String>, cx: &App) {
        if let Some(old) = self.lease.take() {
            release_lease_now(old, cx);
        }
        self.lease = next;
    }

    pub(super) fn release_watch(&mut self, cx: &App) {
        self.replace_lease(None, cx);
    }

    fn apply_root_error(&mut self, error: String, cx: &mut Context<Self>) {
        if is_unmaterialized_error(&error) {
            self.unmaterialized = true;
            self.tree = FileTree::default();
        } else {
            self.unmaterialized = false;
            self.tree.start();
            self.tree.loaded("", Err(error));
        }
        cx.notify();
    }

    fn current_known_source(&self, cx: &App) -> Option<ExpectedRowSource> {
        if let Some(source) = &self.source {
            return Some(source.clone());
        }
        if self.target.is_folder_view() || self.target.is_local() {
            return None;
        }
        let selected = SelectedSession::try_global(cx)?;
        let selected = selected.read(cx);
        if selected.session_id() == self.target.session_id.as_deref()
            && let Some(source) = selected.source()
            && source.generation > 0
            && source.route_machine.as_deref() == self.target.machine.as_deref()
        {
            return Some(source.clone());
        }
        None
    }
}

fn release_lease_now(lease: String, cx: &App) {
    if let Some(socket) = SocketClient::try_global(cx) {
        socket
            .read(cx)
            .call::<Value>("files", "unobserve", json!({ "lease": lease }), None)
            .ignore_reply();
    }
}

async fn resolve_source(
    socket: &Entity<SocketClient>,
    route_machine: Option<&str>,
    existing: Option<ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<Option<ExpectedRowSource>, String> {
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
        Outcome::Failed(error) => Err(error.message),
        Outcome::Aborted => Err("The connection dropped while resolving the remote host.".into()),
    }
}

async fn acquire_observe(
    socket: &Entity<SocketClient>,
    session: &str,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<String, String> {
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
        Outcome::Failed(error) => Err(error.message),
        Outcome::Aborted => Err("The connection dropped.".into()),
    }
}

async fn fetch_all_batches(
    socket: &Entity<SocketClient>,
    session: &str,
    initial_dirs: Vec<String>,
    include_excluded: bool,
    descending: bool,
    source: Option<&ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<(HashMap<String, FileListing>, Vec<String>), String> {
    let mut directories = HashMap::new();
    let mut missing = Vec::new();
    let mut seen_missing = HashSet::new();
    let mut pending = initial_dirs;

    for _ in 0..MAX_BATCH_CHUNKS {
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
            Outcome::Failed(error) => return Err(error.message),
            Outcome::Aborted => {
                return Err("The connection dropped; click Refresh to retry.".into());
            }
        }
    }
    Ok((directories, missing))
}
