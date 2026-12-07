//! `SessionView`'s edge cases: a row it couldn't read, empty fields, and the newest seq it has applied.

use serde_json::json;

use super::change::Change;
use super::item::ItemKind;
use super::session_view::SessionView;
use super::test_rows::{all, keys, live, newest_form, row};
use crate::features::session::rows::row::Row;

#[test]
fn a_pending_prompt_has_no_run_and_its_own_user_row_replaces_it_once() {
    let mut view = SessionView::default();
    view.pending_prompt("c", "hello", "sending", 1);
    view.pending_prompt("c", "hello", "queued", 1);
    assert_eq!(view.items.len(), 1);
    assert_eq!(view.items[0].run_id, None);
    assert_eq!(view.active_run(None), None);
    let own: Row = serde_json::from_value(json!({"sessionId":"s","seq":5,"runId":"real",
        "itemId":"u","kind":"user","createdAt":2,"payload":{"text":"hello","clientId":"c","acknowledgment":{"kind":"prompt_inserted","providerMessageId":"provider-real"}}}))
    .unwrap();
    view.apply(&own);
    view.apply(&own);
    view.pending_prompt("c", "hello", "queued", 1);
    assert_eq!(view.items.len(), 1);
    assert_eq!(view.items[0].run_id.as_deref(), Some("real"));
    assert!(view.pending.is_empty());
}

#[test]
fn a_reopen_page_reconciles_pending_by_client_not_text() {
    let mut view = SessionView::default();
    view.pending_prompt("ours", "same text", "queued", 1);
    let mut user: Row = serde_json::from_value(json!({"sessionId":"s","seq":5,"runId":"real",
        "itemId":"u","kind":"user","createdAt":2,"payload":{"text":"same text","clientId":"other","acknowledgment":{"kind":"steer_injected","providerMessageId":null}}})).unwrap();
    view.prepend_page(vec![user.clone()], false);
    assert_eq!(view.items.len(), 2);
    user.seq = 6;
    user.item_id = Some("u2".into());
    user.payload["clientId"] = json!("ours");
    view.prepend_page(vec![user], false);
    assert_eq!(view.items.len(), 2);
    assert!(view.pending.is_empty());
}

// Pins: g0-session#3
#[test]
fn a_readable_row_after_an_unreadable_one_draws_the_item_in_its_place() {
    let mut view = live(
        SessionView::default(),
        &[row(1, "r", Some("t"), "tool", json!({ "name": 3 }))],
    );
    let good = row(
        2,
        "r",
        Some("t"),
        "tool",
        json!({ "name": "Bash", "state": "completed", "hasDetail": false }),
    );
    assert_eq!(view.apply(&good), Change::Updated(0));
    assert_eq!(keys(&view), ["tool:t"]);
    assert!(matches!(&view.items[0].kind, ItemKind::Tool { tool, .. } if tool.name == "Bash"));
}

#[test]
fn an_empty_reason_adds_no_note() {
    let view = live(
        SessionView::default(),
        &[row(
            1,
            "r",
            None,
            "turn",
            json!({ "state": "started", "reason": "" }),
        )],
    );
    assert!(view.items.is_empty());
}

// Pins: g0-session#1
#[test]
fn the_newest_seq_is_the_highest_applied_live_or_paged() {
    let all = all();
    let mut view = SessionView::default();
    view.prepend_page(
        newest_form(
            &all.iter()
                .filter(|r| r.seq <= 15)
                .cloned()
                .collect::<Vec<_>>(),
        ),
        false,
    );
    assert_eq!(view.newest, 15);
    let view = live(
        view,
        &all.iter()
            .filter(|r| r.seq > 15)
            .cloned()
            .collect::<Vec<_>>(),
    );
    assert_eq!(view.newest, all.iter().map(|r| r.seq).max().unwrap());
}

#[test]
fn auth_refusal_row_keeps_one_prompt_with_the_recovered_engine_hold() {
    let own: Row = serde_json::from_value(json!({"sessionId":"s","seq":6,"runId":"real",
        "itemId":null,"kind":"user","createdAt":2,
        "payload":{"text":"exact body","clientId":"c","authBlocker":{"messageId":"prompt/s/c"}}}))
    .unwrap();
    for reopened in [false, true] {
        let mut view = SessionView::default();
        if !reopened {
            view.pending_prompt("c", "exact body", "sending", 1);
        }
        view.prepend_page(vec![own.clone()], false);
        view.pending_prompt("c", "exact body", "queued: auth_required", 3);
        assert_eq!(view.items.len(), 1);
        assert_eq!(view.items[0].key, "seq:6");
        assert_eq!(view.items[0].run_id.as_deref(), Some("real"));
        assert_eq!(view.pending["seq:6"], "queued: auth_required");
        assert_eq!(view.pending_client("seq:6"), Some("c"));
        assert!(!view.user_clients.contains("c"));
        view.retain_pending(&Default::default());
        assert!(view.pending.is_empty());
        assert_eq!(
            view.items.len(),
            1,
            "delivery removes only the status, never the transcript row"
        );
    }
}

