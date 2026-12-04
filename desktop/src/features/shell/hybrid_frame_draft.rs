//! New-session draft lifecycle and Project Setup modal handoff for `HybridFrame`.
//! Keeps draft creation, `ProjectCreated` lookup/selection, and `OpenNewProject` revision tracking
//! separated from the main IPC dispatch loop in `hybrid_frame.rs`.

use gpui_kit::*;

use super::{HybridFrame, push_open_new_project};
use crate::core::intents::open_new_project::OpenNewProject;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::features::projects::projects::Projects;
use crate::features::sessions::new_session_form::{Created, DraftEvent, NewSessionForm};

impl HybridFrame {
    /// Shows the native GPUIKit `NewSessionForm` inside the Chat slot (reusing an open draft if one exists),
    /// optionally pre-selecting a registered project by ID and a linked worktree/checkout folder.
    pub(super) fn show_new_session(
        &mut self,
        project_id: Option<String>,
        folder: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.pending_new_project = None;
        self._pending_project = None;
        let form = match &self.creating {
            Some((form, _)) => form.clone(),
            None => {
                let form = cx.new(|cx| NewSessionForm::in_center(window, cx));
                let made = cx.subscribe(&form, |frame, form, Created, cx| {
                    frame.pending_new_project = None;
                    frame._pending_project = None;
                    frame.chat.update(cx, |pane, cx| {
                        pane.clear_draft(form.entity_id(), cx);
                    });
                    frame.creating = None;
                    cx.notify();
                });
                let draft = cx.subscribe_in(
                    &form,
                    window,
                    |frame, form, event: &DraftEvent, window, cx| match event {
                        DraftEvent::Discard => {
                            frame.pending_new_project = None;
                            frame._pending_project = None;
                            frame.chat.update(cx, |pane, cx| {
                                pane.clear_draft(form.entity_id(), cx);
                            });
                            frame.creating = None;
                            cx.notify();
                        }
                        DraftEvent::Failed => {
                            frame.chat.update(cx, |pane, cx| {
                                pane.set_draft(form.clone().into(), cx);
                            });
                            form.update(cx, |form, cx| form.focus_start(window, cx));
                            cx.notify();
                        }
                    },
                );
                self.creating = Some((form.clone(), [made, draft]));
                form
            }
        };
        SharedWebView::focus_parent(cx);
        self.chat.update(cx, |pane, cx| {
            pane.set_draft(form.clone().into(), cx);
        });
        let folder = folder
            .map(|path| path.trim().to_string())
            .filter(|path| !path.is_empty());
        if let Some(project_id) = project_id.filter(|id| !id.is_empty()) {
            self.apply_project_to_draft(&form, project_id, folder, None, false, window, cx);
        }
        form.update(cx, |form, cx| form.focus_start(window, cx));
        cx.notify();
    }

    /// Selects a newly created project in the open Composer draft without clobbering manual picks,
    /// falling back to `Projects::fetch_by_id` if the pushed registry hasn't refreshed yet, and
    /// returns keyboard focus smoothly from the WebView modal to the Composer prompt.
    pub(super) fn handle_project_created(
        &mut self,
        project_id: String,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let pending = self.pending_new_project.take();
        self._pending_project = None;
        let Some((form, _)) = &self.creating else {
            return;
        };
        let form = form.clone();
        let expected_revision = match pending {
            Some((entity_id, revision)) if entity_id == form.entity_id() => revision,
            _ => form.read(cx).project_selection_revision(),
        };
        SharedWebView::focus_parent(cx);
        if !project_id.trim().is_empty() {
            self.apply_project_to_draft(
                &form,
                project_id,
                None,
                Some(expected_revision),
                true,
                window,
                cx,
            );
        }
        form.update(cx, |form, cx| form.focus_start(window, cx));
        cx.notify();
    }

    /// Resolves `project_id` from `Projects::by_id` or an async `Projects::fetch_by_id` walk and
    /// selects it on `form` (preserving an optional linked worktree `folder`). When
    /// `expected_revision` is supplied (or an async lookup runs), uses `fill_project_with_folder_if_unchanged`
    /// so a newer user selection is never overwritten.
    #[allow(clippy::too_many_arguments)]
    fn apply_project_to_draft(
        &mut self,
        form: &Entity<NewSessionForm>,
        project_id: String,
        folder: Option<String>,
        expected_revision: Option<u64>,
        return_focus: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(projects) = Projects::get(cx) else {
            return;
        };
        // Suppress the chooser's initial automatic default pick while this explicit project/folder
        // pre-selection is resolved so an automatic pick cannot race with `fetch_by_id` and bump
        // `project_selection_revision`. Manual user picks still advance the revision and win.
        form.update(cx, |form, cx| form.suppress_auto_project_pick(cx));
        if let Some(project) = projects.read(cx).by_id(&project_id) {
            form.update(cx, |form, cx| match expected_revision {
                Some(expected) => {
                    _ = form.fill_project_with_folder_if_unchanged(
                        project, folder, expected, window, cx,
                    );
                }
                None => form.fill_project_with_folder(project, folder, window, cx),
            });
            return;
        }
        let expected =
            expected_revision.unwrap_or_else(|| form.read(cx).project_selection_revision());
        let lookup = projects.update(cx, |projects, cx| projects.fetch_by_id(project_id, cx));
        let target_form = form.downgrade();
        self._pending_project = Some(cx.spawn_in(window, async move |frame, cx| {
            let Some(project) = lookup.await else {
                return;
            };
            let _ = frame.update_in(cx, |frame, window, cx| {
                frame._pending_project = None;
                let Some(form) = target_form.upgrade() else {
                    return;
                };
                if frame
                    .creating
                    .as_ref()
                    .is_some_and(|(active, _)| active.entity_id() == form.entity_id())
                {
                    let applied = form.update(cx, |form, cx| {
                        form.fill_project_with_folder_if_unchanged(
                            project, folder, expected, window, cx,
                        )
                    });
                    if applied && return_focus {
                        SharedWebView::focus_parent(cx);
                        form.update(cx, |form, cx| form.focus_start(window, cx));
                    }
                }
            });
        }));
    }

    /// Forwards `OpenNewProject` to SvelteKit and captures the open draft's selection revision when
    /// triggered from the Composer picker so `ProjectCreated` won't clobber a newer manual pick.
    pub(super) fn open_new_project(&mut self, intent: &OpenNewProject, cx: &mut Context<Self>) {
        if intent.source.as_ref() == "composer"
            && let Some((form, _)) = &self.creating
        {
            form.update(cx, |form, cx| form.suppress_auto_project_pick(cx));
            self.pending_new_project =
                Some((form.entity_id(), form.read(cx).project_selection_revision()));
        }
        push_open_new_project(intent, cx);
    }
}
