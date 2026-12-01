//! Workspace tree persistence for `HybridFilesPane` against `.NET`'s `workspaces/read` and `workspaces/save` RPCs.
//!
//! Keeps `tree: { expandedPaths, selectedPath, scroll }` strictly compliant with legacy `TreeSnapshot`'s
//! `deny_unknown_fields`, stores `{ includeExcluded, descending }` in top-level `filesTreePrefs`, preserves all
//! non-tree snapshot fields (editor tabs, chat state, drawer state), and retries once on a CAS revision conflict.

use std::collections::HashSet;
use std::time::Duration;

use gpui_kit::{AsyncApp, Context, Entity};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};

use super::pane::HybridFilesPane;
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::core::state::workspace_panes::WorkspaceKey;
use crate::features::files::tree_codec::TreeSnapshot;

/// Delay before flushing tree expand/select/scroll changes to SQLite via `workspaces/save`.
pub const SAVE_DEBOUNCE: Duration = Duration::from_millis(400);

/// Display preferences saved alongside the tree in top-level `filesTreePrefs` so legacy `TreeSnapshot` stays untouched.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FilesTreePrefs {
    pub include_excluded: bool,
    pub descending: bool,
}

impl Default for FilesTreePrefs {
    fn default() -> Self {
        Self {
            include_excluded: true,
            descending: false,
        }
    }
}

/// Decoded `workspaces/read` result handed back to `HybridFilesPane`.
#[derive(Clone, Default)]
pub struct LoadedWorkspaceTree {
    pub revision: u64,
    pub raw_snapshot: Option<Value>,
    pub tree: TreeSnapshot,
    pub prefs: Option<FilesTreePrefs>,
}

#[derive(Deserialize)]
struct WorkspaceReadReply {
    snapshot: Option<Value>,
    revision: u64,
}

#[derive(Deserialize)]
struct WorkspaceSaveReply {
    revision: u64,
}

/// Returns true only for safe checkout-relative paths without traversal segments or NUL bytes.
fn is_safe_relative_path(path: &str) -> bool {
    !path.is_empty()
        && path.len() <= 4096
        && !path.starts_with('/')
        && !path.contains('\0')
        && !path.split('/').any(|part| matches!(part, "" | "." | ".."))
}

/// Extracts sanitized `TreeSnapshot` and optional `FilesTreePrefs` from a raw workspace JSON document.
pub fn parse_workspace_tree(snapshot: Option<&Value>) -> (TreeSnapshot, Option<FilesTreePrefs>) {
    let Some(object) = snapshot.and_then(Value::as_object) else {
        return (TreeSnapshot::default(), None);
    };
    let tree = object
        .get("tree")
        .filter(|value| !value.is_null())
        .and_then(|value| serde_json::from_value::<TreeSnapshot>(value.clone()).ok())
        .map(sanitize_tree_snapshot)
        .unwrap_or_default();
    let prefs = object
        .get("filesTreePrefs")
        .filter(|value| !value.is_null())
        .and_then(|value| serde_json::from_value::<FilesTreePrefs>(value.clone()).ok());
    (tree, prefs)
}

fn sanitize_tree_snapshot(mut snapshot: TreeSnapshot) -> TreeSnapshot {
    let mut seen = HashSet::new();
    snapshot
        .expanded_paths
        .retain(|path| is_safe_relative_path(path) && seen.insert(path.clone()));
    if snapshot
        .selected_path
        .as_deref()
        .is_some_and(|path| !is_safe_relative_path(path))
    {
        snapshot.selected_path = None;
    }
    if !snapshot.scroll.is_finite() {
        snapshot.scroll = 0.0;
    }
    snapshot
}

/// Merges `tree` and `prefs` into `existing` while preserving every unrelated top-level workspace key.
pub fn merge_workspace_snapshot(
    existing: Option<Value>,
    tree: &TreeSnapshot,
    prefs: FilesTreePrefs,
) -> Value {
    let mut object = match existing {
        Some(Value::Object(map)) => map,
        _ => Map::new(),
    };
    if !object.contains_key("version") {
        object.insert("version".into(), Value::from(1));
    }
    let clean_tree = sanitize_tree_snapshot(tree.clone());
    object.insert(
        "tree".into(),
        serde_json::to_value(clean_tree).expect("sanitized TreeSnapshot serializes"),
    );
    object.insert(
        "filesTreePrefs".into(),
        serde_json::to_value(prefs).expect("FilesTreePrefs serializes"),
    );
    Value::Object(object)
}

/// Reads the workspace snapshot for `key` over `/socket/bulk` (falling back to empty defaults on error).
pub async fn read_workspace_tree(
    socket: Entity<SocketClient>,
    key: WorkspaceKey,
    cx: &mut AsyncApp,
) -> Option<LoadedWorkspaceTree> {
    let args = json!({
        "machine": key.machine,
        "sessionId": key.session_id,
        "checkoutRoot": key.checkout_root,
    });
    let call = cx.update(|cx| {
        socket
            .read(cx)
            .call::<WorkspaceReadReply>("workspaces", "read", args, None)
    });
    let Outcome::Ok(reply) = call.await else {
        return None;
    };
    let (tree, prefs) = parse_workspace_tree(reply.snapshot.as_ref());
    Some(LoadedWorkspaceTree {
        revision: reply.revision,
        raw_snapshot: reply.snapshot,
        tree,
        prefs,
    })
}

/// Persists `tree` and `prefs` for `key` using optimistic CAS (`expectedRevision`), retrying once after
/// re-reading the latest snapshot if another surface (such as SvelteKit's editor) bumped the revision first.
pub async fn save_workspace_tree(
    socket: Entity<SocketClient>,
    key: WorkspaceKey,
    expected_revision: u64,
    base_snapshot: Option<Value>,
    tree: TreeSnapshot,
    prefs: FilesTreePrefs,
    cx: &mut AsyncApp,
) -> Option<(u64, Value)> {
    let first_merged = merge_workspace_snapshot(base_snapshot, &tree, prefs);
    if let Some(rev) = try_save(&socket, &key, expected_revision, &first_merged, cx).await {
        return Some((rev, first_merged));
    }
    // One CAS retry: re-read the newest snapshot so concurrent non-tree writes are preserved, then merge again.
    let latest = read_workspace_tree(socket.clone(), key.clone(), cx).await?;
    let retry_merged = merge_workspace_snapshot(latest.raw_snapshot, &tree, prefs);
    let rev = try_save(&socket, &key, latest.revision, &retry_merged, cx).await?;
    Some((rev, retry_merged))
}

async fn try_save(
    socket: &Entity<SocketClient>,
    key: &WorkspaceKey,
    expected_revision: u64,
    snapshot: &Value,
    cx: &mut AsyncApp,
) -> Option<u64> {
    let args = json!({
        "machine": key.machine,
        "sessionId": key.session_id,
        "checkoutRoot": key.checkout_root,
        "expectedRevision": expected_revision,
        "snapshot": snapshot,
    });
    let call = cx.update(|cx| {
        socket
            .read(cx)
            .call::<WorkspaceSaveReply>("workspaces", "save", args, None)
    });
    match call.await {
        Outcome::Ok(saved) => Some(saved.revision),
        Outcome::Failed(_) | Outcome::Aborted => None,
    }
}

impl HybridFilesPane {
    /// Schedules a 400ms debounced `workspaces/save` for the active workspace after expand/select/pref changes.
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
        let target_gen = self.target_generation;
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
                if pane.target_generation == target_gen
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
}
