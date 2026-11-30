//! The pane's actions on the fake client: opening a tool call and its detail, a fold, answering an ask, stopping a
//! task.

use gpui::TestAppContext;
use gpui_kit::{Entity, VisualTestContext};
use serde_json::{Value, json};

use std::rc::Rc;
use std::time::Instant;

use super::SessionPane;
use super::tests::{jump, live, open, page, row, show, user};
use crate::core::theme::grow::GROW;
use crate::core::ui::expand_row::{ExpandRow, ExpandRowEvent};
use crate::features::session::client::fake_client::FakeClient;
use crate::features::session::composer::shape::Lock;
use crate::features::session::model::change::Change;
use crate::features::session::model::entries::Entry;
use crate::features::session::rows::tool::ToolState;
use crate::features::session::view::session_action::SessionAction;

fn tool(seq: i64, state: &str) -> Value {
    row(
        seq,
        "tool",
        Some("t1"),
        json!({ "name": "Edit", "state": state, "summary": "src/main.rs", "hasDetail": true }),
    )
}

fn detail(diff: &str) -> Value {
    json!({ "diff": diff, "truncated": false, "outputBytes": 0, "diffBytes": diff.len() })
}

fn act(pane: &Entity<SessionPane>, action: SessionAction, cx: &mut VisualTestContext) {
    pane.update_in(cx, |pane, window, cx| pane.on_action(action, window, cx));
    cx.run_until_parked();
}

/// The kit's state behind the form above the composer, once the pane has drawn it.
fn form_of(
    pane: &Entity<SessionPane>,
    ask_id: &str,
    cx: &mut VisualTestContext,
) -> Entity<gpui_kit::component::questionnaire::QuestionnaireState> {
    cx.run_until_parked();
    cx.update(|_, cx| {
        pane.read(cx)
            .forms
            .get(ask_id)
            .map(|form| form.read(cx).kit_state())
    })
    .expect("its form is drawn")
}

/// The row the pane drew for an item that opens in place.
fn expand_row(
    pane: &Entity<SessionPane>,
    key: &str,
    cx: &mut VisualTestContext,
) -> Entity<ExpandRow> {
    cx.update(|_, cx| pane.read(cx).expands.get(key).map(|(row, _)| row.clone()))
        .expect("its row is drawn")
}

/// A click on its title, as the row takes one: it opens or shuts, and says so.
fn click(pane: &Entity<SessionPane>, key: &str, cx: &mut VisualTestContext) {
    expand_row(pane, key, cx).update(cx, |row, cx| {
        let open = !row.is_open();
        row.set_open(open, true, cx);
        cx.emit(if open {
            ExpandRowEvent::Opened
        } else {
            ExpandRowEvent::Closed
        });
    });
    cx.run_until_parked();
}

/// A session open at its first page, with no calls left over.
fn opened(
    rows: Vec<Value>,
    cx: &mut TestAppContext,
) -> (Entity<SessionPane>, FakeClient, &mut VisualTestContext) {
    let (pane, client, cx) = open(cx);
    show(&pane, "s1", cx);
    let last = rows
        .iter()
        .map(|row| row["seq"].as_i64().unwrap())
        .max()
        .unwrap_or(0);
    client.queue_answer(Ok(page(rows, false, Some("r1"))));
    jump(&client, last, cx);
    (pane, client, cx)
}

fn calls_after(client: &FakeClient, skip: usize) -> Vec<(String, Value)> {
    client.calls().into_iter().skip(skip).collect()
}

