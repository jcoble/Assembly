//! `ProjectChooser` is the Composer's floating project picker popover content (`NewSessionForm`
//! mounts it inside a GPUI Kit `Popover`). It queries `Projects::search` (SQL-owned filtering and
//! ordering), tracks keyboard navigation, and emits `Picked`, `NewProject`, or `Cancelled`.
//! Visual rendering lives in `project_chooser_view.rs`.

use super::projects::{ProjectRecord, Projects};
use crate::core::state::machines::Machines;
use gpui_kit::component::input::{InputEvent, InputState};
use gpui_kit::*;

#[path = "project_chooser_view.rs"]
mod view;

/// Platform label for projects hosted on this machine inside the Composer picker chip.
pub(super) const LOCAL_MACHINE_LABEL: &str = if cfg!(target_os = "macos") {
    "This Mac"
} else {
    "This machine"
};

/// Normalizes a GitHub URL or folder path into the clean label used to derive initials, matching
/// SvelteKit's `projectLabel` helper without depending on the `sessions` feature module.
fn strip_project_label(label_or_url: &str) -> &str {
    if let Some(repo) = label_or_url.strip_prefix("https://github.com/") {
        return repo.trim_end_matches('/');
    }
    let trimmed = label_or_url.trim_end_matches('/');
    match trimmed.rsplit('/').next() {
        Some(name) if !name.is_empty() => name,
        _ => label_or_url,
    }
}

/// Two-letter uppercase monospace initials matching SvelteKit's `projectInitials` convention
/// (`"Assembly Core"` -> `"AC"`, `"mac-command-bar"` -> `"MC"`, `"MyApp"` -> `"MA"`).
pub fn project_initials(label: &str) -> String {
    let clean = strip_project_label(label).trim();
    if clean.is_empty() || clean.eq_ignore_ascii_case("no project") {
        return String::new();
    }
    let words: Vec<&str> = clean
        .split(|c: char| matches!(c, '-' | '_' | '/' | '\\') || c.is_whitespace())
        .filter(|word| !word.is_empty())
        .collect();
    if words.len() >= 2 {
        return words[0]
            .chars()
            .next()
            .into_iter()
            .chain(words[1].chars().next())
            .collect::<String>()
            .to_uppercase();
    }
    let caps: Vec<char> = clean.chars().filter(|c| c.is_ascii_uppercase()).collect();
    if caps.len() >= 2 {
        return format!("{}{}", caps[0], caps[caps.len() - 1]);
    }
    clean.chars().take(2).collect::<String>().to_uppercase()
}

/// Which project (or `No project`) the chooser currently holds.
#[derive(Clone, Debug, PartialEq)]
pub enum ProjectChoice {
    Project(String),
    NoProject,
}

/// Events emitted by `ProjectChooser` to `NewSessionForm`.
#[derive(Clone, Debug)]
pub enum ProjectChooserEvent {
    Picked {
        // Subscribers read the project so far; this records an explicit `No project` choice.
        #[allow(dead_code)]
        choice: ProjectChoice,
        project: Option<ProjectRecord>,
    },
    /// User chose `+ New project…`; `NewSessionForm` closes the popover and opens SvelteKit's modal.
    NewProject,
    Cancelled,
}

pub struct ProjectChooser {
    projects: Option<Entity<Projects>>,
    opened_id: Option<String>,
    selected_session_project: Option<String>,
    pub(super) choice: ProjectChoice,
    selected: Option<ProjectRecord>,
    /// True once a project was explicitly opened or picked by the user.
    explicit: bool,
    /// True after the initial unfiltered search applies its default pick once, so later background
    /// `projects` topic refreshes never re-emit `Picked` or clobber pending modal handoffs.
    auto_applied: bool,
    pub(super) locked: bool,
    pub(super) filter: Entity<InputState>,
    pub(super) query: String,
    pub(super) rows: Vec<ProjectRecord>,
    pub(super) loading: bool,
    pub(super) failure: Option<String>,
    /// Keyboard cursor: `0..rows.len()` are project rows, `rows.len()` is `No project`,
    /// `rows.len() + 1` is `+ New project…`.
    pub(super) highlighted: usize,
    generation: u64,
    registry_revision: Option<i64>,
    read: Option<Task<()>>,
    _filter: Subscription,
    _registry: Option<Subscription>,
    _machines: Option<Subscription>,
}

impl EventEmitter<ProjectChooserEvent> for ProjectChooser {}

