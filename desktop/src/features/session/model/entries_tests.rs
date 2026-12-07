//! The timeline's rows: fold headings in place of hidden work, the loading and working lines, and a cancelled run's
//! error left out. Ported from session/entries.ts.

use std::collections::{HashMap, HashSet};

use super::entries::Entry;
use super::fold::Fold;
use super::item::{Item, ItemKind};

fn item(key: &str, kind: ItemKind) -> Item {
    Item {
        key: key.into(),
        run_id: Some("r1".into()),
        kind,
        at: 0,
    }
}

fn note(key: &str) -> Item {
    item(key, ItemKind::Note { text: key.into() })
}

fn items() -> Vec<Item> {
    vec![
        item(
            "u",
            ItemKind::User {
                text: "go".into(),
                at: 1,
                from: None,
                from_machine: None,
                sender_label: None,
            },
        ),
        item(
            "th",
            ItemKind::Thinking {
                text: "hm".into(),
                done: true,
            },
        ),
        note("before"),
        item(
            "reply",
            ItemKind::Message {
                blocks: vec![],
                done: true,
                at: 1,
            },
        ),
    ]
}

fn folds(work: &[&str]) -> HashMap<String, Fold> {
    let fold = Fold {
        run_id: "r1".into(),
        work: work.iter().map(|key| key.to_string()).collect(),
        reply: Some("reply".into()),
        summary: "Thought".into(),
        duration_ms: None,
    };
    HashMap::from([("r1".into(), fold)])
}

fn keys(items: &[Item], entries: &[Entry]) -> Vec<String> {
    entries.iter().map(|entry| entry.key(items)).collect()
}

// Pins: g0-session#9
#[test]
fn a_closed_fold_shows_one_heading_where_its_first_hidden_item_was() {
    let items = items();
    let entries = Entry::all(
        &items,
        &folds(&["th", "before"]),
        &HashSet::new(),
        false,
        None,
    );
    assert_eq!(keys(&items, &entries), ["u", "fold:r1", "reply"]);
    assert_eq!(
        entries[1],
        Entry::FoldHeading {
            run_id: "r1".into(),
            first: 1,
            ends_reply: false,
            open_items: Vec::new(),
        }
    );
}

// Pins: g0-session#9
#[test]
fn an_open_fold_keeps_its_heading_and_shows_its_work_under_it() {
    let items = items();
    let open = HashSet::from(["r1".to_string()]);
    let entries = Entry::all(&items, &folds(&["th", "before"]), &open, false, None);
    assert_eq!(keys(&items, &entries), ["u", "fold:r1", "reply"]);
    assert_eq!(
        entries[1],
        Entry::FoldHeading {
            run_id: "r1".into(),
            first: 1,
            ends_reply: false,
            open_items: vec![1, 2],
        }
    );
}

#[test]
fn a_closed_fold_that_hides_the_end_of_a_reply_says_so() {
    let mut items = items();
    items.pop();
    let entries = Entry::all(
        &items,
        &folds(&["th", "before"]),
        &HashSet::new(),
        false,
        None,
    );
    assert_eq!(
        entries[1],
        Entry::FoldHeading {
            run_id: "r1".into(),
            first: 1,
            ends_reply: true,
            open_items: Vec::new(),
        }
    );
}

// Pins: g0-session#2, g0-session#12
#[test]
fn the_loading_line_goes_first_and_the_working_line_sits_ahead_of_live_thoughts_and_tail_reply() {
    let items = items();
    let entries = Entry::all(&items, &HashMap::new(), &HashSet::new(), true, Some("r1"));
    assert_eq!(
        keys(&items, &entries),
        ["line:loading", "u", "before", "line:working", "th", "reply"]
    );
}

// Pins: g0-session#19
#[test]
fn a_cancelled_runs_error_is_left_out_unless_it_ends_a_reply() {
    let cancelled = |key: &str| {
        item(
            key,
            ItemKind::Error {
                message: "cancelled".into(),
                code: Some("cancelled".into()),
            },
        )
    };
    let items = vec![note("a"), cancelled("e1"), note("b"), cancelled("e2")];
    let entries = Entry::all(&items, &HashMap::new(), &HashSet::new(), false, None);
    assert_eq!(keys(&items, &entries), ["a", "b", "e2"]);
}

