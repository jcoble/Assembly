//! Inline Create/Rename bar and `files/action` file mutations for `HybridFilesPane`.
//!
//! Never calls `window.open_dialog` or GPUI `PopupMenu` (which would paint behind SvelteKit's `PassthroughSurface`).
//! Create and Rename run inline inside `#native-files-slot`, while context menus and delete confirmations live in
//! SvelteKit with `data-occludes-chat` and dispatch `HybridIpcMessage::FilesCommand` back here.

use gpui_kit::component::input::{InputEvent, InputState};
use gpui_kit::*;
use serde_json::json;

use super::pane::HybridFilesPane;
use super::rpc::should_invalidate_source;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::features::files::entry::FileOwnership;
use crate::features::files::file_actions::{ActionReply, named_target};

/// Inline create/rename bar mode rendered at the top of `#native-files-slot`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum InlineActionKind {
    CreateFile,
    CreateFolder,
    Rename,
}

impl InlineActionKind {
    pub fn label(self) -> &'static str {
        match self {
            Self::CreateFile => "New file",
            Self::CreateFolder => "New folder",
            Self::Rename => "Rename",
        }
    }

    pub fn rpc_kind(self) -> &'static str {
        match self {
            Self::CreateFile => "createFile",
            Self::CreateFolder => "createFolder",
            Self::Rename => "rename",
        }
    }

    pub fn placeholder(self) -> &'static str {
        match self {
            Self::CreateFile => "New file name",
            Self::CreateFolder => "New folder name",
            Self::Rename => "New name",
        }
    }
}

/// Active inline input bar for New File, New Folder, or Rename inside `#native-files-slot`.
pub struct InlineAction {
    pub kind: InlineActionKind,
    /// Parent folder relative path for creates (`""` for root), or current relative path for rename.
    pub target_path: String,
    pub input: Entity<InputState>,
    pub busy: bool,
    pub error: Option<String>,
    _sub: Subscription,
}

/// Cut/Copy clipboard entry scoped to the workspace it was taken from.
#[derive(Clone, Debug)]
pub struct FilesClipboard {
    pub cache_key: String,
    pub path: String,
    pub cut: bool,
}

impl HybridFilesPane {
    /// True when the inspected target is read-only (e.g. another session works in the viewed folder).
    pub(super) fn is_read_only(&self) -> bool {
        self.target
            .read_only_reason
            .as_deref()
            .is_some_and(|reason| !reason.trim().is_empty())
    }

    /// True when the clipboard holds an entry belonging to the currently displayed workspace.
    pub(super) fn has_clipboard_for_current(&self) -> bool {
        let Some(current) = self.target.cache_key() else {
            return false;
        };
        self.clipboard
            .as_ref()
            .is_some_and(|clip| clip.cache_key == current)
    }

    /// Handles a `HybridIpcMessage::FilesCommand` triggered from SvelteKit's overlay menu or confirmation dialog.
    pub fn handle_command(
        &mut self,
        action: String,
        path: Option<String>,
        destination: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.action_error = None;
        let path = path.unwrap_or_default();
        match action.as_str() {
            "newFile" => self.begin_inline_action(InlineActionKind::CreateFile, path, window, cx),
            "newFolder" => {
                self.begin_inline_action(InlineActionKind::CreateFolder, path, window, cx)
            }
            "rename" => {
                let target = if path.is_empty() {
                    self.selected.clone().unwrap_or_default()
                } else {
                    path
                };
                if !target.is_empty() {
                    self.begin_inline_action(InlineActionKind::Rename, target, window, cx);
                }
            }
            "cut" => self.store_clipboard(path, true, cx),
            "copy" => self.store_clipboard(path, false, cx),
            "paste" => self.execute_paste(destination.unwrap_or(path), cx),
            "delete" => {
                if !path.is_empty() {
                    self.execute_trash(path, cx);
                }
            }
            "copyPath" => self.copy_full_path(path, cx),
            "copyRelativePath" => cx.write_to_clipboard(ClipboardItem::new_string(path)),
            "reveal" => self.reveal_local_path(path, cx),
            "refresh" => self.refresh_keeping_state(cx),
            "toggleExcluded" => self.toggle_excluded(cx),
            _ => {}
        }
        cx.notify();
    }

