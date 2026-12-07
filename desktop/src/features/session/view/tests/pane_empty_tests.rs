//! Tests for empty-session onboarding / start-thread views in `SessionPane` (`pane_empty.rs`).

use std::cell::Cell;
use std::rc::Rc;

use futures_channel::mpsc::unbounded;
use gpui::TestAppContext;
use gpui_kit::{Entity, Modifiers, VisualTestContext};
use serde_json::json;

use super::{NewThreadRequested, SessionPane};
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::socket::client::SocketClient;
use crate::core::socket::endpoint::Endpoint;
use crate::core::socket::fake_backend::{FakeBackend, Reply, hello};
use crate::core::socket::test_wait::until;
use crate::core::state::machines::Machines;
use crate::core::state::preferences::Preferences;
use crate::features::session::client::fake_client::FakeClient;
use crate::features::session::client::session_client::CallError;
use crate::features::session::client::socket_session_client::SocketSessionClient;

fn open_pane(cx: &mut TestAppContext) -> (Entity<SessionPane>, FakeClient, &mut VisualTestContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        Preferences::init(cx);
    });
    let client = FakeClient::default();
    let fake = client.clone();
    let (pane, cx) =
        cx.add_window_view(move |window, cx| SessionPane::new(Rc::new(fake), window, cx));
    (pane, client, cx)
}