// Pins: g0-session#12
#[test]
fn a_running_turns_tool_calls_draw_in_its_card_not_as_rows() {
    let tool = |key: &str, run: &str| Item {
        run_id: Some(run.into()),
        ..item(
            key,
            ItemKind::Tool {
                item_id: key.into(),
                tool: serde_json::from_value(
                    serde_json::json!({ "name": "Bash", "state": "started", "hasDetail": false }),
                )
                .unwrap(),
            },
        )
    };
    let mut items = items();
    items.push(tool("old", "r0"));
    items.push(tool("t1", "r1"));
    let entries = Entry::all(&items, &HashMap::new(), &HashSet::new(), false, Some("r1"));
    assert_eq!(
        keys(&items, &entries),
        ["u", "before", "reply", "old", "line:working", "th"]
    );
}

#[test]
fn consecutive_thoughts_in_the_same_run_group_into_one_entry_keyed_by_the_first() {
    let thought = |key: &str, text: &str| {
        item(
            key,
            ItemKind::Thinking {
                text: text.into(),
                done: true,
            },
        )
    };
    let items = vec![
        thought("th1", "first"),
        thought("th2", "second"),
        thought("th3", "third"),
        note("mid"),
        thought("th4", "fourth"),
    ];
    let entries = Entry::all(&items, &HashMap::new(), &HashSet::new(), false, None);
    assert_eq!(
        entries,
        vec![
            Entry::ThoughtGroup(vec![0, 1, 2]),
            Entry::Item(3),
            Entry::Item(4),
        ]
    );
    assert_eq!(keys(&items, &entries), ["th1", "mid", "th4"]);
    assert!(entries[0].contains_item(1));
    assert!(entries[0].contains_item(2));
}

#[test]
fn steering_during_an_active_run_flushes_prior_thinking_and_replies_before_the_steered_user() {
    let user = |key: &str, run: Option<&str>| Item {
        run_id: run.map(str::to_string),
        ..item(
            key,
            ItemKind::User {
                text: key.into(),
                at: 1,
                from: None,
                from_machine: None,
                sender_label: None,
            },
        )
    };
    let thinking = |key: &str| {
        item(
            key,
            ItemKind::Thinking {
                text: key.into(),
                done: false,
            },
        )
    };
    let tool = |key: &str| {
        item(
            key,
            ItemKind::Tool {
                item_id: key.into(),
                tool: serde_json::from_value(
                    serde_json::json!({ "name": "Bash", "state": "completed", "hasDetail": false }),
                )
                .unwrap(),
            },
        )
    };

    let items = vec![
        user("User1", Some("r1")),
        thinking("Thinking1"),
        tool("Tool1"),
        user("SteerUser2", Some("r1")),
        thinking("Thinking2"),
    ];
    let entries = Entry::all(&items, &HashMap::new(), &HashSet::new(), false, Some("r1"));
    assert_eq!(
        keys(&items, &entries),
        [
            "User1",
            "Thinking1",
            "SteerUser2",
            "line:working",
            "Thinking2"
        ]
    );

    // Also verify an optimistic pending steer prompt (run_id: None) and pre-steer tail reply stay chronological.
    let items_with_reply = vec![
        user("User1", Some("r1")),
        thinking("Thinking1"),
        item(
            "Reply1",
            ItemKind::Message {
                blocks: vec![],
                done: true,
                at: 1,
            },
        ),
        user("pending:steer", None),
    ];
    let entries_with_reply = Entry::all(
        &items_with_reply,
        &HashMap::new(),
        &HashSet::new(),
        false,
        Some("r1"),
    );
    assert_eq!(
        keys(&items_with_reply, &entries_with_reply),
        [
            "User1",
            "Thinking1",
            "Reply1",
            "pending:steer",
            "line:working"
        ]
    );
}
