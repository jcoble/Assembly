//! How the History tab groups the loaded sessions.

use serde_json::json;

use super::ProjectGroup;
use crate::core::state::session_item::SessionItem;

fn session(id: &str, folder: &str, machine: Option<&str>) -> SessionItem {
    serde_json::from_value(
        json!({ "sessionId": id, "agent": "claude", "repoUrl": folder, "machine": machine,
        "updatedAt": 1 }),
    )
    .expect("a session item")
}

fn ids(group: &ProjectGroup) -> Vec<&str> {
    group
        .sessions
        .iter()
        .map(|item| item.session_id.as_str())
        .collect()
}

// Pins: g0-shape#15
#[test]
fn sessions_group_by_project_and_machine_newest_project_first() {
    let items = [
        session("s4", "https://github.com/jcoble/Assembly", None),
        session("s3", "/w/notes", Some("Workbox Test")),
        session("s2", "/w/notes", None),
        session("s1", "https://github.com/jcoble/Assembly", None),
        session("s0", "/w/notes", Some("")),
    ];
    let groups = ProjectGroup::all(&items);
    let labels: Vec<String> = groups.iter().map(ProjectGroup::label).collect();
    assert_eq!(labels, ["jcoble/Assembly", "notes · Workbox Test", "notes"]);
    assert_eq!(
        ids(&groups[0]),
        ["s4", "s1"],
        "each project's sessions newest first"
    );
    assert_eq!(
        ids(&groups[2]),
        ["s2", "s0"],
        "an empty machine is this computer"
    );
}

#[test]
fn only_backend_classified_bare_sessions_share_one_group_per_machine() {
    let bare = |id: &str, folder: &str, machine: Option<&str>| -> SessionItem {
        serde_json::from_value(
            json!({ "sessionId": id, "agent": "claude", "repoUrl": folder,
            "machine": machine, "isBare": true, "updatedAt": 1 }),
        )
        .expect("a session item")
    };
    let items = [
        bare("s3", "/home/me/assembly-bare", None),
        session("s2", "/home/me/assembly-bare", None),
        session("s1", "/home/me", None),
        bare(
            "s4",
            "/different-owner-home/assembly-bare",
            Some("Workbox Test"),
        ),
        bare("s0", "/home/me/assembly-bare", Some("Workbox Test")),
    ];
    let groups = ProjectGroup::all(&items);
    let labels: Vec<String> = groups.iter().map(ProjectGroup::label).collect();
    assert_eq!(
        labels,
        [
            "No project",
            "assembly-bare",
            "me",
            "No project · Workbox Test"
        ]
    );
    assert_eq!(ids(&groups[0]), ["s3"]);
    assert_eq!(ids(&groups[3]), ["s4", "s0"]);
}

#[test]
fn history_groups_prefer_custom_project_title_when_present_and_keep_machine_suffix() {
    let titled = |id: &str,
                  folder: &str,
                  machine: Option<&str>,
                  project_title: Option<&str>|
     -> SessionItem {
        serde_json::from_value(json!({
            "sessionId": id,
            "agent": "claude",
            "repoUrl": folder,
            "machine": machine,
            "projectTitle": project_title,
            "updatedAt": 1
        }))
        .expect("a session item")
    };
    let items = [
        titled(
            "s4",
            "https://github.com/jcoble/Assembly",
            None,
            Some("Assembly Core"),
        ),
        titled("s3", "/srv/relay", Some("Workbox Test"), Some("Web Relay")),
        titled("s2", "https://github.com/jcoble/Assembly", None, None),
        titled("s1", "/w/plain", None, Some("   ")),
    ];
    let groups = ProjectGroup::all(&items);
    let labels: Vec<String> = groups.iter().map(ProjectGroup::label).collect();
    assert_eq!(
        labels,
        ["Assembly Core", "Web Relay · Workbox Test", "plain"]
    );
    assert_eq!(ids(&groups[0]), ["s4", "s2"]);
}
