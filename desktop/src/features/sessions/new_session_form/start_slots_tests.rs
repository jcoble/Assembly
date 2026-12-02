//! Unit tests for `NewSessionForm` empty-provider agent picker actions and Enter/Send guard (`start_slots.rs`).

use std::rc::Rc;

use gpui::TestAppContext;
use gpui_kit::{AppContext as _, Entity, Modifiers, VisualTestContext, base::Root};
use serde_json::json;

use super::{NewSessionForm, empty_agent_menu_label};
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::state::machines::Machines;
use crate::core::state::preferences::Preferences;
use crate::core::state::selected_session::SelectedSession;
use crate::features::session::client::fake_client::FakeClient;

fn open_empty_form(
    cx: &mut TestAppContext,
) -> (Entity<NewSessionForm>, FakeClient, &mut VisualTestContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        Preferences::init(cx);
        Machines::start_holding(
            vec![
                (
                    "local".into(),
                    json!({ "name": null, "kind": "local", "reachable": true, "checked": true }),
                ),
                (
                    "workbox-test".into(),
                    json!({ "name": "workbox-test", "kind": "remote", "reachable": true, "checked": true }),
                ),
            ],
            cx,
        );
    });
    let client = FakeClient::default();
    client.queue_answer(Ok(json!({ "agents": [] })));
    let fake = client.clone();
    let form_slot: Rc<std::cell::RefCell<Option<Entity<NewSessionForm>>>> = Default::default();
    let slot = form_slot.clone();
    let (_root, cx) = cx.add_window_view(move |window, cx| {
        let form = cx.new(|cx| {
            let mut form = NewSessionForm::with_client(Rc::new(fake), window, cx);
            form.centered = true;
            form.observe_connection(true, Some(1), cx);
            form
        });
        *slot.borrow_mut() = Some(form.clone());
        Root::new(form, window, cx)
    });
    cx.run_until_parked();
    let form = form_slot.borrow().clone().expect("form mounted");
    (form, client, cx)
}

#[test]
fn empty_agent_menu_label_matches_local_and_remote_machines() {
    assert_eq!(empty_agent_menu_label(None), "Set up an AI provider…");
    assert_eq!(empty_agent_menu_label(Some("")), "Set up an AI provider…");
    assert_eq!(
        empty_agent_menu_label(Some("workbox-test")),
        "No providers installed on workbox-test — Install in Settings…"
    );
}

#[gpui::test]
fn empty_agent_picker_opens_settings_providers_for_local_and_remote_machines(
    cx: &mut TestAppContext,
) {
    let (form, client, cx) = open_empty_form(cx);
    cx.update(|window, cx| window.draw(cx).clear(cx));

    // Local machine empty -> opens dropdown and clicks actionable setup item.
    cx.update(|_, cx| _ = SharedWebView::take_test_events(cx));
    let trigger = cx.debug_bounds("new:agent").expect("agent picker button");
    cx.simulate_click(trigger.center(), Modifiers::none());
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let item = cx
        .debug_bounds("new:setup-agent")
        .expect("actionable local setup item");
    cx.simulate_click(item.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(
        cx.update(|_, cx| SharedWebView::take_test_events(cx)),
        vec![json!({ "type": "openSettings", "section": "plugins" })]
    );

    // Switch to remote machine with 0 providers -> verify actionable item still routes to Settings -> Providers.
    client.queue_answer(Ok(json!({ "agents": [] })));
    form.update(cx, |form, cx| {
        form.pick_machine(Some("workbox-test".into()), cx);
    });
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let trigger = cx.debug_bounds("new:agent").expect("agent picker button");
    cx.simulate_click(trigger.center(), Modifiers::none());
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let item = cx
        .debug_bounds("new:setup-agent")
        .expect("actionable remote setup item");
    cx.simulate_click(item.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(
        cx.update(|_, cx| SharedWebView::take_test_events(cx)),
        vec![json!({ "type": "openSettings", "section": "plugins" })]
    );
}

#[gpui::test]
fn pressing_enter_with_empty_agents_shows_gentle_prompt_instead_of_swallowing_enter(
    cx: &mut TestAppContext,
) {
    let (form, client, cx) = open_empty_form(cx);
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let composer = form.read_with(cx, |form, _| form.start_composer.clone());
    composer.update_in(cx, |composer, window, cx| {
        composer.type_text("hello", window, cx);
        composer.send_for_test(window, cx);
    });
    cx.run_until_parked();

    let error = composer.read_with(cx, |composer, _| composer.error_text().cloned());
    assert_eq!(
        error.as_ref().map(|s| s.as_ref()),
        Some("Set up an AI provider in Settings to start a session.")
    );
    assert!(
        !client
            .calls()
            .iter()
            .any(|(method, _)| method == "sessions/create")
    );

    // The inline notice button in NewSessionForm also routes directly to Settings -> Providers.
    cx.update(|_, cx| _ = SharedWebView::take_test_events(cx));
    let setup = cx
        .debug_bounds("new:setup-providers")
        .expect("inline setup providers button");
    cx.simulate_click(setup.center(), Modifiers::none());
    cx.run_until_parked();
    assert_eq!(
        cx.update(|_, cx| SharedWebView::take_test_events(cx)),
        vec![json!({ "type": "openSettings", "section": "plugins" })]
    );
}
