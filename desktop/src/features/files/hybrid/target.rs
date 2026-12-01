//! Inspected session / folder-view target identity and workspace key derivation for `HybridFilesPane`.
//!
//! Separated from `pane.rs` to keep core pane state concise. Supports falling back to `FileOwnership.checkout_root`
//! for mirrored remote sessions whose local `session_info.checkout_root` row is `NULL`.

use crate::core::state::workspace_panes::WorkspaceKey;

/// Target currently shown by `HybridFilesPane`, pushed from SvelteKit (`HybridIpcMessage::SetFilesTarget`).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct FilesTarget {
    pub session_id: Option<String>,
    pub machine: Option<String>,
    pub checkout_root: Option<String>,
    pub folder_view_id: Option<String>,
    pub read_only_reason: Option<String>,
}

impl FilesTarget {
    /// The string sent in `files/*` RPCs' `session` field: either a `view:...` folder view or a session ID.
    pub fn rpc_session(&self) -> Option<&str> {
        self.folder_view_id
            .as_deref()
            .filter(|id| !id.is_empty())
            .or_else(|| self.session_id.as_deref().filter(|id| !id.is_empty()))
    }

    pub fn is_folder_view(&self) -> bool {
        self.folder_view_id
            .as_deref()
            .is_some_and(|id| !id.is_empty())
    }

    pub fn is_local(&self) -> bool {
        self.machine
            .as_deref()
            .is_none_or(|name| name.is_empty() || name == "local")
    }

    /// Stable in-memory LRU cache key for this session checkout or folder view.
    pub fn cache_key(&self) -> Option<String> {
        if let Some(view) = self.folder_view_id.as_deref().filter(|id| !id.is_empty()) {
            return Some(format!("view:{view}"));
        }
        let session = self.session_id.as_deref().filter(|id| !id.is_empty())?;
        let machine = self
            .machine
            .as_deref()
            .filter(|m| !m.is_empty())
            .unwrap_or("local");
        let root = self.checkout_root.as_deref().unwrap_or("");
        Some(format!("session:{machine}:{session}:{root}"))
    }

    /// Workspace persistence key matching `workbenchTargetWorkspaceKey` on the SvelteKit side, falling back
    /// to `resolved_root` (from `files/owner`) when `self.checkout_root` is empty on mirrored remote sessions.
    /// Returns `None` for folder views and unmaterialized checkouts (which skip `workspaces/*`).
    pub fn workspace_key_for_root(&self, resolved_root: Option<&str>) -> Option<WorkspaceKey> {
        if self.is_folder_view() {
            return None;
        }
        let session_id = self.session_id.as_deref().filter(|id| !id.is_empty())?;
        let checkout_root = self
            .checkout_root
            .as_deref()
            .filter(|r| !r.is_empty())
            .or_else(|| resolved_root.filter(|r| !r.is_empty()))?;
        let machine = self
            .machine
            .as_deref()
            .filter(|m| !m.is_empty())
            .unwrap_or("local");
        Some(WorkspaceKey {
            machine: machine.to_string(),
            session_id: session_id.to_string(),
            checkout_root: checkout_root.to_string(),
        })
    }

    /// True when the inspected folder/session itself changed (ignoring `read_only_reason` updates).
    pub fn identity_changed(&self, other: &Self) -> bool {
        self.session_id != other.session_id
            || self.machine != other.machine
            || self.checkout_root != other.checkout_root
            || self.folder_view_id != other.folder_view_id
    }
}

/// True when the backend refusal means the session checkout has not been created on disk yet.
pub(super) fn is_unmaterialized_error(message: &str) -> bool {
    message.contains("first message") || message.contains("has no folder")
}
