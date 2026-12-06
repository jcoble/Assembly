//! Regression tests for `HybridFrame` IPC dispatch and owner notification forwarding.

use gpui::{SystemNotificationResponse, TestAppContext};
use gpui_kit::{AppContext as _, Bounds, EmptyView, Modifiers, point, px, size};
use serde_json::json;

use super::{HybridFrame, dispatch_open_external_url, push_open_settings};
use crate::core::commands::command_registry::CommandRegistry;
use crate::core::engine::{EngineFeed, EngineScope};
use crate::core::intents::open_new_project::OpenNewProject;
use crate::core::intents::open_settings::OpenProviderSettings;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::navigation::open_url_handler;
use crate::core::socket::{
    client::SocketClient,
    endpoint::Endpoint,
    fake_backend::{FakeBackend, Reply, hello},
    test_wait::until,
};
use crate::core::state::preferences::Preferences;
use crate::core::state::selected_session::SelectedSession;
use crate::features::board::owner_notify::OwnerNotify;
use crate::features::session::view::session_pane::NewThreadRequested;
use futures_channel::mpsc::unbounded;
use std::sync::{
    Arc,
    atomic::{AtomicUsize, Ordering},
};

/// Regression test for `OpenExternalUrl` arriving inside `HybridFrame`'s `this.update_in` loop while the
/// window is active: GPUI temporarily removes the active window from `cx`, so dispatching via `window` must
/// still reach `open_url_handler` and invoke the system browser, while non-web schemes stay blocked.
#[gpui::test]
fn open_external_url_inside_active_window_update_reaches_open_url_handler(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        open_url_handler::register(cx);
    });
    let (entity, cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });
    cx.update(|window, _| window.activate_window());
    cx.run_until_parked();

    // Reject non-http(s) URLs from hybrid IPC before reaching GPUI's OpenUrl handler.
    cx.update(|window, cx| {
        dispatch_open_external_url("javascript:alert(1)".into(), window, cx);
        dispatch_open_external_url("file:///etc/passwd".into(), window, cx);
    });
    cx.run_until_parked();
    assert_eq!(cx.opened_url(), None);

    // Mirror HybridFrame's `cx.spawn_in(window, async move |this, cx| this.update_in(cx, ...))` path while
    // the window is active. Hold the task until parked (never `.detach()`).
    let oauth_url =
        "https://github.com/login/oauth/authorize?client_id=test&scope=repo+read%3Auser&state=abc";
    let expected = oauth_url.to_string();
    let task = cx.update(|window, cx| {
        entity.update(cx, |_, cx| {
            cx.spawn_in(window, async move |this, cx| {
                this.update_in(cx, |_, window, cx| {
                    dispatch_open_external_url(expected, window, cx);
                })
                .expect("active window update should succeed");
            })
        })
    });
    cx.run_until_parked();
    drop(task);

    assert_eq!(cx.opened_url().as_deref(), Some(oauth_url));
}

/// Regression test verifying OS notification clicks for owner questions (`OwnerNotify` `OpenNeed`) are received
/// by `HybridFrame` via `OwnerNotify::try_global` and forwarded to SvelteKit as `{ type: "openNeed", machine, id }`.
#[gpui::test]
fn owner_notification_click_forwards_open_need_event_to_hybrid_webview(cx: &mut TestAppContext) {
    let feed = cx.update(|cx| {
        cx.set_app_identity("test.assembly", "Assembly");
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        let feed = EngineFeed::global(cx);
        OwnerNotify::start(feed.clone(), cx);
        assert!(
            OwnerNotify::try_global(cx).is_some(),
            "OwnerNotify::try_global must expose the running notifier"
        );
        feed
    });

    let (_frame, cx) = cx.add_window_view(HybridFrame::new);
    cx.run_until_parked();
    cx.update(|_, cx| {
        _ = SharedWebView::take_test_events(cx);
    });

    let scope = EngineScope {
        machine: "workbox-test".into(),
        topic: "needs_me".into(),
        key: None,
    };
    feed.update(cx, |feed, cx| {
        feed.test_snapshot(scope.clone(), vec![], cx);
    });
    cx.run_until_parked();
    feed.update(cx, |feed, cx| {
        feed.test_snapshot(
            scope,
            vec![json!({
                "entityKind": "needs_me",
                "machine": "workbox-test",
                "id": "need-42",
                "version": 1,
                "sessionId": "s1",
                "forOwner": true,
                "kind": "question",
                "state": "open",
                "text": "Ship it?"
            })],
            cx,
        );
    });
    cx.run_until_parked();

    let posted = cx.shown_system_notifications();
    assert_eq!(posted.len(), 1);
    cx.simulate_system_notification_response(SystemNotificationResponse {
        tag: posted[0].tag.clone(),
        action_id: None,
    });
    cx.run_until_parked();

    let events = cx.update(|_, cx| SharedWebView::take_test_events(cx));
    assert_eq!(
        events,
        vec![json!({
            "type": "openNeed",
            "machine": "workbox-test",
            "id": "need-42",
        })]
    );
}