// Pins: g0-session#14, g0-session#15, g0-session#34
#[gpui::test]
fn an_opened_tool_call_reads_its_detail_once_and_again_when_its_state_changes(
    cx: &mut TestAppContext,
) {
    let (pane, client, cx) = opened(vec![user(1, "go"), tool(2, "started")], cx);
    client.queue_answer(Ok(detail("")));
    click(&pane, "tool:t1", cx);
    assert_eq!(
        calls_after(&client, 1),
        [(
            "rows/tool".to_string(),
            json!({ "session": "s1", "item": "t1" })
        )]
    );
    let kept = |cx: &mut VisualTestContext| {
        cx.update(|_, cx| {
            pane.read(cx)
                .kept
                .get("tool:t1")
                .cloned()
                .unwrap_or_default()
        })
    };
    assert!(kept(cx).open);
    assert_eq!(
        kept(cx).detail.map(|(state, _)| state),
        Some(ToolState::Started)
    );
    click(&pane, "tool:t1", cx);
    assert!(!kept(cx).open, "a second click shuts it");
    click(&pane, "tool:t1", cx);
    assert_eq!(
        client.calls().len(),
        2,
        "opening it again at the same state reads nothing"
    );
    client.queue_answer(Ok(detail("+fn main() {}")));
    live(&client, tool(3, "completed"), cx);
    assert_eq!(
        client.calls().len(),
        3,
        "the finished edit's diff is read while it's open"
    );
    let (state, read) = kept(cx).detail.unwrap();
    assert_eq!(
        (state, read.diff.as_deref()),
        (ToolState::Completed, Some("+fn main() {}"))
    );
}

// Pins: g0-session#14
#[gpui::test]
fn a_closed_tool_call_reads_nothing_when_its_state_changes(cx: &mut TestAppContext) {
    let (_pane, client, cx) = opened(vec![user(1, "go"), tool(2, "started")], cx);
    live(&client, tool(3, "completed"), cx);
    assert_eq!(client.calls().len(), 1);
}

fn finished_turn() -> Vec<Value> {
    vec![
        user(1, "go"),
        row(2, "turn", None, json!({ "state": "started" })),
        tool(3, "completed"),
        row(4, "message", Some("m1"), json!({ "blocks": [] })),
        row(
            5,
            "stats",
            None,
            json!({ "runId": "r1", "status": "completed", "durationMs": 4200, "toolCalls": 1 }),
        ),
        row(6, "turn", None, json!({ "state": "finished" })),
    ]
}

fn entries(pane: &Entity<SessionPane>, cx: &mut VisualTestContext) -> Vec<Entry> {
    cx.update(|_, cx| pane.read(cx).entries(cx))
}

// Pins: g0-session#9, g0-session#34
#[gpui::test]
fn a_finished_turns_fold_opens_and_closes_by_its_run(cx: &mut TestAppContext) {
    let (pane, _client, cx) = open(cx);
    show(&pane, "s1", cx);
    _client.queue_answer(Ok(page(finished_turn(), false, None)));
    jump(&_client, 6, cx);
    let tool_shown = |entries: &[Entry], pane: &Entity<SessionPane>, cx: &mut VisualTestContext| {
        cx.update(|_, cx| {
            let items = &pane.read(cx).view.items;
            entries.iter().any(|entry| match entry {
                Entry::FoldHeading { open_items, .. } => {
                    open_items.iter().any(|at| items[*at].key == "tool:t1")
                }
                Entry::Item(at) => items[*at].key == "tool:t1",
                _ => false,
            })
        })
    };
    let closed = entries(&pane, cx);
    assert!(
        closed
            .iter()
            .any(|entry| matches!(entry, Entry::FoldHeading { run_id, .. } if run_id == "r1"))
    );
    assert!(!tool_shown(&closed, &pane, cx));
    act(
        &pane,
        SessionAction::ToggleFold {
            run_id: "r1".into(),
        },
        cx,
    );
    assert!(tool_shown(&entries(&pane, cx), &pane, cx));
    // Opened, its work grows in place inside its fold heading, toggled just now (g0-session#34).
    let growing = |cx: &mut VisualTestContext| {
        cx.update(|_, cx| {
            let pane = pane.read(cx);
            let entries = pane.entries(cx);
            let fold = entries.iter().find_map(|entry| pane.open_fold_of(entry));
            (
                fold.map(|(key, open, _)| (key, open)),
                pane.growing.contains("fold:r1"),
            )
        })
    };
    assert_eq!(growing(cx), (Some(("fold:r1".into(), true)), true));
    act(
        &pane,
        SessionAction::ToggleFold {
            run_id: "r1".into(),
        },
        cx,
    );
    // Shutting, its work stays inside its fold heading while growing shut, and clears once the ease is done.
    assert_eq!(growing(cx), (Some(("fold:r1".into(), false)), true));
    pane.update_in(cx, |pane, window, cx| {
        pane.kept.get_mut("fold:r1").unwrap().toggled_at = Some(Instant::now() - GROW);
        pane.grow_frame(window, cx);
    });
    assert!(!tool_shown(&entries(&pane, cx), &pane, cx));
    assert_eq!(growing(cx), (None, false));
}

