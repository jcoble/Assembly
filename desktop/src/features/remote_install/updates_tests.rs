use super::{
    Machine, behind_notice, behind_words, newer_words, notice_words, row_status, update_figure,
    update_offered,
};
use crate::core::socket::client::SocketClient;
use crate::core::socket::endpoint::Endpoint;
use crate::core::socket::fake_backend::{FakeBackend, Reply, hello};
use crate::core::socket::test_wait::until;
use crate::core::state::machine::UpdateItem;
use crate::core::state::machines::Machines;
use futures_channel::mpsc::unbounded;
use gpui_kit::component::WindowExt as _;
use gpui_kit::{AppContext as _, EmptyView};
use serde_json::{Value, json};

fn machine(value: serde_json::Value) -> Machine {
    serde_json::from_value(value).unwrap()
}

fn with_updates() -> Machine {
    machine(
        json!({"name":"box","kind":"remote","reachable":true,"reason":null,"checked":true,
        "backend":{"commit":"a1b2c3d4e5","localCommit":"f6e5d4c3b2","differs":true,"version":"0.1.0","localVersion":"0.2.0","versionDiffers":false},
        "updates":[
            {"kind":"backend","name":"Backend","current":"0.1.0","wanted":"0.1.0","state":"behind"},
            {"kind":"adapter","name":"codex-acp","current":"1.0.0","wanted":"1.1.0","state":"behind"},
            {"kind":"cli","name":"codex","current":"2.0.0","wanted":"2.0.0","state":"current"},
            {"kind":"cli","name":"claude","current":null,"wanted":null,"state":"unknown"}]}),
    )
}

#[test]
fn it_reads_the_exact_wire_shape_and_older_backends_without_any_of_it() {
    assert_eq!(with_updates().behind().count(), 2);
    let plain =
        machine(json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true}));
    assert_eq!(plain.behind().count(), 0);
    assert_eq!(plain.backend_note(), None);
}

#[test]
fn the_notice_names_what_is_behind_and_stays_quiet_otherwise() {
    let machines = [with_updates()];
    assert_eq!(
        behind_words(machines.iter()).as_deref(),
        Some("Behind on box: Backend, codex-acp.")
    );
    let current = [machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,
        "updates":[{"kind":"cli","name":"codex","current":"2.0.0","wanted":"2.0.0","state":"current"}]}),
    )];
    assert_eq!(behind_words(current.iter()), None);
}

#[test]
fn what_is_ahead_says_so_and_a_backend_says_this_app_is_lower() {
    let item = |kind: &str, name: &str, current: &str, wanted: &str| UpdateItem {
        kind: kind.into(),
        name: name.into(),
        current: Some(current.into()),
        wanted: Some(wanted.into()),
        state: "newer".into(),
        ..Default::default()
    };
    assert_eq!(
        newer_words(&item("backend", "Backend", "0.2.0", "0.1.0")).as_deref(),
        Some("Backend 0.2.0, newer than this app's 0.1.0")
    );
    assert_eq!(
        newer_words(&item("adapter", "codex-acp", "2.0.0", "1.0.0")).as_deref(),
        Some("codex-acp 2.0.0, newer than 1.0.0")
    );
}

#[test]
fn the_notice_points_at_the_button_a_delivered_app_has() {
    let text = behind_notice("Behind on box: codex-acp.");
    assert_eq!(
        text,
        "Behind on box: codex-acp. Use Update everything in Settings to update them."
    );
}