#[gpui::test]
fn clicking_chat_pane_emits_chat_focused_to_hybrid_webview(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        EngineFeed::global(cx);
    });
    let (frame, cx) = cx.add_window_view(HybridFrame::new);
    cx.run_until_parked();
    let chat_bounds = Bounds::new(point(px(240.), px(52.)), size(px(640.), px(480.)));
    frame.update(cx, |frame, cx| {
        frame.chat_rect = Some(chat_bounds);
        cx.notify();
    });
    cx.update(|window, cx| window.draw(cx).clear(cx));
    cx.update(|_, cx| {
        _ = SharedWebView::take_test_events(cx);
    });

    cx.simulate_mouse_down(
        chat_bounds.center(),
        gpui_kit::MouseButton::Left,
        Modifiers::none(),
    );
    cx.run_until_parked();

    let events = cx.update(|_, cx| SharedWebView::take_test_events(cx));
    assert!(
        events.contains(&json!({ "type": "chatFocused" })),
        "expected chatFocused event, got {events:?}"
    );
}

#[gpui::test]
fn open_settings_helper_emits_open_settings_plugins_event(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        _ = SharedWebView::take_test_events(cx);
        push_open_settings("plugins", cx);
    });
    let events = cx.update(SharedWebView::take_test_events);
    assert_eq!(
        events,
        vec![json!({
            "type": "openSettings",
            "section": "plugins",
        })]
    );
}

#[gpui::test]
fn register_routes_new_project_and_provider_settings_actions_to_sveltekit(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        HybridFrame::register(cx);
        assert!(
            !CommandRegistry::items(cx).is_empty(),
            "CommandRegistry should contain the registered New project entry"
        );
    });
    let (_frame, cx) = cx.add_window_view(HybridFrame::new);
    cx.run_until_parked();
    cx.update(|_, cx| _ = SharedWebView::take_test_events(cx));

    cx.update(|window, cx| {
        window.dispatch_action(Box::new(OpenNewProject::from_command_palette()), cx);
        window.dispatch_action(
            Box::new(OpenNewProject::from_composer(Some("workbox-test".into()))),
            cx,
        );
        window.dispatch_action(Box::new(OpenProviderSettings), cx);
    });
    cx.run_until_parked();

    let events = cx.update(|_, cx| SharedWebView::take_test_events(cx));
    assert_eq!(
        events,
        vec![
            json!({
                "type": "openNewProject",
                "machine": null,
                "source": "command_palette",
            }),
            json!({
                "type": "openNewProject",
                "machine": "workbox-test",
                "source": "composer",
            }),
            json!({
                "type": "openProviderSettings",
            }),
        ]
    );
}

#[gpui::test]
fn new_thread_requested_from_empty_session_pane_opens_new_session_form(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        EngineFeed::global(cx);
    });
    let (frame, cx) = cx.add_window_view(HybridFrame::new);
    cx.run_until_parked();
    assert!(frame.read_with(cx, |frame, _| frame.creating.is_none()));

    let chat = frame.read_with(cx, |frame, _| frame.chat.clone());
    chat.update(cx, |_, cx| cx.emit(NewThreadRequested));
    cx.run_until_parked();

    frame.read_with(cx, |frame, cx| {
        assert!(frame.creating.is_some());
        assert!(frame.chat.read(cx).has_draft_for_test());
    });
}

