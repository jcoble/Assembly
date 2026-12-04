use super::{Created, NewSessionForm};
use crate::core::intents::open_project::OpenProject;
use crate::core::state::machines::Machines;
use crate::features::projects::projects::{ProjectRecord, Projects};
use gpui_kit::component::WindowExt as _;
use gpui_kit::*;

impl NewSessionForm {
    pub fn register_projects(cx: &mut App) {
        cx.on_action(|intent: &OpenProject, cx| {
            let intent = intent.clone();
            if let Some(window) = cx
                .active_window()
                .or_else(|| cx.windows().into_iter().next())
            {
                cx.defer(move |cx| {
                    _ = window.update(cx, |_, window, cx| Self::open_project(&intent, window, cx));
                });
            }
        });
    }
    fn open_project(intent: &OpenProject, window: &mut Window, cx: &mut App) {
        let project = Projects::get(cx).and_then(|projects| projects.read(cx).resolve_open(intent));
        let project = project.filter(|project| {
            project.machine == "local"
                || Machines::try_global(cx).is_some_and(|machines| {
                    machines.read(cx).machines().any(|machine| {
                        machine.name.as_deref() == Some(project.machine.as_str())
                            && !machine.didnt_answer()
                    })
                })
        });
        let Some(project) = project else {
            window.open_dialog(cx, |dialog, _, _| {
                dialog.title("Project unavailable").child(
                    "This project or its machine changed. Reopen Projects and choose it again.",
                )
            });
            return;
        };
        let title = format!("New session · {}", project.title);
        let form = cx.new(|cx| Self::new(window, cx));
        form.update(cx, |form, cx| form.fill_project(project, window, cx));
        let handle = window.window_handle();
        let made = cx.subscribe(&form, move |_, _: &Created, cx| {
            _ = handle.update(cx, |_, window, cx| window.close_dialog(cx));
        });
        form.update(cx, |form, _| form._project_created = Some(made));
        let dialog_form = form.clone();
        window.open_dialog(cx, move |dialog, _, _| {
            dialog
                .title(title.clone())
                .footer(Empty)
                .child(dialog_form.clone())
        });
        form.update(cx, |form, cx| {
            form.start_composer
                .update(cx, |composer, cx| composer.focus_input(window, cx))
        });
    }
    /// Suppresses any in-flight initial default project pick while the user creates a new project.
    pub fn suppress_auto_project_pick(&mut self, cx: &mut Context<Self>) {
        self.project_chooser
            .update(cx, |chooser, _| chooser.suppress_auto_pick());
    }

    /// Current revision of explicit project or machine choices on this draft, used to ignore stale async pre-selections.
    pub fn project_selection_revision(&self) -> u64 {
        self.project_selection_revision
    }
    #[cfg(test)]
    pub fn selected_project_id(&self) -> Option<&str> {
        self.selected_project
            .as_ref()
            .map(|project| project.id.as_str())
    }
    #[cfg(test)]
    pub fn preferred_folder(&self) -> Option<&str> {
        self.preferred_folder.as_deref()
    }
    #[cfg(test)]
    pub fn cwd(&self) -> Option<&str> {
        self.cwd.as_deref()
    }
    /// Selects an actual registry record as an unsent draft. It never invokes sessions/create.
    pub fn fill_project(
        &mut self,
        project: ProjectRecord,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.fill_project_with_folder(project, None, window, cx);
    }
    /// Selects an actual registry record as an unsent draft, optionally targeting a linked worktree
    /// `folder` belonging to that project instead of its primary root. Never invokes sessions/create.
    pub fn fill_project_with_folder(
        &mut self,
        project: ProjectRecord,
        folder: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.attempt.is_some() {
            return;
        }
        let folder = folder
            .map(|path| path.trim().to_string())
            .filter(|path| !path.is_empty());
        self.project_chooser
            .update(cx, |chooser, cx| chooser.set_opened(project.clone(), cx));
        self.select_project_with_folder(Some(project), folder, window, cx);
    }
    /// Applies a delayed project pre-selection only if the user has not changed the draft's project or machine since `expected_revision`.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn fill_project_if_unchanged(
        &mut self,
        project: ProjectRecord,
        expected_revision: u64,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> bool {
        self.fill_project_with_folder_if_unchanged(project, None, expected_revision, window, cx)
    }
    /// Applies a delayed project + optional worktree folder pre-selection only if the user has not
    /// changed the draft's project or machine since `expected_revision`.
    pub fn fill_project_with_folder_if_unchanged(
        &mut self,
        project: ProjectRecord,
        folder: Option<String>,
        expected_revision: u64,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> bool {
        if self.project_selection_revision != expected_revision {
            return false;
        }
        self.fill_project_with_folder(project, folder, window, cx);
        true
    }
}