#[test]
fn a_check_says_nothing_is_behind_only_when_every_piece_was_read() {
    let checked = |updates: serde_json::Value| {
        machine(
            json!({"name":"box","kind":"remote","reachable":true,"reason":null,"checked":true,"updates":updates}),
        )
    };
    let current =
        json!({"kind":"cli","name":"codex","current":"2.0.0","wanted":"2.0.0","state":"current"});
    let unread =
        json!({"kind":"cli","name":"claude","current":null,"wanted":null,"state":"unknown"});
    assert_eq!(
        row_status(&checked(json!([current])), "host", "Connected"),
        "host · Connected · Nothing is behind"
    );
    assert_eq!(
        row_status(&checked(json!([current, unread])), "host", "Connected"),
        "host · Connected · Couldn't read claude"
    );
    assert_eq!(
        row_status(&checked(json!([])), "host", "Connected"),
        "host · Connected"
    );
}

#[test]
fn the_row_shows_the_commit_and_what_is_behind_as_information() {
    let shown = with_updates();
    assert_eq!(
        row_status(&shown, "host", "Connected"),
        "host · Connected · Backend a1b2c3d, differs from this app's f6e5d4c · Backend, codex-acp behind"
    );
    let same = machine(
        json!({"name":"box","kind":"remote","reachable":true,"reason":null,"checked":true,
        "backend":{"commit":"a1b2c3d4e5","localCommit":"a1b2c3d4e5","differs":false}}),
    );
    assert_eq!(
        row_status(&same, "host", "Connected"),
        "host · Connected · Backend a1b2c3d, same as this app"
    );
    let updating = machine(
        json!({"name":"box","kind":"remote","reachable":true,"reason":null,"checked":true,
        "updating":true,"updateNote":"Waiting."}),
    );
    assert_eq!(
        row_status(&updating, "host", "Connected"),
        "host · Connected · Waiting."
    );
}

// With nothing there to ask, "same as this app" and "Nothing is behind" were only what it last said; a real card said
// them after the install had been removed.
#[test]
fn a_machine_that_did_not_answer_claims_no_versions_but_keeps_its_note() {
    let offline = |extra: serde_json::Value| {
        let mut value = json!({"name":"box","kind":"remote","reachable":false,"reason":"didn't answer","checked":true,
            "backend":{"commit":"a1b2c3d4e5","localCommit":"a1b2c3d4e5","differs":false},
            "updates":[{"kind":"adapter","name":"codex-acp","current":"1.0.0","wanted":"1.1.0","state":"behind"}]});
        value
            .as_object_mut()
            .unwrap()
            .extend(extra.as_object().unwrap().clone());
        machine(value)
    };
    assert_eq!(
        row_status(&offline(json!({})), "host", "Offline"),
        "host · Offline"
    );
    assert_eq!(
        row_status(
            &offline(json!({"updateNote":"Install failed: no."})),
            "host",
            "Offline"
        ),
        "host · Offline · Install failed: no."
    );
    assert_eq!(
        row_status(
            &offline(json!({"updating":true,"updateNote":"Sending…"})),
            "host",
            "Offline"
        ),
        "host · Offline · Sending…"
    );
}

#[test]
fn a_ready_update_says_so_and_stops_counting_as_behind_on_this_machine() {
    let ready = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":"2.0.0",
        "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"}]}),
    );
    assert_eq!(
        row_status(&ready, "Local", "Connected"),
        "Local · Connected · Assembly 2.0.0 installs when you quit, or now with Restart to Update"
    );
    assert_eq!(behind_words(std::iter::once(&ready)), None);
}

#[test]
fn with_an_update_ready_this_machines_tools_can_still_be_updated_from_its_card() {
    let tools = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":"2.0.0",
        "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"},
                   {"kind":"cli","name":"codex","current":"1.0.0","wanted":"2.0.0","state":"behind"}]}),
    );
    assert!(update_offered(&tools));
    assert_eq!(
        row_status(&tools, "Local", "Connected"),
        "Local · Connected · Assembly 2.0.0 installs when you quit, or now with Restart to Update · codex behind"
    );
    assert_eq!(
        behind_words(std::iter::once(&tools)).as_deref(),
        Some("Behind on This machine: codex.")
    );

    // Only the app itself behind, and ready: that's the restart button's.
    let app = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":"2.0.0",
        "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"}]}),
    );
    assert!(!update_offered(&app));
}

