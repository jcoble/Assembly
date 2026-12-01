//! Clipboard/reveal owner lookups and GPUI -> SvelteKit hybrid sync event emitters for `HybridFilesPane`.
//!
//! Pushes `openFile`, `filesContextMenu`, `filesSelectedPath`, and `filesMutated` via `SharedWebView::push_hybrid_event`
//! so SvelteKit opens editor tabs, renders `[data-occludes-chat]` overlays on top of `#native-files-slot`, and keeps
//! `FileHistoryPane` and Source Control synchronized.

use std::path::Path;

use gpui_kit::*;
use serde_json::json;

use super::pane::HybridFilesPane;
use super::rpc::should_invalidate_source;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::features::files::entry::FileOwnership;

impl HybridFilesPane {
    /// Copies the owning checkout's full path for `relative_path` into the OS clipboard.
    pub(super) fn copy_full_path(&mut self, relative_path: String, cx: &mut Context<Self>) {
        if let Some(owner) = self.owner.clone() {
            self.write_owner_path_to_clipboard(&owner, &relative_path, cx);
            return;
        }
        self.with_resolved_owner(
            move |pane, owner, cx| pane.write_owner_path_to_clipboard(&owner, &relative_path, cx),
            cx,
        );
    }

    fn write_owner_path_to_clipboard(&self, owner: &FileOwnership, rel: &str, cx: &App) {
        let full = if rel.is_empty() {
            Path::new(&owner.checkout_root).to_path_buf()
        } else {
            Path::new(&owner.checkout_root).join(rel)
        };
        let local = SocketClient::try_global(cx)
            .and_then(|socket| socket.read(cx).engine_machine())
            .is_some_and(|machine| machine == owner.machine);
        let text = if local {
            full.to_string_lossy().into_owned()
        } else {
            format!("{}:{}", owner.machine, full.display())
        };
        cx.write_to_clipboard(ClipboardItem::new_string(text));
    }

    /// Reveals a local file or folder in Finder / the OS file manager via GPUI's native `reveal_path`.
    pub(super) fn reveal_local_path(&mut self, relative_path: String, cx: &mut Context<Self>) {
        if !self.target.is_local() {
            self.action_error = Some("Reveal is available only for local files.".into());
            return;
        }
        if let Some(owner) = self.owner.clone() {
            self.reveal_owner_path(&owner, &relative_path, cx);
            return;
        }
        self.with_resolved_owner(
            move |pane, owner, cx| pane.reveal_owner_path(&owner, &relative_path, cx),
            cx,
        );
    }

    fn reveal_owner_path(&mut self, owner: &FileOwnership, rel: &str, cx: &mut Context<Self>) {
        let local = SocketClient::try_global(cx)
            .and_then(|socket| socket.read(cx).engine_machine())
            .is_some_and(|machine| machine == owner.machine);
        if !local {
            self.action_error = Some("Reveal is available only for local files.".into());
            return;
        }
        let full = if rel.is_empty() {
            Path::new(&owner.checkout_root).to_path_buf()
        } else {
            Path::new(&owner.checkout_root).join(rel)
        };
        cx.reveal_path(&full);
    }

    fn with_resolved_owner<F>(&mut self, apply: F, cx: &mut Context<Self>)
    where
        F: FnOnce(&mut Self, FileOwnership, &mut Context<Self>) + 'static,
    {
        let (Some(session), Some(socket)) = (
            self.target.rpc_session().map(str::to_owned),
            SocketClient::try_global(cx),
        ) else {
            return;
        };
        let target_gen = self.target_generation;
        let call = socket.read(cx).call::<FileOwnership>(
            "files",
            "owner",
            json!({ "session": session, "expectedSource": self.source }),
            None,
        );
        self.action_task = Some(cx.spawn(async move |pane, cx| {
            let outcome = call.await;
            let _ = pane.update(cx, |pane, cx| {
                if pane.target_generation != target_gen {
                    return;
                }
                pane.action_task = None;
                match outcome {
                    Outcome::Ok(owner) => {
                        pane.owner = Some(owner.clone());
                        apply(pane, owner, cx);
                    }
                    Outcome::Failed(error) => {
                        pane.clear_source_if(should_invalidate_source(&error));
                        pane.action_error = Some(error.message);
                    }
                    Outcome::Aborted => {
                        pane.clear_source_if(true);
                        pane.action_error = Some("The owning checkout could not be read.".into());
                    }
                }
                cx.notify();
            });
        }));
    }

    /// Emits `openFile` to SvelteKit so `CodeEditorPage` opens (or pins) the clicked file.
    pub(super) fn emit_open_file(&self, path: &str, pin: bool, cx: &App) {
        SharedWebView::push_hybrid_event(
            &json!({
                "type": "openFile",
                "sessionId": self.target.session_id,
                "machine": self.target.machine,
                "checkoutRoot": self.effective_checkout_root(),
                "folderViewId": self.target.folder_view_id,
                "path": path,
                "pin": pin,
            }),
            cx,
        );
    }

    /// Emits `filesContextMenu` at window-relative logical `(x, y)` so SvelteKit renders the overlay menu on top.
    pub(super) fn emit_context_menu(
        &self,
        position: Point<Pixels>,
        path: String,
        is_directory: bool,
        cx: &App,
    ) {
        SharedWebView::push_hybrid_event(
            &json!({
                "type": "filesContextMenu",
                "x": f64::from(position.x),
                "y": f64::from(position.y),
                "path": path,
                "isDirectory": is_directory,
                "readOnly": self.is_read_only(),
                "hasClipboard": self.has_clipboard_for_current(),
                "isLocal": self.target.is_local(),
                "includeExcluded": self.include_excluded,
            }),
            cx,
        );
    }

    /// Emits `filesSelectedPath` so SvelteKit's collapsible `FileHistoryPane` tracks the active selection
    /// and receives the resolved `checkoutRoot` for mirrored remote sessions.
    pub(super) fn emit_selected_path(&self, cx: &App) {
        self.emit_selected_path_with(None, cx);
    }

    pub(super) fn emit_selected_path_with(&self, is_dir_override: Option<bool>, cx: &App) {
        let is_dir = is_dir_override.unwrap_or_else(|| {
            self.selected
                .as_deref()
                .and_then(|path| self.tree.entry_state(path))
                .is_some_and(|(dir, _)| dir)
        });
        SharedWebView::push_hybrid_event(
            &json!({
                "type": "filesSelectedPath",
                "path": self.selected,
                "isDirectory": is_dir,
                "checkoutRoot": self.effective_checkout_root(),
            }),
            cx,
        );
    }

    /// Notifies SvelteKit after a file mutation succeeds so Git status/working-copy panels refresh too.
    pub(super) fn emit_files_mutated(&self, action: &str, path: &str, cx: &App) {
        SharedWebView::push_hybrid_event(
            &json!({
                "type": "filesMutated",
                "action": action,
                "path": path,
            }),
            cx,
        );
    }
}
