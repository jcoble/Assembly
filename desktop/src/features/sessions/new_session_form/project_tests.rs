use super::{TestAppContext, json, opened};
use crate::features::projects::{project_chooser::ProjectChoice, projects::ProjectRecord};
fn project(id: &str, machine: &str, root: &str) -> ProjectRecord {
    serde_json::from_value(
        json!({"id":id,"machine":machine,"rootPath":root,"title":"Same title","repoKey":null,
        "pinnedAt":null,"removedAt":null,"createdAt":1,"lastUsedAt":null}),
    )
    .unwrap()
}
#[gpui::test]
fn opening_a_project_draft_keeps_the_exact_copy_and_never_creates_a_session(
    cx: &mut TestAppContext,
) {
    let (form, client, cx) = opened(cx);
    client.fake.queue_answer(Ok(json!({"agents":[]})));
    form.update_in(cx, |form, window, cx| {
        form.fill_project(project("local-copy", "local", "/local/one"), window, cx);
        form.fill_project(
            project("remote-copy", "Workbox Test", "/remote/two"),
            window,
            cx,
        );
    });
    cx.run_until_parked();
    form.read_with(cx, |form, cx| {
        let selected = form.selected_project.as_ref().unwrap();
        assert_eq!(selected.id, "remote-copy");
        assert_eq!(selected.root_path, "/remote/two");
        assert_eq!(selected.machine, "Workbox Test");
        assert_eq!(form.machine.as_deref(), Some("Workbox Test"));
        assert_eq!(
            form.project_chooser.read(cx).choice(),
            &ProjectChoice::Project("remote-copy".into())
        );
        assert!(form.attempt.is_none());
        assert!(
            form.cwd.is_none(),
            "registry path alone does not authorize provider configuration"
        );
    });
    assert!(
        !client
            .fake
            .calls()
            .iter()
            .any(|(method, _)| method == "sessions/create")
    );
}
#[gpui::test]
fn selecting_no_project_clears_the_registry_choice_without_creating_a_session(
    cx: &mut TestAppContext,
) {
    let (form, client, cx) = opened(cx);
    form.update_in(cx, |form, window, cx| {
        form.fill_project(project("one", "local", "/original"), window, cx);
        form.select_project(None, window, cx);
    });
    form.read_with(cx, |form, _| assert!(form.selected_project.is_none()));
    assert!(
        !client
            .fake
            .calls()
            .iter()
            .any(|(method, _)| method == "sessions/create")
    );
}

#[gpui::test]
fn stale_async_project_preselection_does_not_overwrite_newer_choice(cx: &mut TestAppContext) {
    let (form, client, cx) = opened(cx);
    client.fake.queue_answer(Ok(json!({"agents":[]})));

    // A background location reload before the lookup resolves must not block the pre-selection.
    let initial_revision = form.read_with(cx, |form, _| form.project_selection_revision());
    form.update(cx, |form, cx| form.reload_location(cx));
    cx.run_until_parked();
    form.update_in(cx, |form, window, cx| {
        form.fill_project_if_unchanged(
            project("requested", "local", "/requested"),
            initial_revision,
            window,
            cx,
        );
    });
    form.read_with(cx, |form, _| {
        assert_eq!(
            form.selected_project.as_ref().map(|item| item.id.as_str()),
            Some("requested")
        );
    });

    // Once the user selects a different project (or clears to No project), an older lookup is ignored.
    let stale_revision = form.read_with(cx, |form, _| form.project_selection_revision());
    form.update_in(cx, |form, window, cx| {
        form.select_project(
            Some(project("user-choice", "local", "/user-choice")),
            window,
            cx,
        );
        form.fill_project_if_unchanged(
            project("slow-lookup", "local", "/slow"),
            stale_revision,
            window,
            cx,
        );
    });
    form.read_with(cx, |form, _| {
        assert_eq!(
            form.selected_project.as_ref().map(|item| item.id.as_str()),
            Some("user-choice")
        );
    });

    let before_clear = form.read_with(cx, |form, _| form.project_selection_revision());
    form.update_in(cx, |form, window, cx| {
        form.select_project(None, window, cx);
        form.fill_project_if_unchanged(
            project("slow-lookup", "local", "/slow"),
            before_clear,
            window,
            cx,
        );
    });
    form.read_with(cx, |form, _| assert!(form.selected_project.is_none()));
}

#[gpui::test]
fn fill_project_with_folder_keeps_worktree_override_until_project_changes(cx: &mut TestAppContext) {
    let (form, _client, cx) = opened(cx);
    form.update_in(cx, |form, window, cx| {
        form.fill_project_with_folder(
            project("proj-1", "local", "/dev/Assembly"),
            Some("/dev/worktrees/feat-verify-wt".into()),
            window,
            cx,
        );
    });
    form.read_with(cx, |form, _| {
        assert_eq!(form.selected_project_id(), Some("proj-1"));
        assert_eq!(
            form.preferred_folder(),
            Some("/dev/worktrees/feat-verify-wt")
        );
    });

    // Manually switching projects clears the linked worktree override.
    form.update_in(cx, |form, window, cx| {
        form.select_project(Some(project("proj-2", "local", "/dev/Other")), window, cx);
    });
    form.read_with(cx, |form, _| {
        assert_eq!(form.selected_project_id(), Some("proj-2"));
        assert_eq!(form.preferred_folder(), None);
    });
}