#[test]
fn a_press_of_restart_shows_on_the_card_as_well() {
    let waiting = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":"2.0.0",
        "restarting":true,"restartNote":"Waiting for running sessions to finish…"}),
    );
    assert_eq!(
        row_status(&waiting, "Local", "Connected"),
        "Local · Connected · Waiting for running sessions to finish… · Assembly 2.0.0 installs when you quit, or now with Restart to Update"
    );
}

#[test]
fn a_machine_this_app_cant_update_says_why_and_offers_neither_button() {
    let old = machine(
        json!({"name":"box","kind":"remote","reachable":false,"reason":"not checked yet","checked":true,
        "cantUpdate":"Saved with the token file x, not an install's own, so this app can't install or update here. Clear the token file in Settings to install.",
        "updates":[{"kind":"backend","name":"Backend","current":"0.1.0","wanted":null,"state":"unknown"}]}),
    );
    assert!(row_status(&old, "box", "Offline").contains("Saved with the token file x"));
    assert!(!update_offered(&old));
    assert!(!crate::features::settings::connections::install_offered(
        &old
    ));
}

#[test]
fn while_an_update_is_ready_the_notice_says_how_it_installs_and_nothing_about_being_behind() {
    let ready = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":"2.0.0",
        "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"},
                   {"kind":"cli","name":"codex","current":"1.0.0","wanted":"2.0.0","state":"behind"}]}),
    );
    let machines = [ready, with_updates()];
    assert_eq!(
        notice_words(machines.iter()).as_deref(),
        Some("Assembly 2.0.0 is ready. It installs when you quit, or now with Restart to Update.")
    );
}

#[test]
fn with_nothing_ready_the_notice_still_points_at_update_everything() {
    let machines = [with_updates()];
    assert_eq!(
        notice_words(machines.iter()).as_deref(),
        Some(
            "Behind on box: Backend, codex-acp. Use Update everything in Settings to update them."
        )
    );
}

// The update being ready is said over the "Desktop behind" toast that came before it, not beside it.
#[gpui::test]
async fn the_ready_notice_replaces_the_behind_notice(cx: &mut gpui::TestAppContext) {
    cx.executor().allow_parking();
    let mut sub = Value::Null;
    let backend = FakeBackend::start(move |frame| {
        if let Some(replies) = hello(frame) {
            return replies;
        }
        let id = frame["id"].clone();
        let local = |ready: Value| {
            json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"restartReady":ready,
            "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"}]})
        };
        match (frame["t"].as_str(), frame["method"].as_str()) {
            (Some("sub"), _) => {
                sub = id.clone();
                vec![Reply::Frame(json!({"t":"state","sub":id,"items":[
                    {"key":"local","item":local(Value::Null)}]}))]
            }
            (Some("call"), Some("ready")) => vec![
                Reply::Frame(
                    json!({"t":"change","sub":sub,"key":"local","item":local(json!("2.0.0"))}),
                ),
                Reply::Frame(json!({"t":"result","id":id,"result":{}})),
            ],
            _ => Vec::new(),
        }
    });
    let (_, cx) = cx.add_window_view(|window, cx| {
        gpui_kit::init(cx);
        SocketClient::start(
            Endpoint {
                port: backend.port,
                token: "secret".into(),
            },
            cx,
        );
        Machines::start(cx);
        super::tell_when_behind(cx);
        let page = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(page, window, cx)
    });
    let (changed, mut changes) = unbounded();
    let machines = cx.update(|_, cx| Machines::try_global(cx).expect("the machines list"));
    let tell = changed.clone();
    let _heard = cx.update(|_, cx| cx.observe(&machines, move |_, _| _ = tell.unbounded_send(())));
    until("the behind notice", &mut changes, &changed, || {
        cx.update(|window, cx| window.notifications(cx).len()) == 1
    })
    .await;
    let call = cx.update(|_, cx| {
        SocketClient::global(cx)
            .read(cx)
            .call::<Value>("updates", "ready", json!({}), None)
    });
    _ = call.await;
    until("the update ready", &mut changes, &changed, || {
        cx.update(|_, cx| {
            let machines = machines.read(cx);
            machines
                .machines()
                .any(|machine| machine.restart_ready.is_some())
        })
    })
    .await;
    cx.run_until_parked();
    cx.update(|window, cx| assert_eq!(window.notifications(cx).len(), 1));
}