// Pins: g0-session#16
#[gpui::test]
fn answering_an_ask_sends_its_answer(cx: &mut TestAppContext) {
    let payload = json!({ "kind": "permission", "state": "open", "options": [], "answer": null });
    let (pane, client, cx) = opened(
        vec![user(1, "go"), row(2, "ask", Some("ask:a1"), payload)],
        cx,
    );
    client.queue_answer(Ok(json!({ "ok": true })));
    let answer = json!({ "optionId": "allow" });
    act(
        &pane,
        SessionAction::Answer {
            ask_id: "a1".into(),
            answer: answer.clone(),
        },
        cx,
    );
    assert_eq!(
        calls_after(&client, 1),
        [(
            "send/answer".to_string(),
            json!({ "session": "s1", "ask": "a1", "answer": answer })
        )]
    );
}

// Pins: g0-session#17
#[gpui::test]
fn stop_stops_the_task(cx: &mut TestAppContext) {
    let (pane, client, cx) = opened(vec![user(1, "go")], cx);
    client.queue_answer(Ok(json!({ "ok": true })));
    act(
        &pane,
        SessionAction::StopTask {
            task: "task-1".into(),
        },
        cx,
    );
    assert_eq!(
        calls_after(&client, 1),
        [(
            "send/stopTask".to_string(),
            json!({ "session": "s1", "task": "task-1" })
        )]
    );
}

// Pins: g0-session#15
#[gpui::test]
fn an_opened_prompt_stays_open_until_closed(cx: &mut TestAppContext) {
    let (pane, _client, cx) = opened(vec![user(1, "go")], cx);
    act(
        &pane,
        SessionAction::Toggle {
            key: "seq:1".into(),
        },
        cx,
    );
    assert!(cx.update(|_, cx| pane.read(cx).kept["seq:1"].open));
    act(
        &pane,
        SessionAction::Toggle {
            key: "seq:1".into(),
        },
        cx,
    );
    assert!(!cx.update(|_, cx| pane.read(cx).kept["seq:1"].open));
}

// Pins: g0-session#12
#[gpui::test]
fn the_working_line_counts_by_the_backend_clock_only_while_a_turn_runs(cx: &mut TestAppContext) {
    let (pane, client, cx) = opened(vec![user(1, "go")], cx);
    assert!(client.ticking());
    cx.update(|_, cx| client.tick(42_000, cx));
    assert_eq!(cx.update(|_, cx| pane.read(cx).now), Some(42_000));
    live(
        &client,
        row(
            2,
            "stats",
            None,
            json!({ "runId": "r1", "status": "completed", "toolCalls": 0 }),
        ),
        cx,
    );
    live(
        &client,
        row(3, "turn", None, json!({ "state": "finished" })),
        cx,
    );
    assert!(!client.ticking(), "nothing ticks once the turn is over");
}

// Pins: g0-session#12
#[gpui::test]
fn a_run_whose_start_is_not_loaded_counts_from_when_it_was_first_seen(cx: &mut TestAppContext) {
    let (pane, client, cx) = opened(vec![user(1, "go")], cx);
    let since = cx.update(|_, cx| pane.read(cx).live_since.clone());
    let (run, at) = since.expect("the page's active run is going");
    assert_eq!(run, "r1");
    live(&client, user(2, "more"), cx);
    assert_eq!(
        cx.update(|_, cx| pane.read(cx).live_since.clone()),
        Some(("r1".to_string(), at)),
        "it doesn't restart on each refresh"
    );
}

// Pins: g0-session#29
#[gpui::test]
fn a_backend_restart_mid_turn_does_not_leave_working_on(cx: &mut TestAppContext) {
    let (pane, client, cx) = opened(vec![user(1, "go")], cx);
    assert!(client.ticking());
    client.queue_answer(Ok(page(vec![user(1, "go")], false, None)));
    jump(&client, 1, cx);
    assert!(!client.ticking(), "the new page says nothing runs");
    assert!(
        !cx.update(|_, cx| pane.read(cx).entries(cx))
            .contains(&Entry::Working)
    );
}