#[test]
fn only_positive_own_provider_evidence_suppresses_pending_recovery() {
    let cases = [
        (json!(null), false),
        (
            json!({"kind":"prompt_inserted","providerMessageId":""}),
            false,
        ),
        (
            json!({"kind":"prompt_inserted","providerMessageId":"  "}),
            false,
        ),
        (
            json!({"kind":"prompt_inserted","providerMessageId":null}),
            false,
        ),
        (
            json!({"kind":"steer_injected","providerMessageId":"invented"}),
            false,
        ),
        (json!({"kind":"steer_injected"}), true),
        (json!({"kind":"unknown","providerMessageId":"p"}), false),
        (
            json!({"kind":"prompt_inserted","providerMessageId":"provider-real"}),
            true,
        ),
        (
            json!({"kind":"steer_injected","providerMessageId":null}),
            true,
        ),
    ];
    for (ack, positive) in cases {
        for foreign in [false, true] {
            let own: Row = serde_json::from_value(json!({"sessionId":"s","seq":6,"runId":"real",
                "itemId":null,"kind":"user","createdAt":2,"payload":{"text":"body","clientId":"c",
                "from":foreign.then_some("peer"),"acknowledgment":ack}}))
            .unwrap();
            let mut view = SessionView::default();
            view.pending_prompt("c", "body", "sending", 1);
            view.apply(&own);
            view.pending_prompt("c", "body", "queued: auth_required", 3);
            assert_eq!(view.user_clients.contains("c"), positive && !foreign);
            assert_eq!(view.pending.is_empty(), positive && !foreign);
            assert_eq!(view.items.len(), if foreign { 2 } else { 1 });
        }
    }
}

#[test]
fn reused_v1_message_and_thought_ids_across_distinct_runs_stay_chronological() {
    let mut view = SessionView::default();
    let rows = vec![
        row(
            1,
            "r1",
            Some("u1"),
            "user",
            json!({ "text": "Turn 1 prompt" }),
        ),
        row(
            2,
            "r1",
            Some("v1:thought:1"),
            "thinking",
            json!({ "text": "Think 1", "done": true }),
        ),
        row(
            3,
            "r1",
            Some("v1:msg:1"),
            "delta",
            json!({ "blocks": [{ "kind": "paragraph", "parts": [{ "kind": "text", "value": "Reply " }] }] }),
        ),
        row(
            4,
            "r1",
            Some("v1:msg:1"),
            "message",
            json!({ "blocks": [{ "kind": "paragraph", "parts": [{ "kind": "text", "value": "Reply 1" }] }] }),
        ),
        row(
            5,
            "r2",
            Some("u2"),
            "user",
            json!({ "text": "Turn 2 prompt" }),
        ),
        row(
            6,
            "r2",
            Some("v1:thought:1"),
            "thinking",
            json!({ "text": "Think 2", "done": true }),
        ),
        row(
            7,
            "r2",
            Some("v1:msg:1"),
            "message",
            json!({ "blocks": [{ "kind": "paragraph", "parts": [{ "kind": "text", "value": "Reply 2" }] }] }),
        ),
        row(
            8,
            "r3",
            Some("u3"),
            "user",
            json!({ "text": "Turn 3 prompt" }),
        ),
        row(
            9,
            "r3",
            Some("v1:msg:1"),
            "message",
            json!({ "blocks": [{ "kind": "paragraph", "parts": [{ "kind": "text", "value": "DONE" }] }] }),
        ),
    ];
    for r in &rows {
        view.apply(r);
    }
    let labels: Vec<String> = view
        .items
        .iter()
        .map(|item| match &item.kind {
            ItemKind::User { text, .. } => format!("U:{text}"),
            ItemKind::Thinking { text, .. } => format!("T:{text}"),
            ItemKind::Message { blocks, .. } => {
                let text = blocks
                    .iter()
                    .filter_map(|b| match b {
                        crate::core::ui::markdown::payload::Block::Paragraph { parts } => {
                            parts.iter().find_map(|p| match p {
                                crate::core::ui::markdown::payload::Inline::Text { value } => {
                                    Some(value.as_str())
                                }
                                _ => None,
                            })
                        }
                        _ => None,
                    })
                    .collect::<Vec<_>>()
                    .join("");
                format!("M:{text}")
            }
            _ => "other".to_string(),
        })
        .collect();
    assert_eq!(
        labels,
        vec![
            "U:Turn 1 prompt",
            "T:Think 1",
            "M:Reply 1",
            "U:Turn 2 prompt",
            "T:Think 2",
            "M:Reply 2",
            "U:Turn 3 prompt",
            "M:DONE",
        ]
    );
}