#[gpui::test]
async fn project_created_fetches_uncached_project_and_respects_manual_override(
    cx: &mut TestAppContext,
) {
    let (changed, mut changes) = unbounded();
    let sent = changed.clone();
    let list_calls = Arc::new(AtomicUsize::new(0));
    let list_seen = list_calls.clone();
    let backend = FakeBackend::start(move |frame| {
        if let Some(answer) = hello(frame) {
            return answer;
        }
        let _ = sent.unbounded_send(());
        if frame["t"] == "sub" {
            return vec![Reply::Frame(
                json!({"t": "state", "sub": frame["id"], "items": []}),
            )];
        }
        if frame["t"] != "call" {
            return vec![];
        }
        if frame["feature"] == "projects" && frame["method"] == "list" {
            let n = list_seen.fetch_add(1, Ordering::SeqCst);
            // Return empty until `ProjectCreated` triggers `fetch_by_id`, so we prove the async fallback path.
            let projects = if n >= 2 {
                vec![json!({
                    "id": "proj-new",
                    "machine": "local",
                    "rootPath": "/dev/new-app",
                    "title": "New App",
                    "repoKey": null,
                    "pinnedAt": null,
                    "removedAt": null,
                    "createdAt": 1,
                    "lastUsedAt": null
                })]
            } else {
                vec![]
            };
            return vec![Reply::Frame(json!({
                "t": "result",
                "id": frame["id"],
                "result": { "projects": projects, "next": null }
            }))];
        }
        vec![Reply::Frame(json!({
            "t": "result",
            "id": frame["id"],
            "result": {}
        }))]
    });
    cx.executor().allow_parking();
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        SocketClient::start(
            Endpoint {
                port: backend.port,
                token: "secret".into(),
            },
            cx,
        );
    });
    let (frame, cx) = cx.add_window_view(HybridFrame::new);
    frame.update_in(cx, |frame, window, cx| {
        frame.show_new_session(None, None, window, cx);
    });
    cx.run_until_parked();
    let form = frame.read_with(cx, |frame, _| {
        frame.creating.as_ref().expect("draft open").0.clone()
    });
    let sent = changed.clone();
    let _observe = cx.update(|_, cx| {
        cx.observe(&form, move |_, _| {
            let _ = sent.unbounded_send(());
        })
    });

    // Wait for the initial empty `projects/list` call from the draft chooser to finish.
    until("initial project list", &mut changes, &changed, || {
        cx.run_until_parked();
        list_calls.load(Ordering::SeqCst) >= 1
    })
    .await;

    // Trigger Composer `+ New project…`, then deliver `ProjectCreated` before cache holds `proj-new`.
    frame.update(cx, |frame, cx| {
        frame.open_new_project(&OpenNewProject::from_composer(None), cx);
    });
    list_calls.store(2, Ordering::SeqCst);
    frame.update_in(cx, |frame, window, cx| {
        frame.handle_project_created("proj-new".into(), window, cx);
    });
    until("created project selected", &mut changes, &changed, || {
        cx.run_until_parked();
        form.read_with(cx, |form, _| form.selected_project_id() == Some("proj-new"))
    })
    .await;

    // Now open `+ New project…` again, simulate the user switching projects manually before
    // `ProjectCreated` arrives, and verify `fill_project_if_unchanged` refuses to clobber their pick.
    frame.update(cx, |frame, cx| {
        frame.open_new_project(&OpenNewProject::from_composer(None), cx);
    });
    let manual: crate::features::projects::projects::ProjectRecord =
        serde_json::from_value(json!({
            "id": "proj-manual",
            "machine": "local",
            "rootPath": "/dev/manual",
            "title": "Manual Pick",
            "repoKey": null,
            "pinnedAt": null,
            "removedAt": null,
            "createdAt": 1,
            "lastUsedAt": null
        }))
        .unwrap();
    frame.update_in(cx, |frame, window, cx| {
        if let Some((form, _)) = &frame.creating {
            form.update(cx, |form, cx| form.fill_project(manual, window, cx));
        }
        frame.handle_project_created("proj-new".into(), window, cx);
    });
    cx.run_until_parked();
    frame.read_with(cx, |frame, cx| {
        assert_eq!(
            frame
                .creating
                .as_ref()
                .and_then(|(form, _)| form.read(cx).selected_project_id()),
            Some("proj-manual")
        );
    });
}