    /// Opens the inline create/rename bar inside `#native-files-slot` and moves focus into it.
    pub(super) fn begin_inline_action(
        &mut self,
        kind: InlineActionKind,
        raw_path: String,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_read_only() {
            self.action_error = self
                .target
                .read_only_reason
                .clone()
                .or_else(|| Some("This folder is read-only right now.".into()));
            cx.notify();
            return;
        }
        if !self.tree.is_root_loaded() {
            return;
        }
        let target_path = match kind {
            InlineActionKind::Rename => raw_path,
            InlineActionKind::CreateFile | InlineActionKind::CreateFolder => {
                if raw_path.is_empty() {
                    String::new()
                } else if self
                    .tree
                    .entry_state(&raw_path)
                    .is_some_and(|(dir, _)| !dir)
                {
                    parent_dir(&raw_path).to_string()
                } else {
                    raw_path
                }
            }
        };
        let initial = if kind == InlineActionKind::Rename {
            target_path
                .rsplit('/')
                .next()
                .unwrap_or_default()
                .to_string()
        } else {
            String::new()
        };
        let input = cx.new(|cx| {
            let mut state = InputState::new(window, cx).placeholder(kind.placeholder());
            if !initial.is_empty() {
                state.set_value(initial, window, cx);
            }
            state
        });
        let _sub = cx.subscribe_in(&input, window, |pane, _, event: &InputEvent, window, cx| {
            if matches!(event, InputEvent::PressEnter { .. }) {
                pane.commit_inline_action(window, cx);
            }
        });
        SharedWebView::focus_parent(cx);
        input.update(cx, |state, cx| state.focus(window, cx));
        self.inline_action = Some(InlineAction {
            kind,
            target_path,
            input,
            busy: false,
            error: None,
            _sub,
        });
        cx.notify();
    }

    /// Cancels the inline create/rename bar and returns focus to the tree.
    pub(super) fn cancel_inline_action(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.inline_action.take().is_some() {
            window.focus(&self.focus, cx);
            cx.notify();
        }
    }

    /// Validates and commits the active inline create/rename action through `files/action`.
    pub(super) fn commit_inline_action(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(action) = self.inline_action.as_mut() else {
            return;
        };
        if action.busy {
            return;
        }
        let kind = action.kind;
        let target_path = action.target_path.clone();
        let name = action.input.read(cx).value().trim().to_string();
        let folder = if kind == InlineActionKind::Rename {
            parent_dir(&target_path).to_string()
        } else {
            target_path.clone()
        };
        let resolved = match named_target(&folder, &name) {
            Ok(path) => path,
            Err(message) => {
                action.error = Some(message.into());
                cx.notify();
                return;
            }
        };
        if kind == InlineActionKind::Rename && resolved == target_path {
            self.cancel_inline_action(window, cx);
            return;
        }
        let (rpc_path, rpc_dest, expected_path) = if kind == InlineActionKind::Rename {
            (target_path, Some(resolved.clone()), resolved)
        } else {
            (resolved.clone(), None, resolved)
        };
        action.busy = true;
        action.error = None;
        let parent_to_expand =
            (kind != InlineActionKind::Rename && !folder.is_empty()).then_some(folder);
        self.run_file_action(
            kind.rpc_kind(),
            rpc_path,
            rpc_dest,
            expected_path,
            parent_to_expand,
            true,
            cx,
        );
        cx.notify();
    }

    fn store_clipboard(&mut self, path: String, cut: bool, cx: &mut Context<Self>) {
        if cut && self.is_read_only() {
            self.action_error = self.target.read_only_reason.clone();
            return;
        }
        let Some(cache_key) = self.target.cache_key() else {
            return;
        };
        if !path.is_empty() {
            self.clipboard = Some(FilesClipboard {
                cache_key,
                path,
                cut,
            });
            cx.notify();
        }
    }

    fn execute_paste(&mut self, dest_dir: String, cx: &mut Context<Self>) {
        if self.is_read_only() {
            self.action_error = self.target.read_only_reason.clone();
            return;
        }
        let (Some(current_key), Some(clip)) = (self.target.cache_key(), self.clipboard.clone())
        else {
            return;
        };
        if clip.cache_key != current_key {
            self.action_error = Some("Paste is limited to the same checkout.".into());
            return;
        }
        let folder = if dest_dir.is_empty() {
            String::new()
        } else if self
            .tree
            .entry_state(&dest_dir)
            .is_some_and(|(dir, _)| !dir)
        {
            parent_dir(&dest_dir).to_string()
        } else {
            dest_dir
        };
        let base = clip.path.rsplit('/').next().unwrap_or_default();
        let destination = match named_target(&folder, base) {
            Ok(path) => path,
            Err(message) => {
                self.action_error = Some(message.into());
                return;
            }
        };
        let kind = if clip.cut { "move" } else { "copy" };
        let parent_to_expand = (!folder.is_empty()).then_some(folder);
        self.run_file_action(
            kind,
            clip.path,
            Some(destination.clone()),
            destination,
            parent_to_expand,
            false,
            cx,
        );
    }

