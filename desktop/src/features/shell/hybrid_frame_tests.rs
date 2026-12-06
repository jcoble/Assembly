//! Regression tests for `HybridFrame` IPC dispatch and owner notification forwarding.

use gpui::{SystemNotificationResponse, TestAppContext};
use gpui_kit::{AppContext as _, Bounds, EmptyView, Modifiers, point, px, size};
use serde_json::json;

use super::{HybridFrame, dispatch_open_external_url, push_open_settings};
use crate::core::engine::{EngineFeed, EngineScope};
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::navigation::open_url_handler;
use crate::core::state::preferences::Preferences;
use crate::core::state::selected_session::SelectedSession;
use crate::features::board::owner_notify::OwnerNotify;
use crate::features::session::view::session_pane::NewThreadRequested;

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
