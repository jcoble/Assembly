//! Async backend loading, warm/cold `files/listBatch` restore, `files/observe` leases, single-folder lazy loads,
//! and debounced/flushed `workspaces/save` persistence for `HybridFilesPane`.
//!
//! All async tasks live in owned fields on `HybridFilesPane` and check `pane.accepts_reply(generation)` before
//! mutating state so rapid session switching drops stale replies, releases leaked leases, and preserves outgoing
//! `workspaces/save` flushes in `flush_tasks`.

use gpui_kit::*;
use serde_json::json;

use super::pane::HybridFilesPane;
use super::persistence::{SAVE_DEBOUNCE, read_workspace_tree, save_workspace_tree};
use super::rpc::{
    RpcFailure, acquire_observe, fetch_all_batches, release_lease_now, resolve_owner,
    resolve_source, should_invalidate_source,
};
use super::target::is_unmaterialized_error;
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::state::selected_session::SelectedSession;
use crate::features::files::entry::{FileListing, PageCursor};
use crate::features::files::file_tree::FileTree;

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
            // Warm switch: paint saved expanded tree, selection, owner, and scroll offset immediately on frame 1.
            self.unmaterialized = false;
            self.include_excluded = cached.include_excluded;
            self.descending = cached.descending;
            self.owner = cached.owner;
            self.tree
                .restore_atomic(cached.listings, cached.expanded_paths);
            self.selected = cached.selected_path;
            self.set_scroll_y(cached.scroll_y);
            self.last_saved_scroll_y = cached.scroll_y;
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
        let target_for_key = self.target.clone();
        let initial_owner = self.owner.clone();
        let need_owner = !self.target.is_folder_view() && self.effective_checkout_root().is_none();
        let route_machine = (!self.target.is_folder_view() && !self.target.is_local())
            .then(|| self.target.machine.clone())
            .flatten();
        let initial_source = self.current_known_source(cx);
        let default_prefs = self.current_prefs();
        self.unmaterialized = false;
        self.tree.start();
        cx.notify();

        self.batch_task = Some(cx.spawn(async move |pane, cx| {
            let source =
                match resolve_source(&socket, route_machine.as_deref(), initial_source, cx).await {
                    Ok(source) => source,
                    Err(failure) => {
                        let _ = pane.update(cx, |pane, cx| {
                            if pane.accepts_reply(generation) {
                                pane.batch_task = None;
                                pane.apply_root_failure(failure, cx);
                            }
                        });
                        return;
                    }
                };

            let owner = if need_owner {
                match resolve_owner(&socket, &session, source.as_ref(), cx).await {
                    Ok(owner) => Some(owner),
                    Err(failure) if is_unmaterialized_error(&failure.message) => {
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
                    Err(failure) if failure.invalidate_source => {
                        let _ = pane.update(cx, |pane, cx| {
                            if pane.accepts_reply(generation) {
                                pane.batch_task = None;
                                pane.apply_root_failure(failure, cx);
                            }
                        });
                        return;
                    }
                    Err(_) => initial_owner,
                }
            } else {
                initial_owner
            };

            let workspace_key = target_for_key
                .workspace_key_for_root(owner.as_ref().map(|o| o.checkout_root.as_str()));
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

            let lease_id = match acquire_observe(&socket, &session, source.as_ref(), cx).await {
                Ok(id) => Some(id),
                Err(failure) if is_unmaterialized_error(&failure.message) => {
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
                Err(failure) if failure.invalidate_source => {
                    let _ = pane.update(cx, |pane, cx| {
                        if pane.accepts_reply(generation) {
                            pane.batch_task = None;
                            pane.apply_root_failure(failure, cx);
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
                if let Some(resolved) = owner {
                    pane.owner = Some(resolved);
                }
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
                        pane.last_saved_scroll_y = saved_tree.scroll;
                        pane.snapshot_into_cache();
                        pane.emit_selected_path(cx);
                        pane.continue_reveal(cx);
                    }
                    Err(failure) => pane.apply_root_failure(failure, cx),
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
        let target_for_key = self.target.clone();
        let initial_owner = self.owner.clone();
        let need_owner = !self.target.is_folder_view() && self.effective_checkout_root().is_none();
        let need_workspace_read = !self.workspace_loaded;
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
            let source =
                match resolve_source(&socket, route_machine.as_deref(), initial_source, cx).await {
                    Ok(source) => source,
                    Err(failure) => {
                        let _ = pane.update(cx, |pane, cx| {
                            if pane.accepts_reply(generation) {
                                pane.batch_task = None;
                                pane.clear_source_if(failure.invalidate_source);
                                pane.action_error = Some(failure.message);
                                cx.notify();
                            }
                        });
                        return;
                    }
                };
            let owner = if need_owner {
                resolve_owner(&socket, &session, source.as_ref(), cx)
                    .await
                    .ok()
                    .or(initial_owner)
            } else {
                initial_owner
            };
            let loaded_ws = if need_workspace_read {
                match target_for_key
                    .workspace_key_for_root(owner.as_ref().map(|o| o.checkout_root.as_str()))
                {
                    Some(key) => read_workspace_tree(bulk, key, cx).await,
                    None => None,
                }
            } else {
                None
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
                let had_owner = pane.owner.is_some();
                if let Some(resolved) = owner {
                    pane.owner = Some(resolved);
                }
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
                        let selection_dropped = pane
                            .selected
                            .as_deref()
                            .is_some_and(|path| pane.tree.entry_state(path).is_none());
                        if selection_dropped {
                            pane.selected = None;
                        }
                        if selection_dropped || (!had_owner && pane.owner.is_some()) {
                            pane.emit_selected_path(cx);
                        }
                        pane.snapshot_into_cache();
                    }
                    Err(failure) if is_unmaterialized_error(&failure.message) => {
                        pane.unmaterialized = true;
                        pane.tree = FileTree::default();
                    }
                    Err(failure) => {
                        pane.clear_source_if(failure.invalidate_source);
                        pane.action_error = Some(failure.message);
                    }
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
                    Outcome::Failed(failure) => {
                        pane.clear_source_if(should_invalidate_source(&failure));
                        Err(failure.message)
                    }
                    Outcome::Aborted => {
                        pane.clear_source_if(true);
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
        let Some(key) = self.effective_workspace_key() else {
            return;
        };
        let Some(socket) = SocketClient::try_bulk(cx).or_else(|| SocketClient::try_global(cx))
        else {
            return;
        };
        self.save_dirty = true;
        let tree = self.current_tree_snapshot();
        let saved_scroll_y = tree.scroll;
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
                    && pane.effective_workspace_key().as_ref() == Some(&key)
                {
                    pane.save_task = None;
                    if let Some((next_rev, merged)) = saved {
                        pane.workspace_revision = next_rev;
                        pane.workspace_snapshot = Some(merged);
                        pane.workspace_loaded = true;
                        pane.last_saved_scroll_y = saved_scroll_y;
                        pane.save_dirty = false;
                    }
                }
            });
        }));
    }

    /// Immediately flushes pending tree edits or scroll-only changes when hiding or switching sessions.
    /// Outgoing flushes live in `flush_tasks` keyed by `WorkspaceKey` so acting in the next session
    /// never cancels the previous session's in-flight `workspaces/save`.
    pub(super) fn flush_save_now(&mut self, cx: &mut Context<Self>) {
        if !self.save_dirty && !self.needs_scroll_flush() {
            return;
        }
        self.save_dirty = false;
        self.save_task = None;
        let Some(key) = self.effective_workspace_key() else {
            return;
        };
        let Some(socket) = SocketClient::try_bulk(cx).or_else(|| SocketClient::try_global(cx))
        else {
            return;
        };
        let tree = self.current_tree_snapshot();
        let saved_scroll_y = tree.scroll;
        let prefs = self.current_prefs();
        let revision = self.workspace_revision;
        let base_snapshot = self.workspace_snapshot.clone();
        let key_for_task = key.clone();
        let task = cx.spawn(async move |pane, cx| {
            let saved = save_workspace_tree(
                socket,
                key_for_task.clone(),
                revision,
                base_snapshot,
                tree,
                prefs,
                cx,
            )
            .await;
            let _ = pane.update(cx, |pane, _| {
                pane.flush_tasks.remove(&key_for_task);
                if pane.effective_workspace_key().as_ref() == Some(&key_for_task)
                    && let Some((next_rev, merged)) = saved
                {
                    pane.workspace_revision = next_rev;
                    pane.workspace_snapshot = Some(merged);
                    pane.workspace_loaded = true;
                    pane.last_saved_scroll_y = saved_scroll_y;
                }
            });
        });
        self.flush_tasks.insert(key, task);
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

    /// Clears cached remote `ExpectedRowSource` and `FileOwnership` after a reconnect or source refusal so the
    /// next Retry/Refresh resolves fresh server authority instead of replaying a stale generation.
    pub(super) fn clear_source_if(&mut self, invalidate: bool) {
        if invalidate {
            self.source = None;
            self.owner = None;
        }
    }

    fn apply_root_failure(&mut self, failure: RpcFailure, cx: &mut Context<Self>) {
        self.clear_source_if(failure.invalidate_source);
        if is_unmaterialized_error(&failure.message) {
            self.unmaterialized = true;
            self.tree = FileTree::default();
        } else {
            self.unmaterialized = false;
            self.tree.start();
            self.tree.loaded("", Err(failure.message));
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