#[test]
fn the_button_shows_the_runs_one_figure_only_while_updating() {
    let running = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"updating":true,"updatePercent":42}),
    );
    assert_eq!(update_figure(&running).as_deref(), Some("Updating 42%"));
    let waiting = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"updating":true}),
    );
    assert_eq!(update_figure(&waiting), None);
    let done = machine(
        json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"updatePercent":42}),
    );
    assert_eq!(update_figure(&done), None);
}

#[gpui::test]
async fn watch_app_lifecycle_acknowledges_startup_once_quits_on_request_and_pushes_no_legacy_toast(
    cx: &mut gpui::TestAppContext,
) {
    use std::sync::Arc;
    use std::sync::atomic::{AtomicUsize, Ordering};

    cx.executor().allow_parking();
    let app_started_calls = Arc::new(AtomicUsize::new(0));
    let started_counter = app_started_calls.clone();
    let mut sub = Value::Null;
    let backend = FakeBackend::start(move |frame| {
        if let Some(replies) = hello(frame) {
            return replies;
        }
        let id = frame["id"].clone();
        let local = |quit: bool, ready: Value| {
            json!({"name":null,"kind":"local","reachable":true,"reason":null,"checked":true,"quit":quit,"restartReady":ready,
            "updates":[{"kind":"desktop","name":"Desktop","current":"1.0.0","wanted":"2.0.0","state":"behind"}]})
        };
        match (
            frame["t"].as_str(),
            frame["feature"].as_str(),
            frame["method"].as_str(),
        ) {
            (Some("sub"), _, _) => {
                sub = id.clone();
                vec![Reply::Frame(json!({"t":"state","sub":id,"items":[
                    {"key":"local","item":local(false, Value::Null)}]}))]
            }
            (Some("call"), Some("updates"), Some("appStarted")) => {
                started_counter.fetch_add(1, Ordering::SeqCst);
                vec![Reply::Frame(json!({"t":"result","id":id,"result":{}}))]
            }
            (Some("call"), Some("updates"), Some("secondUpdate")) => vec![
                Reply::Frame(
                    json!({"t":"change","sub":sub,"key":"local","item":local(false, json!("2.0.0"))}),
                ),
                Reply::Frame(json!({"t":"result","id":id,"result":{}})),
            ],
            (Some("call"), Some("updates"), Some("requestQuit")) => vec![
                Reply::Frame(
                    json!({"t":"change","sub":sub,"key":"local","item":local(true, json!("2.0.0"))}),
                ),
                Reply::Frame(json!({"t":"result","id":id,"result":{}})),
            ],
            _ => Vec::new(),
        }
    });

    let (_, cx) = cx.add_window_view(|window, cx| {
        gpui_kit::init(cx);
        SocketClient::start(
            Endpoint {
                port: backend.port,
                token: "secret".into(),
            },
            cx,
        );
        Machines::start(cx);
        super::watch_app_lifecycle(cx);
        let page = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(page, window, cx)
    });

    let (changed, mut changes) = unbounded();
    let machines = cx.update(|_, cx| Machines::try_global(cx).expect("the machines list"));
    let tell = changed.clone();
    let _heard = cx.update(|_, cx| cx.observe(&machines, move |_, _| _ = tell.unbounded_send(())));

    until("updates/appStarted sent", &mut changes, &changed, || {
        app_started_calls.load(Ordering::SeqCst) == 1
    })
    .await;
    cx.run_until_parked();
    cx.update(|window, cx| {
        assert!(
            window.notifications(cx).is_empty(),
            "hybrid lifecycle watcher must not push legacy GPUI toasts"
        );
        assert!(!super::quit_requested(cx));
    });

    // A second machines update must not send updates/appStarted again.
    let second = cx.update(|_, cx| {
        SocketClient::global(cx)
            .read(cx)
            .call::<Value>("updates", "secondUpdate", json!({}), None)
    });
    _ = second.await;
    until("second machines update", &mut changes, &changed, || {
        cx.update(|_, cx| {
            machines
                .read(cx)
                .machines()
                .any(|m| m.restart_ready.is_some())
        })
    })
    .await;
    cx.run_until_parked();
    assert_eq!(app_started_calls.load(Ordering::SeqCst), 1);
    cx.update(|window, cx| {
        assert!(window.notifications(cx).is_empty());
        assert!(!super::quit_requested(cx));
    });

    // A machine.quit signal must trigger cx.quit().
    let quit_call = cx.update(|_, cx| {
        SocketClient::global(cx)
            .read(cx)
            .call::<Value>("updates", "requestQuit", json!({}), None)
    });
    _ = quit_call.await;
    until("app quit requested", &mut changes, &changed, || {
        cx.update(|_, cx| super::quit_requested(cx))
    })
    .await;
    cx.update(|_, cx| assert!(super::quit_requested(cx)));
}

