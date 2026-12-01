//! Core state, `FilesTarget`, visibility/target lifecycle, and user interaction handlers for `HybridFilesPane`.
//!
//! Owned by `HybridFrame`. Delegates async backend loading to `loader.rs`, file mutations to `actions.rs`,
//! clipboard/host IPC events to `events.rs`, name filtering to `search.rs`, and GPUI drawing to `render.rs` + `rows.rs`.

use std::collections::HashMap;

use gpui_kit::*;
use serde_json::Value;

use super::actions::{FilesClipboard, InlineAction, InlineActionKind};
use super::cache::{CachedWorkspace, FilesTreeCache};
use super::persistence::FilesTreePrefs;
use super::search::HybridFilesSearch;
pub use super::target::FilesTarget;
use crate::core::socket::client::SocketClient;
use crate::core::socket::connection_state::ConnectionState;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::state::folder_touched::FolderTouched;
use crate::core::state::selected_session::SelectedSession;
use crate::core::state::workspace_panes::WorkspaceKey;
use crate::features::files::entry::FileOwnership;
use crate::features::files::file_tree::{FileTree, RevealStep};
use crate::features::files::tree_codec::TreeSnapshot;

/// Native GPUIKit Files view hosted inside `#native-files-slot`.
pub struct HybridFilesPane {
    pub(super) focus: FocusHandle,
    pub(super) target: FilesTarget,
    pub(super) visible: bool,
    /// Bumped on every tree-load cancellation (target switch, hide, shutdown, refresh, stop).
    pub(super) generation: u64,
    /// Bumped ONLY on target/visibility lifecycle transitions (target switch, hide, shutdown) so tree
    /// refreshes (`FolderTouched`, Sort, Refresh) never strand in-flight searches, actions, or saves.
    pub(super) target_generation: u64,
    pub(super) tree: FileTree,
    pub(super) cache: FilesTreeCache,
    pub(super) unmaterialized: bool,
    pub(super) include_excluded: bool,
    pub(super) descending: bool,
    pub(super) selected: Option<String>,
    pub(super) hovered_path: Option<String>,
    pub(super) list: UniformListScrollHandle,
    pub(super) search_list: UniformListScrollHandle,
    pub(super) source: Option<ExpectedRowSource>,
    pub(super) owner: Option<FileOwnership>,
    pub(super) lease: Option<String>,
    /// Holds the active `files/listBatch` + `workspaces/read` + `files/observe` restore/revalidation workflow.
    pub(super) batch_task: Option<Task<()>>,
    /// Per-folder lazy expand or pagination tasks; dropping an entry cancels its socket call.
    pub(super) loads: HashMap<String, Task<()>>,
    /// Holds any in-flight `files/action` or `files/owner` task.
    pub(super) action_task: Option<Task<()>>,
    pub(super) action_error: Option<String>,
    pub(super) inline_action: Option<InlineAction>,
    pub(super) clipboard: Option<FilesClipboard>,
    pub(super) search: HybridFilesSearch,
    pub(super) revealing: Option<String>,
    pub(super) workspace_revision: u64,
    pub(super) workspace_snapshot: Option<Value>,
    pub(super) workspace_loaded: bool,
    pub(super) last_saved_scroll_y: f32,
    pub(super) save_dirty: bool,
    /// Holds the active target's 400ms debounced `workspaces/save` timer; dropped on switch/hide/shutdown.
    pub(super) save_task: Option<Task<()>>,
    /// Holds outgoing session `workspaces/save` flushes keyed by `WorkspaceKey` so rapid session switching
    /// never cancels an outgoing session's flush. Cleared cleanly in `shutdown`.
    pub(super) flush_tasks: HashMap<WorkspaceKey, Task<()>>,
    socket_sub: Option<Subscription>,
    _heard: [Subscription; 3],
}