    fn execute_trash(&mut self, path: String, cx: &mut Context<Self>) {
        if self.is_read_only() {
            self.action_error = self.target.read_only_reason.clone();
            return;
        }
        self.run_file_action("trash", path.clone(), None, path, None, false, cx);
    }

    #[allow(clippy::too_many_arguments)]
    fn run_file_action(
        &mut self,
        kind: &'static str,
        path: String,
        destination: Option<String>,
        expected_path: String,
        parent_to_expand: Option<String>,
        from_inline: bool,
        cx: &mut Context<Self>,
    ) {
        let Some(session) = self.target.rpc_session().map(str::to_owned) else {
            return;
        };
        let Some(socket) = SocketClient::try_global(cx) else {
            self.set_action_failure("The backend isn't running.".into(), from_inline);
            return;
        };
        let target_gen = self.target_generation;
        let source = self.source.clone();
        let cached_owner = self.owner.clone();

        self.action_task = Some(cx.spawn(async move |pane, cx| {
            let owner = match cached_owner {
                Some(owner) => owner,
                None => {
                    let Ok(owner_call) = pane.update(cx, |_, cx| {
                        socket.read(cx).call::<FileOwnership>(
                            "files",
                            "owner",
                            json!({ "session": session, "expectedSource": source }),
                            None,
                        )
                    }) else {
                        return;
                    };
                    match owner_call.await {
                        Outcome::Ok(owner) => owner,
                        outcome => {
                            let (message, invalidate) = match outcome {
                                Outcome::Failed(error) => {
                                    let invalidate = should_invalidate_source(&error);
                                    (error.message, invalidate)
                                }
                                _ => ("The owning checkout could not be verified.".into(), true),
                            };
                            let _ = pane.update(cx, |pane, cx| {
                                if pane.target_generation == target_gen {
                                    pane.action_task = None;
                                    pane.clear_source_if(invalidate);
                                    pane.set_action_failure(message, from_inline);
                                    cx.notify();
                                }
                            });
                            return;
                        }
                    }
                }
            };

            let Ok(call) = pane.update(cx, |pane, cx| {
                if pane.target_generation == target_gen {
                    pane.owner = Some(owner.clone());
                }
                socket.read(cx).call::<ActionReply>(
                    "files",
                    "action",
                    json!({
                        "session": session,
                        "kind": kind,
                        "path": path,
                        "destination": destination,
                        "expectedSource": source,
                        "expectedOwner": owner,
                    }),
                    None,
                )
            }) else {
                return;
            };
            let outcome = call.await;
            let _ = pane.update(cx, |pane, cx| {
                if pane.target_generation != target_gen {
                    return;
                }
                pane.action_task = None;
                match outcome {
                    Outcome::Ok(reply) if reply.state == "applied" => {
                        if from_inline {
                            pane.inline_action = None;
                        }
                        pane.action_error = None;
                        if kind == "move" {
                            pane.clipboard = None;
                        }
                        if kind == "trash" {
                            if pane.selected.as_deref() == Some(path.as_str()) {
                                pane.set_selected(None, cx);
                            }
                        } else {
                            let created_is_dir = match kind {
                                "createFolder" => Some(true),
                                "createFile" => Some(false),
                                "rename" | "move" | "copy" => {
                                    pane.tree.entry_state(&path).map(|(dir, _)| dir)
                                }
                                _ => None,
                            };
                            pane.set_selected_with_kind(
                                Some(expected_path.clone()),
                                created_is_dir,
                                cx,
                            );
                        }
                        pane.ensure_expanded_and_refresh(parent_to_expand, cx);
                        pane.emit_files_mutated(kind, &expected_path, cx);
                    }
                    Outcome::Ok(reply) => {
                        let msg = reply
                            .error
                            .map(|fault| fault.message)
                            .unwrap_or_else(|| "The file action was refused.".into());
                        pane.set_action_failure(msg, from_inline);
                        pane.refresh_keeping_state(cx);
                    }
                    Outcome::Failed(error) => {
                        pane.clear_source_if(should_invalidate_source(&error));
                        pane.set_action_failure(error.message, from_inline);
                    }
                    Outcome::Aborted => {
                        pane.clear_source_if(true);
                        pane.set_action_failure(
                            "The action result is unknown; the folder was refreshed.".into(),
                            from_inline,
                        );
                        pane.refresh_keeping_state(cx);
                    }
                }
                cx.notify();
            });
        }));
    }

    fn set_action_failure(&mut self, message: String, from_inline: bool) {
        if from_inline && let Some(action) = self.inline_action.as_mut() {
            action.busy = false;
            action.error = Some(message);
        } else {
            self.action_error = Some(message);
        }
    }
}

fn parent_dir(path: &str) -> &str {
    path.rsplit_once('/').map_or("", |(parent, _)| parent)
}