#[gpui::test]
async fn new_session_with_worktree_folder_preserves_worktree_cwd_and_project(
    cx: &mut TestAppContext,
) {
    let (changed, mut changes) = unbounded();
    let sent = changed.clone();
    let backend = FakeBackend::start(move |frame| {
        if frame["t"] == "hello" {
            let _ = sent.unbounded_send(());
            return vec![Reply::Frame(
                json!({"t": "welcome", "protocol": 1, "machine": "fixture-host", "engine": "box"}),
            )];
        }
        let _ = sent.unbounded_send(());
        if frame["t"] == "sub" {
            return vec![Reply::Frame(
                json!({"t": "state", "sub": frame["id"], "items": []}),
            )];
        }
        if frame["t"] != "call" {
            return vec![];
        }
        let project = json!({
            "id": "proj-1",
            "machine": "local",
            "rootPath": "/dev/Assembly",
            "title": "Assembly Core",
            "repoKey": null,
            "pinnedAt": null,
            "removedAt": null,
            "createdAt": 1,
            "lastUsedAt": null
        });
        if frame["feature"] == "sessions" && frame["method"] == "resolve_source" {
            return vec![Reply::Frame(json!({
                "t": "result",
                "id": frame["id"],
                "result": { "machine": "box", "generation": 0, "routeMachine": null }
            }))];
        }
        if frame["feature"] == "projects" && frame["method"] == "list" {
            return vec![Reply::Frame(json!({
                "t": "result",
                "id": frame["id"],
                "result": { "projects": [project], "next": null }
            }))];
        }
        if frame["feature"] == "projects" && frame["method"] == "inspectPath" {
            assert_eq!(frame["args"]["machine"], "local");
            assert_eq!(frame["args"]["path"], "/dev/worktrees/feat-verify-wt");
            return vec![Reply::Frame(json!({
                "t": "result",
                "id": frame["id"],
                "result": {
                    "inspection": {
                        "rootPath": "/dev/worktrees/feat-verify-wt",
                        "isGit": true
                    },
                    "existingProject": project,
                    "isLinkedWorktree": true,
                    "mainCheckoutPath": "/dev/Assembly"
                }
            }))];
        }
        vec![Reply::Frame(json!({
            "t": "result",
            "id": frame["id"],
            "result": {}
        }))]
    });
    cx.executor().allow_parking();
    let (main_socket, bulk_socket) = cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        let endpoint = Endpoint {
            port: backend.port,
            token: "secret".into(),
        };
        let main = SocketClient::start(endpoint.clone(), cx);
        let bulk = SocketClient::start_bulk(endpoint, cx);
        (main, bulk)
    });
    let sent_main = changed.clone();
    let sent_bulk = changed.clone();
    let _sockets = cx.update(|cx| {
        (
            cx.observe(&main_socket, move |_, _| _ = sent_main.unbounded_send(())),
            cx.observe(&bulk_socket, move |_, _| _ = sent_bulk.unbounded_send(())),
        )
    });
    until(
        "main and bulk sockets ready",
        &mut changes,
        &changed,
        || {
            cx.read(|cx| {
                main_socket.read(cx).connection_generation().is_some()
                    && bulk_socket.read(cx).connection_generation().is_some()
            })
        },
    )
    .await;

    let (frame, cx) = cx.add_window_view(HybridFrame::new);
    frame.update_in(cx, |frame, window, cx| {
        frame.show_new_session(
            Some("proj-1".into()),
            Some("/dev/worktrees/feat-verify-wt".into()),
            window,
            cx,
        );
    });
    let form = frame.read_with(cx, |frame, _| {
        frame.creating.as_ref().expect("draft open").0.clone()
    });
    let sent = changed.clone();
    let _observe = cx.update(|_, cx| {
        cx.observe(&form, move |_, _| {
            let _ = sent.unbounded_send(());
        })
    });
    until("worktree cwd inspected", &mut changes, &changed, || {
        cx.run_until_parked();
        form.read_with(cx, |form, _| {
            form.selected_project_id() == Some("proj-1")
                && form.preferred_folder() == Some("/dev/worktrees/feat-verify-wt")
                && form.cwd() == Some("/dev/worktrees/feat-verify-wt")
        })
    })
    .await;
}
