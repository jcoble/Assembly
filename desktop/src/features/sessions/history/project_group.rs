//! `ProjectGroup` is one project in the History tab: its folder or repo, its machine when it isn't this computer, and
//! its loaded sessions newest first, copied, so a redraw finds each row's session without a search. Every session has
//! its own checkout, so there's no worktree level under it.

use crate::core::state::session_item::{NO_PROJECT, SessionItem};
use crate::features::sessions::list_entries::project_label;

#[derive(Clone, Debug)]
pub struct ProjectGroup {
    /// Empty for bare sessions, which share one group on each machine.
    pub folder: String,
    pub machine: Option<String>,
    /// Custom Assembly project title when sessions in this group belong to a named project.
    pub project_title: Option<String>,
    /// Newest first.
    pub sessions: Vec<SessionItem>,
}

impl ProjectGroup {
    /// The projects of `items` (newest first, as `Sessions` holds them), the one with the newest session first.
    pub fn all(items: &[SessionItem]) -> Vec<ProjectGroup> {
        let mut groups: Vec<ProjectGroup> = Vec::new();
        for item in items {
            let machine = item.machine.clone().filter(|machine| !machine.is_empty());
            let (folder, title) = if item.is_bare {
                ("", None)
            } else {
                (
                    item.repo_url.as_str(),
                    item.project_title().map(str::to_owned),
                )
            };
            match groups
                .iter_mut()
                .find(|group| group.folder == folder && group.machine == machine)
            {
                Some(group) => {
                    if group.project_title.is_none() {
                        group.project_title = title;
                    }
                    group.sessions.push(item.clone());
                }
                None => groups.push(ProjectGroup {
                    folder: folder.to_owned(),
                    machine,
                    project_title: title,
                    sessions: vec![item.clone()],
                }),
            }
        }
        groups
    }

    /// Its header's name, preferring custom Assembly `project_title` when present, else as the
    /// sessions column's project header says it: "owner/repo · Workbox Test".
    pub fn label(&self) -> String {
        let name = if self.folder.is_empty() {
            NO_PROJECT
        } else if let Some(title) = self
            .project_title
            .as_deref()
            .map(str::trim)
            .filter(|title| !title.is_empty())
        {
            title
        } else {
            project_label(&self.folder)
        };
        match &self.machine {
            Some(machine) => format!("{name} · {machine}"),
            None => name.to_string(),
        }
    }

    /// What its fold and its rows shown are kept under.
    pub fn key(&self) -> (Option<String>, String) {
        (self.machine.clone(), self.folder.clone())
    }
}

#[cfg(test)]
#[path = "project_group_tests.rs"]
mod tests;