#[gpui::test]
fn empty_session_pane_shows_welcome_card_when_zero_providers_and_routes_actions(
    cx: &mut TestAppContext,
) {
    let (pane, client, cx) = open_pane(cx);
    let requested = Rc::new(Cell::new(0));
    let count = requested.clone();
    let _sub = cx.update(|_, cx| {
        cx.subscribe(&pane, move |_, _: &NewThreadRequested, _| {
            count.set(count.get() + 1);
        })
    });

    client.queue_answer(Ok(json!({ "agents": [] })));
    pane.update(cx, |pane, cx| pane.refresh_empty_providers(cx));
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    assert!(cx.debug_bounds("empty-welcome-card").is_some());
    assert!(cx.debug_bounds("empty-ready-state").is_none());
    // Never render a dead inert composer when no session and no draft exist.
    assert!(cx.debug_bounds("composer:send").is_none());

    cx.update(|_, cx| _ = SharedWebView::take_test_events(cx));
    let setup = cx
        .debug_bounds("empty:setup-providers")
        .expect("setup providers button");
    cx.simulate_click(setup.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(
        cx.update(|_, cx| SharedWebView::take_test_events(cx)),
        vec![json!({ "type": "openSettings", "section": "plugins" })]
    );

    let skip = cx
        .debug_bounds("empty:skip-welcome")
        .expect("skip for now button");
    cx.simulate_click(skip.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(requested.get(), 1);
}

#[gpui::test]
fn empty_session_pane_shows_start_thread_when_provider_enabled_and_flips_on_disable(
    cx: &mut TestAppContext,
) {
    let (pane, client, cx) = open_pane(cx);
    let requested = Rc::new(Cell::new(0));
    let count = requested.clone();
    let _sub = cx.update(|_, cx| {
        cx.subscribe(&pane, move |_, _: &NewThreadRequested, _| {
            count.set(count.get() + 1);
        })
    });

    client.queue_answer(Ok(json!({
        "agents": [{ "id": "codex", "name": "Codex", "targetId": "t1" }]
    })));
    pane.update(cx, |pane, cx| pane.refresh_empty_providers(cx));
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    assert!(cx.debug_bounds("empty-ready-state").is_some());
    assert!(cx.debug_bounds("empty-welcome-card").is_none());
    assert!(cx.debug_bounds("composer:send").is_none());

    let start = cx
        .debug_bounds("empty:start-thread")
        .expect("start thread button");
    cx.simulate_click(start.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(requested.get(), 1);

    // Disabling the only provider via Preferences flips empty Chat to the setup card immediately.
    cx.update(|_, cx| {
        Preferences::apply_change_for_test("providers.disabled", json!(["codex"]), cx);
    });
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    assert!(cx.debug_bounds("empty-welcome-card").is_some());
    assert!(cx.debug_bounds("empty-ready-state").is_none());
}

#[gpui::test]
async fn empty_session_pane_discovers_providers_on_socket_connect_and_reachable_remotes(
    cx: &mut TestAppContext,
) {
    cx.executor().allow_parking();
    let backend = FakeBackend::start(move |frame| {
        if let Some(replies) = hello(frame) {
            return replies;
        }
        let id = frame["id"].clone();
        match (
            frame["t"].as_str(),
            frame["topic"].as_str(),
            frame["feature"].as_str(),
            frame["method"].as_str(),
        ) {
            (Some("sub"), Some("machines"), _, _) => vec![Reply::Frame(json!({
                "t": "state",
                "sub": id,
                "items": [
                    { "key": "local", "item": { "name": null, "kind": "local", "reachable": true, "reason": null, "checked": true } },
                    { "key": "workbox-test", "item": { "name": "workbox-test", "kind": "remote", "reachable": true, "reason": null, "checked": true } }
                ]
            }))],
            (Some("call"), _, Some("machines"), Some("agents")) => {
                let machine = frame["args"]["machine"].as_str();
                let agents = if machine == Some("workbox-test") {
                    json!([{ "id": "claude", "name": "Claude Code", "targetId": "remote-target" }])
                } else {
                    json!([])
                };
                vec![Reply::Frame(json!({
                    "t": "result",
                    "id": id,
                    "result": { "agents": agents }
                }))]
            }
            _ => Vec::new(),
        }
    });

    cx.update(|cx| {
        gpui_kit::init(cx);
        Preferences::init(cx);
        SocketClient::start(
            Endpoint {
                port: backend.port,
                token: "secret".into(),
            },
            cx,
        );
        Machines::start(cx);
    });
    let (pane, cx) = cx
        .add_window_view(|window, cx| SessionPane::chat(Rc::new(SocketSessionClient), window, cx));

    let (changed, mut changes) = unbounded();
    let tell = changed.clone();
    let _heard = cx.update(|_, cx| cx.observe(&pane, move |_, _| _ = tell.unbounded_send(())));
    until(
        "remote provider ready in empty pane",
        &mut changes,
        &changed,
        || {
            cx.run_until_parked();
            cx.update(|window, cx| window.draw(cx).clear(cx));
            cx.debug_bounds("empty-ready-state").is_some()
        },
    )
    .await;

    assert!(
        cx.debug_bounds("empty-ready-state").is_some(),
        "remote provider on reachable workbox-test should render Start a new thread"
    );
    assert!(cx.debug_bounds("empty-welcome-card").is_none());
}

#[gpui::test]
fn empty_session_pane_resolves_welcome_card_when_agents_rpc_fails_and_keeps_none_when_aborted(
    cx: &mut TestAppContext,
) {
    let (pane, client, cx) = open_pane(cx);

    // An aborted RPC leaves providers_ready as None (loading/blank) rather than flashing onboarding.
    client.queue_answer(Err(CallError::Aborted));
    pane.update(cx, |pane, cx| pane.refresh_empty_providers(cx));
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));
    assert_eq!(
        cx.update(|_, cx| pane.read(cx).providers_ready_for_test()),
        None
    );
    assert!(cx.debug_bounds("empty-welcome-card").is_none());

    // A non-aborted RPC failure with no succeeding remotes resolves providers_ready to Some(false).
    client.queue_answer(Err(CallError::Failed("agents lookup failed".into())));
    pane.update(cx, |pane, cx| pane.refresh_empty_providers(cx));
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));
    assert_eq!(
        cx.update(|_, cx| pane.read(cx).providers_ready_for_test()),
        Some(false)
    );
    assert!(cx.debug_bounds("empty-welcome-card").is_some());
    assert!(cx.debug_bounds("empty-ready-state").is_none());
}