#[test]
fn enriched_track_one_and_two_fields_deserialize_with_backward_compatibility() {
    let enriched = machine(json!({
        "name": null,
        "kind": "local",
        "reachable": true,
        "reason": null,
        "checked": true,
        "autoToolsStatus": {"running": true, "deferredCount": 1, "currentLabel": "Updating adapter"},
        "applyWaitingIdle": true,
        "applyWaitingCount": 2,
        "localActiveRuns": 1,
        "localOpenTerminals": 1,
        "futureMachineField": "ignored",
        "updates": [
            {
                "kind": "desktop",
                "name": "Desktop",
                "current": "0.1.58",
                "wanted": "0.1.59",
                "state": "behind",
                "stageState": "staged",
                "stagedVersion": "0.1.59",
                "deferReason": "Waiting for 2 active sessions",
                "activeCount": 2,
                "managedBy": "assembly",
                "futureUpdateField": true
            }
        ]
    }));
    assert!(enriched.apply_waiting_idle);
    assert_eq!(enriched.apply_waiting_count, Some(2));
    assert_eq!(enriched.local_active_runs, Some(1));
    assert_eq!(enriched.local_open_terminals, Some(1));
    assert_eq!(
        enriched
            .auto_tools_status
            .as_ref()
            .and_then(|v| v["deferredCount"].as_u64()),
        Some(1)
    );
    let item = &enriched.updates[0];
    assert_eq!(item.stage_state.as_deref(), Some("staged"));
    assert_eq!(item.staged_version.as_deref(), Some("0.1.59"));
    assert_eq!(
        item.defer_reason.as_deref(),
        Some("Waiting for 2 active sessions")
    );
    assert_eq!(item.active_count, Some(2));
    assert_eq!(item.managed_by.as_deref(), Some("assembly"));

    // Legacy minimal payload without enriched fields still deserializes cleanly with defaults.
    let legacy = machine(json!({
        "name": "box",
        "kind": "remote",
        "reachable": true,
        "reason": null,
        "checked": true,
        "updates": [
            {"kind": "cli", "name": "codex", "current": "1.0.0", "wanted": "1.1.0", "state": "behind"}
        ]
    }));
    assert!(!legacy.apply_waiting_idle);
    assert_eq!(legacy.apply_waiting_count, None);
    assert_eq!(legacy.updates[0].stage_state, None);
    assert_eq!(legacy.updates[0].managed_by, None);
}