impl ProjectChooser {
    pub fn new(opened: Option<ProjectRecord>, window: &mut Window, cx: &mut Context<Self>) -> Self {
        let filter = cx.new(|cx| InputState::new(window, cx).placeholder("Filter projects…"));
        let changed = cx.subscribe(&filter, |chooser: &mut Self, _, event, cx| {
            if matches!(event, InputEvent::Change) {
                chooser.search(chooser.filter.read(cx).value().to_string(), cx);
            }
        });
        let projects = Projects::get(cx);
        let revision = projects
            .as_ref()
            .and_then(|projects| projects.read(cx).revision());
        let registry = projects.as_ref().map(|projects| {
            cx.observe(projects, |chooser: &mut Self, projects, cx| {
                let revision = projects.read(cx).revision();
                if revision != chooser.registry_revision {
                    chooser.registry_revision = revision;
                    chooser.search(chooser.query.clone(), cx);
                }
            })
        });
        let machines = Machines::try_global(cx)
            .map(|machines| cx.observe(&machines, |_: &mut Self, _, cx| cx.notify()));
        let selected_key = crate::core::state::selected_session::SelectedSession::try_global(cx)
            .and_then(|selected| selected.read(cx).key().cloned());
        let selected_session_project = selected_key.and_then(|key| {
            let feed = crate::core::engine::EngineFeed::global(cx);
            feed.read(cx)
                .item(&crate::core::engine::EngineKey {
                    machine: key.machine,
                    kind: "session".into(),
                    id: key.id,
                })
                .and_then(|item| item.value["projectId"].as_str().map(String::from))
        });
        let mut chooser = Self {
            projects,
            opened_id: opened.as_ref().map(|p| p.id.clone()),
            selected_session_project,
            choice: opened.as_ref().map_or(ProjectChoice::NoProject, |p| {
                ProjectChoice::Project(p.id.clone())
            }),
            explicit: opened.is_some(),
            auto_applied: opened.is_some(),
            locked: false,
            selected: opened,
            filter,
            query: String::new(),
            rows: Vec::new(),
            loading: false,
            failure: None,
            highlighted: 0,
            generation: 0,
            registry_revision: revision,
            read: None,
            _filter: changed,
            _registry: registry,
            _machines: machines,
        };
        chooser.search(String::new(), cx);
        chooser
    }

    /// Selects a project pushed in externally (from Projects ▶ or `ProjectCreated`) without emitting `Picked`.
    pub fn set_opened(&mut self, project: ProjectRecord, cx: &mut Context<Self>) {
        if self.locked {
            return;
        }
        self.opened_id = Some(project.id.clone());
        self.choice = ProjectChoice::Project(project.id.clone());
        self.selected = Some(project);
        self.explicit = true;
        self.auto_applied = true;
        cx.notify();
    }

    /// Locks or unlocks selection once a first-send attempt has started on this draft.
    pub fn set_locked(&mut self, locked: bool, cx: &mut Context<Self>) {
        self.locked = locked;
        if locked {
            self.explicit = true;
            self.auto_applied = true;
        }
        cx.notify();
    }

    #[cfg(test)]
    pub fn choice(&self) -> &ProjectChoice {
        &self.choice
    }

    /// Exposes the filter input's focus handle so the enclosing `Popover` focuses it on open.
    pub fn filter_focus(&self, cx: &App) -> FocusHandle {
        self.filter.read(cx).focus_handle(cx)
    }

    /// Moves focus directly into the filter input when the popover opens.
    pub fn focus_search(&self, window: &mut Window, cx: &mut Context<Self>) {
        self.filter.update(cx, |input, cx| input.focus(window, cx));
    }