impl HybridFilesPane {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let search = HybridFilesSearch::new(window, cx);
        let touched = FolderTouched::global(cx);
        let heard_touched = cx.observe(&touched, |pane, touched, cx| {
            let touched_session = touched.read(cx).session();
            if pane.visible
                && !pane.target.is_folder_view()
                && touched_session.is_some()
                && touched_session == pane.target.session_id.as_deref()
            {
                pane.refresh_keeping_state(cx);
            }
        });
        let selected = SelectedSession::global(cx);
        let heard_selected = cx.observe(&selected, |pane, selected, cx| {
            let sid = selected.read(cx).session_id().map(str::to_owned);
            let source = selected.read(cx).source().cloned();
            pane.sync_source_from_selected(sid.as_deref(), source, cx);
        });
        let release = cx.on_release(|pane, cx| {
            pane.shutdown(cx);
        });
        let mut pane = Self {
            focus: cx.focus_handle(),
            target: FilesTarget::default(),
            visible: false,
            generation: 0,
            target_generation: 0,
            tree: FileTree::default(),
            cache: FilesTreeCache::default(),
            unmaterialized: false,
            include_excluded: true,
            descending: false,
            selected: None,
            hovered_path: None,
            list: UniformListScrollHandle::new(),
            search_list: UniformListScrollHandle::new(),
            source: None,
            owner: None,
            lease: None,
            batch_task: None,
            loads: HashMap::new(),
            action_task: None,
            action_error: None,
            inline_action: None,
            clipboard: None,
            search,
            revealing: None,
            workspace_revision: 0,
            workspace_snapshot: None,
            workspace_loaded: false,
            last_saved_scroll_y: 0.0,
            save_dirty: false,
            save_task: None,
            flush_tasks: HashMap::new(),
            socket_sub: None,
            _heard: [heard_touched, heard_selected, release],
        };
        pane.ensure_socket_subscription(cx);
        pane
    }

    /// Releases every active watch lease, search cursor, and task when the window tears down.
    pub fn shutdown(&mut self, cx: &App) {
        self.generation = self.generation.wrapping_add(1);
        self.target_generation = self.target_generation.wrapping_add(1);
        self.batch_task = None;
        self.loads.clear();
        self.action_task = None;
        self.save_task = None;
        self.flush_tasks.clear();
        self.release_watch(cx);
        self.release_search(cx);
    }

    /// Shows or hides the pane as `#native-files-slot` appears or disappears; hidden panes keep zero active leases.
    pub fn set_visible(&mut self, visible: bool, cx: &mut Context<Self>) {
        if self.visible == visible {
            return;
        }
        self.visible = visible;
        if !visible {
            self.snapshot_into_cache();
            self.flush_save_now(cx);
            self.generation = self.generation.wrapping_add(1);
            self.target_generation = self.target_generation.wrapping_add(1);
            self.batch_task = None;
            self.loads.clear();
            self.action_task = None;
            self.release_watch(cx);
            self.release_search(cx);
        } else {
            self.ensure_socket_subscription(cx);
            if self.target.rpc_session().is_some() {
                self.activate_current_target(cx);
            }
        }
        cx.notify();
    }

    /// Switches the displayed session or folder-view target, flushing outgoing state and restoring the incoming tree.
    pub fn set_target(&mut self, next: FilesTarget, window: &mut Window, cx: &mut Context<Self>) {
        if !self.target.identity_changed(&next) {
            if self.target.read_only_reason != next.read_only_reason {
                self.target.read_only_reason = next.read_only_reason;
                cx.notify();
            }
            return;
        }
        // Persist outgoing target into LRU cache and flush any debounced SQLite tree save before switching.
        self.snapshot_into_cache();
        self.flush_save_now(cx);
        self.release_watch(cx);
        self.clear_search(window, cx);
        self.generation = self.generation.wrapping_add(1);
        self.target_generation = self.target_generation.wrapping_add(1);
        self.batch_task = None;
        self.loads.clear();
        self.action_task = None;
        self.action_error = None;
        self.inline_action = None;
        self.revealing = None;
        self.hovered_path = None;
        self.unmaterialized = false;
        self.source = None;
        self.owner = None;
        self.workspace_revision = 0;
        self.workspace_snapshot = None;
        self.workspace_loaded = false;
        self.last_saved_scroll_y = 0.0;
        self.save_dirty = false;
        self.save_task = None;
        self.selected = None;
        self.tree = FileTree::default();
        self.target = next;

        self.ensure_socket_subscription(cx);
        if self.visible && self.target.rpc_session().is_some() {
            self.activate_current_target(cx);
        } else {
            self.emit_selected_path(cx);
        }
        cx.notify();
    }

    /// Attaches the `SocketClient` connection observer once the backend launcher has started the global client.
    pub fn ensure_socket_subscription(&mut self, cx: &mut Context<Self>) {
        if self.socket_sub.is_some() {
            return;
        }
        let Some(socket) = SocketClient::try_global(cx) else {
            return;
        };
        self.socket_sub = Some(
            cx.subscribe(&socket, |pane, _, state: &ConnectionState, cx| {
                pane.on_connection_state(state, cx);
            }),
        );
    }

    /// Drops dead connection-owned leases/cursors/source on socket disconnect, and recovers cleanly on reconnect
    /// without blanking an already-loaded visible tree.
    pub(super) fn on_connection_state(&mut self, state: &ConnectionState, cx: &mut Context<Self>) {
        if !matches!(state, ConnectionState::Connected { .. }) {
            // Connection-scoped resources died with the socket; drop them without sending RPCs on a closed socket.
            self.lease = None;
            self.search.next_search_id = None;
            self.source = None;
            self.owner = None;
            return;
        }
        if self.visible
            && self.target.rpc_session().is_some()
            && (!self.tree.is_root_loaded() || self.lease.is_none())
        {
            self.source = None;
            self.owner = None;
            if self.tree.is_root_loaded() {
                self.revalidate_in_background(cx);
            } else {
                self.activate_current_target(cx);
            }
        }
    }

    /// Re-validates the visible tree silently without collapsing open folders.
    pub fn refresh_keeping_state(&mut self, cx: &mut Context<Self>) {
        if !self.visible || self.target.rpc_session().is_none() {
            return;
        }
        if !self.tree.is_root_loaded() {
            self.activate_current_target(cx);
            return;
        }
        self.generation = self.generation.wrapping_add(1);
        self.loads.clear();
        self.unmaterialized = false;
        self.revalidate_in_background(cx);
        cx.notify();
    }

    /// Cancels in-flight listing loads (toolbar stop button).
    pub(super) fn stop_loading(&mut self, cx: &mut Context<Self>) {
        self.generation = self.generation.wrapping_add(1);
        self.batch_task = None;
        self.loads.clear();
        self.tree.clear_loading();
        cx.notify();
    }

    /// Toggles whether git-ignored / `.git` entries are shown, saves prefs, and refreshes.
    pub(super) fn toggle_excluded(&mut self, cx: &mut Context<Self>) {
        self.include_excluded = !self.include_excluded;
        self.mark_workspace_dirty(cx);
        self.refresh_keeping_state(cx);
        if self.search.is_active() {
            let query = self.search.query.clone();
            self.search.query.clear();
            self.on_filter_changed(query, cx);
        }
    }

    /// Toggles A–Z / Z–A sorting, saves prefs, and refreshes.
    pub(super) fn toggle_sort(&mut self, cx: &mut Context<Self>) {
        self.descending = !self.descending;
        self.mark_workspace_dirty(cx);
        self.refresh_keeping_state(cx);
    }

    pub(super) fn is_busy(&self) -> bool {
        self.batch_task.is_some() || !self.loads.is_empty() || self.tree.is_loading()
    }

    pub(super) fn set_selected(&mut self, path: Option<String>, cx: &mut Context<Self>) {
        self.set_selected_with_kind(path, None, cx);
    }

    /// Updates selection and pushes `filesSelectedPath` with an optional pre-refresh `is_directory` override
    /// (so newly created/renamed folders are not momentarily treated as files before the tree refreshes).
    pub(super) fn set_selected_with_kind(
        &mut self,
        path: Option<String>,
        is_dir_override: Option<bool>,
        cx: &mut Context<Self>,
    ) {
        if self.selected != path {
            self.selected = path;
            self.emit_selected_path_with(is_dir_override, cx);
            self.mark_workspace_dirty(cx);
        }
    }

    /// Handles clicking a tree entry: folders toggle lazy expand/collapse; files select and open in SvelteKit editor.
    pub(super) fn clicked_row(
        &mut self,
        path: String,
        is_directory: bool,
        click_count: usize,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        window.focus(&self.focus, cx);
        self.set_selected(Some(path.clone()), cx);
        if is_directory {
            match self.tree.toggle(&path) {
                Some(dir) => self.load_dir(dir, None, cx),
                None => self.cancel_descendant_loads(&path),
            }
            self.mark_workspace_dirty(cx);
        } else {
            self.emit_open_file(&path, click_count > 1, cx);
        }
        cx.notify();
    }

    /// Cancels in-flight single-folder loads for `dir` and all of its descendants after collapsing `dir`.
    pub(super) fn cancel_descendant_loads(&mut self, dir: &str) {
        let prefix = format!("{dir}/");
        self.loads
            .retain(|loaded_dir, _| loaded_dir != dir && !loaded_dir.starts_with(&prefix));
    }

    /// Loads the next cursor page for a truncated directory.
    pub(super) fn load_more_dir(&mut self, dir: &str, cx: &mut Context<Self>) {
        if let Some(cursor) = self.tree.more(dir) {
            self.load_dir(dir.to_string(), Some(cursor), cx);
            cx.notify();
        }
    }

    /// Ensures `parent` (if any) is expanded after creating an item inside it, then refreshes silently.
    pub(super) fn ensure_expanded_and_refresh(
        &mut self,
        parent: Option<String>,
        cx: &mut Context<Self>,
    ) {
        if let Some(dir) = parent
            && self.tree.entry_state(&dir) == Some((true, false))
        {
            self.tree.toggle(&dir);
        }
        self.refresh_keeping_state(cx);
    }

    /// Expands ancestors of `path` and scrolls directly to it (used when clicking a folder in filter results).
    pub(super) fn reveal_in_tree(&mut self, path: String, cx: &mut Context<Self>) {
        self.revealing = Some(path);
        self.continue_reveal(cx);
    }

    pub(super) fn continue_reveal(&mut self, cx: &mut Context<Self>) {
        let Some(path) = self.revealing.clone() else {
            return;
        };
        if !self.visible || !self.tree.is_root_loaded() {
            return;
        }
        match self.tree.reveal(&path) {
            RevealStep::Load { dir, cursor } => self.load_dir(dir, cursor, cx),
            RevealStep::Waiting => {}
            RevealStep::Ready => {
                self.set_selected(Some(path.clone()), cx);
                self.revealing = None;
                if let Some(ix) = self.tree.hybrid_entry_index(&path) {
                    self.list.scroll_to_item(ix, ScrollStrategy::Center);
                }
            }
            RevealStep::Missing => self.revealing = None,
        }
        cx.notify();
    }

    /// Handles keyboard navigation (`Up`, `Down`, `Left`, `Right`, `Enter`, `F2`, `Escape`).
    pub(super) fn key_down(
        &mut self,
        event: &KeyDownEvent,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.inline_action.is_some() {
            if event.keystroke.key == "escape" {
                self.cancel_inline_action(window, cx);
                cx.stop_propagation();
            }
            return;
        }
        if self.search.is_active() {
            if event.keystroke.key == "escape" {
                self.clear_search(window, cx);
                cx.stop_propagation();
            }
            return;
        }
        match event.keystroke.key.as_str() {
            "up" | "down" => {
                let delta = if event.keystroke.key == "up" { -1 } else { 1 };
                if let Some((path, _, ix)) =
                    self.tree.hybrid_adjacent(self.selected.as_deref(), delta)
                {
                    self.set_selected(Some(path), cx);
                    self.list.scroll_to_item(ix, ScrollStrategy::Center);
                }
            }
            "enter" | "right" => {
                if let Some(path) = self.selected.clone()
                    && let Some((folder, open)) = self.tree.entry_state(&path)
                {
                    if folder && !open {
                        if let Some(dir) = self.tree.toggle(&path) {
                            self.load_dir(dir, None, cx);
                        }
                        self.mark_workspace_dirty(cx);
                    } else if !folder && event.keystroke.key == "enter" {
                        self.emit_open_file(&path, true, cx);
                    }
                }
            }
            "left" => {
                if let Some(path) = self.selected.clone() {
                    if self.tree.entry_state(&path) == Some((true, true)) {
                        self.tree.toggle(&path);
                        self.cancel_descendant_loads(&path);
                        self.mark_workspace_dirty(cx);
                    } else if let Some((parent, _)) = path.rsplit_once('/') {
                        self.set_selected(Some(parent.to_string()), cx);
                        if let Some(ix) = self.tree.hybrid_entry_index(parent) {
                            self.list.scroll_to_item(ix, ScrollStrategy::Center);
                        }
                    }
                }
            }
            "f2" => {
                if let Some(path) = self.selected.clone() {
                    self.begin_inline_action(InlineActionKind::Rename, path, window, cx);
                }
            }
            _ => return,
        }
        cx.stop_propagation();
        cx.notify();
    }

    pub(super) fn current_scroll_y(&self) -> f32 {
        f32::from(self.list.0.borrow().base_handle.offset().y)
    }

    pub(super) fn set_scroll_y(&self, scroll_y: f32) {
        if !scroll_y.is_finite() {
            return;
        }
        let offset = self.list.0.borrow().base_handle.offset();
        self.list
            .0
            .borrow()
            .base_handle
            .set_offset(point(offset.x, px(scroll_y)));
    }

    pub(super) fn current_tree_snapshot(&self) -> TreeSnapshot {
        TreeSnapshot {
            expanded_paths: self.tree.expanded_paths(),
            selected_path: self.selected.clone(),
            scroll: self.current_scroll_y(),
        }
    }

    pub(super) fn current_prefs(&self) -> FilesTreePrefs {
        FilesTreePrefs {
            include_excluded: self.include_excluded,
            descending: self.descending,
        }
    }

    /// Effective checkout root for `openFile`, `filesSelectedPath`, and SQLite workspace persistence: prefers
    /// `target.checkout_root`, falling back to `owner.checkout_root` resolved via `files/owner` for mirrored
    /// remote sessions whose local `session_info.checkout_root` row is `NULL`.
    pub(super) fn effective_checkout_root(&self) -> Option<&str> {
        self.target
            .checkout_root
            .as_deref()
            .filter(|root| !root.is_empty())
            .or_else(|| {
                self.owner
                    .as_ref()
                    .map(|owner| owner.checkout_root.as_str())
                    .filter(|root| !root.is_empty())
            })
    }

    /// Workspace persistence key using `effective_checkout_root()` so remote mirrored sessions persist and
    /// restore their expanded folders, selection, and scroll offset identically to local sessions.
    pub(super) fn effective_workspace_key(&self) -> Option<WorkspaceKey> {
        self.target
            .workspace_key_for_root(self.effective_checkout_root())
    }

    pub(super) fn snapshot_into_cache(&mut self) {
        if !self.tree.is_root_loaded() {
            return;
        }
        let Some(key) = self.target.cache_key() else {
            return;
        };
        self.cache.put(
            key,
            CachedWorkspace::new(
                self.tree.snapshot_listings(),
                self.tree.expanded_paths(),
                self.selected.clone(),
                self.current_scroll_y(),
                self.include_excluded,
                self.descending,
            )
            .with_owner(self.owner.clone()),
        );
    }

    /// True when the user scrolled more than 1px since the last restored/saved scroll offset, so hide or
    /// session switch persists scroll-only changes without creating scroll-event churn.
    pub(super) fn needs_scroll_flush(&self) -> bool {
        self.tree.is_root_loaded()
            && (self.current_scroll_y() - self.last_saved_scroll_y).abs() > 1.0
    }

    /// Guard checked by async tree-load callbacks before mutating `HybridFilesPane`: stale tree generations or hidden panes drop replies.
    pub(super) fn accepts_reply(&self, generation: u64) -> bool {
        self.visible && self.generation == generation
    }

    /// Guard checked by async search callbacks: independent of `generation` so tree refreshes never strand `"Searching…"`.
    pub(super) fn accepts_search_reply(
        &self,
        target_generation: u64,
        search_generation: u64,
    ) -> bool {
        self.visible
            && self.target_generation == target_generation
            && self.search.generation == search_generation
    }
}

impl Focusable for HybridFilesPane {
    fn focus_handle(&self, _: &App) -> FocusHandle {
        self.focus.clone()
    }
}