// Pins: g0-session#1
#[gpui::test]
fn a_failed_first_page_keeps_live_rows_waiting_until_try_again_loads_it(cx: &mut TestAppContext) {
    let (pane, client, cx) = open(cx);
    show(&pane, "s1", cx);
    client.queue_answer(Err(
        crate::features::session::client::session_client::CallError::Failed("boom".into()),
    ));
    jump(&client, 1, cx);
    live(&client, user(2, "later"), cx);
    assert!(
        cx.update(|_, cx| pane.read(cx).view.items.is_empty()),
        "nothing shows without its history"
    );
    client.queue_answer(Ok(page(vec![user(1, "first")], false, None)));
    act(&pane, SessionAction::RetryPage, cx);
    assert_eq!(
        client
            .calls()
            .last()
            .map(|(call, args)| (call.clone(), args["before"].clone())),
        Some(("rows/page".to_string(), json!(2)))
    );
    live(&client, user(3, "last"), cx);
    let texts: Vec<String> = cx.update(|_, cx| {
        pane.read(cx)
            .view
            .items
            .iter()
            .map(|item| item.key.clone())
            .collect()
    });
    assert_eq!(texts, ["seq:1", "seq:2", "seq:3"]);
}

// Pins: g0-session#16
#[gpui::test]
fn a_questions_form_sends_the_choices_picked(cx: &mut TestAppContext) {
    let schema = json!({ "type": "object", "properties": {
        "zone": { "type": "string", "enum": ["east", "west"] },
        "tags": { "type": "array", "items": { "enum": ["a", "b"] } },
        "note": { "type": "string" },
    } });
    let ask = row(
        2,
        "ask",
        Some("ask:a1"),
        json!({ "kind": "question", "state": "open", "schema": schema }),
    );
    let (pane, client, cx) = opened(vec![user(1, "go"), ask], cx);
    client.queue_answer(Ok(json!({ "ok": true })));
    let state = form_of(&pane, "a1", cx);
    cx.update(|window, cx| {
        state.update(cx, |state, cx| {
            state.activate_choice("zone", "east", cx).unwrap();
            state.activate_choice("zone", "west", cx).unwrap();
            state.go_next(window, cx);
            state.choose("tags", "a", window, cx).unwrap();
            state.choose("tags", "b", window, cx).unwrap();
            state.choose("tags", "a", window, cx).unwrap();
            state.go_next(window, cx);
            state.skip_current(window, cx);
        })
    });
    cx.run_until_parked();
    assert_eq!(
        calls_after(&client, 1),
        [(
            "send/answer".to_string(),
            json!({ "session": "s1", "ask": "a1", "answer": { "action": "accept", "content": { "zone": "west", "tags": ["b"] } } })
        )]
    );
}

#[gpui::test]
fn a_check_box_in_a_form_answers_as_a_boolean(cx: &mut TestAppContext) {
    let schema = json!({ "type": "object", "properties": {
        "agree": { "type": "boolean" },
        "keep": { "type": "boolean" },
    } });
    let ask = row(
        2,
        "ask",
        Some("ask:a1"),
        json!({ "kind": "question", "state": "open", "schema": schema }),
    );
    let (pane, client, cx) = opened(vec![user(1, "go"), ask], cx);
    client.queue_answer(Ok(json!({ "ok": true })));
    let state = form_of(&pane, "a1", cx);
    cx.update(|window, cx| {
        state.update(cx, |state, cx| {
            state.choose("agree", "yes", window, cx).unwrap();
            state.go_next(window, cx);
            state.skip_current(window, cx);
        })
    });
    cx.run_until_parked();
    assert_eq!(
        calls_after(&client, 1),
        [(
            "send/answer".to_string(),
            json!({ "session": "s1", "ask": "a1", "answer": { "action": "accept", "content": { "agree": true, "keep": false } } })
        )]
    );
}

