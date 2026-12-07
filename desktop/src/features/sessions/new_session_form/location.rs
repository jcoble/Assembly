use super::NewSessionForm;
use super::start_source::StartSource;
use crate::features::projects::projects::{FolderInspection, ProjectRecord};
use gpui_kit::*;
use serde::Deserialize;
use serde_json::json;
use std::rc::Rc;

/// Result of `projects/inspectPath`, used to validate a linked worktree override belongs to the
/// selected project on its owning machine before running discovery or starting a session there.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PathInspectionReply {
    inspection: FolderInspection,
    existing_project: Option<ProjectRecord>,
}

impl NewSessionForm {
    pub(super) fn reload_location(&mut self, cx: &mut Context<Self>) {
        if self.attempt.is_some() || !self.backend_connected {
            return;
        }
        // Keep the current selection revision so a background reload neither invalidates a pending
        // pre-selection nor overwrites an explicit project pick made before this deferred callback runs.
        let revision = self.project_selection_revision;
        let project = self.selected_project.clone();
        let preferred_folder = self.preferred_folder.clone();
        let window = self.draft_window;
        let form = cx.weak_entity();
        cx.defer(move |cx| {
            let _ = window.update(cx, |_, window, cx| {
                let _ = form.update(cx, |form, cx| {
                    if form.project_selection_revision == revision {
                        form.apply_location(project, preferred_folder, window, cx);
                    }
                });
            });
        });
    }
    pub(super) fn select_project(
        &mut self,
        project: Option<ProjectRecord>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.select_project_with_folder(project, None, window, cx);
    }
    pub(super) fn select_project_with_folder(
        &mut self,
        project: Option<ProjectRecord>,
        preferred_folder: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.attempt.is_some() {
            return;
        }
        self.project_selection_revision += 1;
        self.apply_location(project, preferred_folder, window, cx);
    }
    fn apply_location(
        &mut self,
        project: Option<ProjectRecord>,
        preferred_folder: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.attempt.is_some() {
            return;
        }
        self.location_read = None;
        self.location_generation += 1;
        let generation = self.location_generation;
        self.location_source = None;
        self.inspection = None;
        self.cwd = None;
        self.config = None;
        let preferred_folder = project.as_ref().and_then(|_| {
            preferred_folder
                .map(|path| path.trim().to_string())
                .filter(|path| !path.is_empty())
        });
        self.preferred_folder = preferred_folder.clone();
        let machine = project
            .as_ref()
            .map(|p| p.machine.clone())
            .unwrap_or_else(|| self.machine.clone().unwrap_or_else(|| "local".into()));
        let route = if machine == "local" {
            None
        } else {
            Some(machine.clone())
        };
        let changed = self.machine != route;
        self.machine = route.clone();
        self.selected_project = project.clone();
        self.route = self.machine_route(cx);
        if changed {
            self.agent = None;
            self.all_agents.clear();
            self.agents.clear();
            self.load_agents(cx);
        }
        self.sync_start_state(cx);
        let resolved = StartSource::resolve(route.clone(), cx);
        let inspect_override = match (&project, &preferred_folder) {
            (Some(project), Some(folder)) if folder != &project.root_path => Some(folder.clone()),
            _ => None,
        };
        let (method, root_args) = if let Some(folder) = &inspect_override {
            ("inspectPath", json!({"machine": machine, "path": folder}))
        } else if let Some(project) = &project {
            ("inspect", json!({"projectId": project.id}))
        } else {
            ("folders", json!({"machine": machine, "path": "~"}))
        };
        let using_override = inspect_override.is_some();
        self.location_read = Some(cx.spawn(async move |form, cx| {
            let source = match resolved.await {
                Ok(source) => Rc::new(source),
                Err(error) => {
                    let _ = form.update(cx, |form, cx| form.location_error(generation, &error, cx));
                    return;
                }
            };
            let call = form
                .update(cx, |form, cx| {
                    if form.location_generation != generation || !source.current(cx) {
                        return None;
                    }
                    Some(form.client.call("projects", method, root_args, None, cx))
                })
                .ok()
                .flatten();
            let Some(call) = call else {
                return;
            };
            let answer = call.await;
            // The saved route must still name the same actual source after its owner read.
            let verify = cx.update(|cx| StartSource::resolve(route, cx));
            let verified = verify.await;
            let _ = form.update(cx, |form, cx| {
                if form.location_generation != generation {
                    return;
                }
                if !source.current(cx)
                    || !verified
                        .as_ref()
                        .is_ok_and(|current| current.source == source.source)
                {
                    form.location_error(generation, "The project's current source changed.", cx);
                    return;
                }
                let value = match answer {
                    Ok(value) => value,
                    Err(error) => {
                        form.location_error(generation, &error.reason(), cx);
                        return;
                    }
                };
                let (cwd, inspection) = if using_override {
                    let expected_id = project.as_ref().map(|p| p.id.as_str());
                    match serde_json::from_value::<PathInspectionReply>(value) {
                        Ok(reply)
                            if reply
                                .existing_project
                                .as_ref()
                                .map(|existing| existing.id.as_str())
                                == expected_id =>
                        {
                            let canonical = reply.inspection.root_path.clone();
                            form.preferred_folder = Some(canonical.clone());
                            (canonical, Some(reply.inspection))
                        }
                        Ok(_) => {
                            form.location_error(
                                generation,
                                "The selected worktree folder does not belong to this project.",
                                cx,
                            );
                            return;
                        }
                        Err(error) => {
                            form.location_error(generation, &error.to_string(), cx);
                            return;
                        }
                    }
                } else if project.is_some() {
                    match serde_json::from_value::<FolderInspection>(value) {
                        Ok(inspection) => (inspection.root_path.clone(), Some(inspection)),
                        Err(error) => {
                            form.location_error(generation, &error.to_string(), cx);
                            return;
                        }
                    }
                } else {
                    match value["path"].as_str().filter(|path| !path.is_empty()) {
                        Some(path) => (path.to_string(), None),
                        None => {
                            form.location_error(
                                generation,
                                "The owning machine did not return its home folder.",
                                cx,
                            );
                            return;
                        }
                    }
                };
                form.cwd = Some(cwd);
                form.inspection = inspection;
                form.location_source = Some(source);
                form.location_read = None;
                form.discover(cx);
                cx.notify();
            });
        }));
        self.start_composer
            .update(cx, |composer, cx| composer.focus_input(window, cx));
        cx.notify();
    }
    fn location_error(&mut self, generation: u64, error: &str, cx: &mut Context<Self>) {
        if self.location_generation != generation {
            return;
        }
        self.location_read = None;
        self.location_source = None;
        self.inspection = None;
        self.cwd = None;
        self.config = None;
        self.error = error.to_string().into();
        self.sync_start_state(cx);
        cx.notify();
    }
    pub(super) fn sync_start_state(&mut self, cx: &mut Context<Self>) {
        if self.attempt.is_some() {
            return;
        }
        let ready = self.backend_connected
            && !self.loading
            && !self.discovering
            && self.agent.is_some()
            && self.selected_target().is_some()
            && self.cwd.is_some()
            && self.config.as_ref().is_some_and(|config| config.ready())
            && self
                .location_source
                .as_ref()
                .is_some_and(|source| source.current(cx));
        // While the agents, folder or settings load, a send is kept and goes once they arrive.
        let loading = self.backend_connected
            && (self.loading || self.discovering || self.location_read.is_some());
        let blocked_hint = (self.backend_connected && !self.loading && self.agents.is_empty())
            .then(|| self.missing_provider_prompt());
        self.start_composer.update(cx, |composer, cx| {
            composer.set_start_loading(loading);
            composer.set_start_blocked_hint(blocked_hint);
            composer.set_start_state(ready, false, None, cx)
        });
    }
}