    /// Queries the backend for projects matching `filter`; stale replies are discarded by `generation`.
    pub(super) fn search(&mut self, filter: String, cx: &mut Context<Self>) {
        self.read = None;
        self.generation += 1;
        let generation = self.generation;
        self.query = filter;
        self.failure = None;
        self.loading = true;
        self.highlighted = 0;
        let Some(projects) = self.projects.clone() else {
            self.loading = false;
            self.failure = Some("The backend isn't running.".into());
            cx.notify();
            return;
        };
        let call = projects.update(cx, |projects, cx| projects.search(&self.query, cx));
        self.read = Some(cx.spawn(async move |chooser, cx| {
            let answer = call.await;
            _ = chooser.update(cx, |chooser, cx| {
                if chooser.generation != generation {
                    return;
                }
                chooser.loading = false;
                chooser.read = None;
                match answer {
                    Ok(rows) => {
                        chooser.rows = rows
                            .into_iter()
                            .filter(|project| project.removed_at.is_none())
                            .collect();
                        // Apply the initial default project once when an empty draft loads.
                        if !chooser.locked
                            && !chooser.explicit
                            && !chooser.auto_applied
                            && chooser.query.trim().is_empty()
                        {
                            chooser.auto_applied = true;
                            let visible: Vec<_> = chooser
                                .rows
                                .iter()
                                .filter(|project| visible(project, cx))
                                .cloned()
                                .collect();
                            chooser.selected = default_project(
                                chooser.opened_id.as_deref(),
                                chooser.selected_session_project.as_deref(),
                                &visible,
                            )
                            .cloned();
                            chooser.choice = chooser
                                .selected
                                .as_ref()
                                .map_or(ProjectChoice::NoProject, |p| {
                                    ProjectChoice::Project(p.id.clone())
                                });
                            cx.emit(ProjectChooserEvent::Picked {
                                choice: chooser.choice.clone(),
                                project: chooser.selected.clone(),
                            });
                        }
                    }
                    Err(error) => chooser.failure = Some(error),
                }
                cx.notify();
            });
        }));
        cx.notify();
    }

    pub(super) fn pick(&mut self, project: Option<ProjectRecord>, cx: &mut Context<Self>) {
        if self.locked
            || self.loading
            || project
                .as_ref()
                .is_some_and(|p| !visible(p, cx) || offline(p, cx))
        {
            return;
        }
        self.choice = project.as_ref().map_or(ProjectChoice::NoProject, |p| {
            ProjectChoice::Project(p.id.clone())
        });
        self.explicit = true;
        self.auto_applied = true;
        self.selected = project.clone();
        cx.emit(ProjectChooserEvent::Picked {
            choice: self.choice.clone(),
            project,
        });
        cx.notify();
    }

    /// Suppresses any pending initial auto-pick once the user explicitly starts creating a project.
    pub fn suppress_auto_pick(&mut self) {
        self.explicit = true;
        self.auto_applied = true;
    }

    /// Emits `NewProject` so `NewSessionForm` closes the popover and opens SvelteKit's Project Setup modal.
    pub(super) fn request_new_project(&mut self, cx: &mut Context<Self>) {
        if self.locked {
            return;
        }
        self.suppress_auto_pick();
        cx.emit(ProjectChooserEvent::NewProject);
    }

    pub(super) fn key_down(
        &mut self,
        event: &KeyDownEvent,
        _: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.locked {
            return;
        }
        let rows: Vec<_> = self
            .rows
            .iter()
            .filter(|p| visible(p, cx))
            .cloned()
            .collect();
        // `0..rows.len()` are project rows, `rows.len()` is `No project`, `rows.len() + 1` is `+ New project…`.
        let last_index = rows.len() + 1;
        match event.keystroke.key.as_str() {
            "down" => {
                self.highlighted = (self.highlighted + 1).min(last_index);
                cx.stop_propagation();
                cx.notify();
            }
            "up" => {
                self.highlighted = self.highlighted.saturating_sub(1);
                cx.stop_propagation();
                cx.notify();
            }
            "enter" => {
                if self.highlighted < rows.len() {
                    self.pick(Some(rows[self.highlighted].clone()), cx);
                } else if self.highlighted == rows.len() {
                    self.pick(None, cx);
                } else {
                    self.request_new_project(cx);
                }
                cx.stop_propagation();
            }
            "escape" => {
                cx.emit(ProjectChooserEvent::Cancelled);
                cx.stop_propagation();
            }
            _ => {}
        }
    }
}

pub(super) fn visible(project: &ProjectRecord, cx: &App) -> bool {
    project.machine == "local"
        || Machines::try_global(cx).is_some_and(|machines| {
            machines
                .read(cx)
                .machines()
                .any(|machine| machine.name.as_deref() == Some(project.machine.as_str()))
        })
}

pub(super) fn offline(project: &ProjectRecord, cx: &App) -> bool {
    project.machine != "local" && Machines::offline(Some(&project.machine), cx)
}

fn default_project<'a>(
    opened: Option<&str>,
    selected: Option<&str>,
    rows: &'a [ProjectRecord],
) -> Option<&'a ProjectRecord> {
    opened
        .and_then(|id| rows.iter().find(|p| p.id == id))
        .or_else(|| selected.and_then(|id| rows.iter().find(|p| p.id == id)))
        .or_else(|| rows.iter().max_by_key(|p| p.last_used_at))
}

#[cfg(test)]
#[path = "project_chooser_tests.rs"]
mod tests;