// An open ask whose answer arrives shrinks shut; one already answered when drawn is drawn shut.
// Pins: g0-session#16, g0-session#34
#[gpui::test]
fn an_ask_answered_while_shown_shrinks_and_one_drawn_answered_is_still(cx: &mut TestAppContext) {
    let ask = |seq: i64, item: &str, state: &str| {
        let payload =
            json!({ "kind": "permission", "state": state, "options": [], "answer": null });
        row(seq, "ask", Some(item), payload)
    };
    let (pane, client, cx) = opened(
        vec![
            user(1, "go"),
            ask(2, "ask:a1", "open"),
            ask(3, "ask:a2", "answered"),
        ],
        cx,
    );
    let is_open = |at: usize, cx: &mut VisualTestContext| {
        let key = cx.update(|_, cx| pane.read(cx).view.items[at].key.clone());
        let row = expand_row(&pane, &key, cx);
        cx.update(|_, cx| row.read(cx).is_open())
    };
    assert!(is_open(1, cx), "an open ask is drawn open");
    assert!(!is_open(2, cx), "drawn answered: shut");
    live(&client, ask(4, "ask:a1", "answered"), cx);
    assert!(!is_open(1, cx), "the answered one shrinks shut");
    // Opened again by hand, it stays open as more rows come.
    let key = cx.update(|_, cx| pane.read(cx).view.items[1].key.clone());
    click(&pane, &key, cx);
    live(&client, user(5, "next"), cx);
    assert!(is_open(1, cx), "a settled ask opened by hand stays open");
    client.queue_answer(Ok(json!({ "ok": true })));
    let calls = client.calls().len();
    let answer = json!({ "optionId": "allow" });
    act(
        &pane,
        SessionAction::Answer {
            ask_id: "a1".into(),
            answer,
        },
        cx,
    );
    assert_eq!(
        client.calls().len(),
        calls,
        "an answered ask answers nothing more"
    );
}

// The socket dropped while a question was open, and it was answered meanwhile: the page loaded after the reconnect
// says so, and the card shuts as it would have live.
// Pins: g0-session#16, g0-session#29
#[gpui::test]
fn an_ask_answered_while_disconnected_shuts_once_the_page_reloads(cx: &mut TestAppContext) {
    let ask = |seq: i64, state: &str| {
        let payload =
            json!({ "kind": "permission", "state": state, "options": [], "answer": null });
        row(seq, "ask", Some("ask:a1"), payload)
    };
    let (pane, client, cx) = opened(vec![user(1, "go"), ask(2, "open")], cx);
    let key = cx.update(|_, cx| pane.read(cx).view.items[1].key.clone());
    let is_open = |cx: &mut VisualTestContext| {
        let row = expand_row(&pane, &key, cx);
        cx.update(|_, cx| row.read(cx).is_open())
    };
    assert!(is_open(cx));
    client.queue_answer(Ok(page(
        vec![user(1, "go"), ask(3, "answered")],
        false,
        None,
    )));
    jump(&client, 3, cx);
    assert!(!is_open(cx), "the reloaded page's answer shuts it");
}

// The answer arrives as the ask changing in place, which redraws only its row; the draft still has to let go.
#[gpui::test]
fn answering_an_approval_live_lets_the_composer_go(cx: &mut TestAppContext) {
    let ask = |seq: i64, state: &str| {
        let payload =
            json!({ "kind": "permission", "state": state, "options": [], "answer": null });
        row(seq, "ask", Some("ask:a1"), payload)
    };
    let (pane, client, cx) = opened(vec![user(1, "go"), ask(2, "open")], cx);
    let locked =
        |cx: &mut VisualTestContext| cx.update(|_, cx| pane.read(cx).composer.read(cx).locked());
    assert_eq!(locked(cx), Some(Lock::Approval));
    live(&client, ask(3, "answered"), cx);
    assert_eq!(locked(cx), None);
}

// An opened call's detail (up to 1 MiB of output and as much diff) is held once, however often its row draws: the
// row's title and body share the pane's copy.
// Pins: g0-session#14
#[gpui::test]
fn an_open_tool_calls_detail_is_held_once_however_often_it_draws(cx: &mut TestAppContext) {
    let (pane, client, cx) = opened(vec![user(1, "go"), tool(2, "started")], cx);
    client.queue_answer(Ok(detail("+fn main() {}")));
    click(&pane, "tool:t1", cx);
    for _ in 0..3 {
        cx.update(|window, cx| {
            pane.update(cx, |pane, cx| pane.refresh(Change::Updated(1), cx));
            window.refresh();
        });
        cx.run_until_parked();
    }
    let held = cx.update(|_, cx| {
        let (_, detail) = pane.read(cx).kept["tool:t1"].detail.clone().unwrap();
        Rc::strong_count(&detail) - 1
    });
    assert!(
        held <= 3,
        "the pane's copy and the row's title and body: {held}"
    );
}
