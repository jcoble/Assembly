//! The activity card's steps and footer.

use serde_json::json;

use super::activity::{Step, footer, steps};
use super::item::{Item, ItemKind};

fn item(key: &str, at: i64, kind: ItemKind) -> Item {
    Item {
        key: key.into(),
        run_id: Some("r1".into()),
        kind,
        at,
    }
}

fn tool(key: &str, at: i64, state: &str) -> Item {
    let tool = json!({ "name": "Bash", "state": state, "hasDetail": false });
    item(
        key,
        at,
        ItemKind::Tool {
            item_id: key.into(),
            tool: serde_json::from_value(tool).unwrap(),
        },
    )
}

// Pins: g0-session#12
#[test]
fn each_step_runs_from_the_item_before_it_and_the_running_one_to_now() {
    let thought = item(
        "th",
        1_500,
        ItemKind::Thinking {
            text: "hm".into(),
            done: true,
        },
    );
    let other_run = Item {
        run_id: Some("r0".into()),
        ..tool("old", 9_000, "completed")
    };
    let items = vec![
        tool("t1", 1_200, "completed"),
        thought,
        other_run,
        tool("t2", 4_000, "failed"),
        tool("t3", 4_100, "started"),
    ];
    assert_eq!(
        steps(&items, "r1", 1_000, 6_000),
        [
            Step {
                at: 0,
                took_ms: 200
            },
            Step {
                at: 3,
                took_ms: 2_500
            },
            Step {
                at: 4,
                took_ms: 2_000
            },
        ]
    );
}

// Pins: g0-session#12
#[test]
fn the_footer_counts_the_steps_and_the_turns_time() {
    assert_eq!(footer(0, None, 3_400), "Working for 3s");
    assert_eq!(footer(1, None, 41_000), "Working for 41s · 1 step");
    assert_eq!(footer(3, None, 125_000), "Working for 2m 5s · 3 steps");
    assert_eq!(footer(2, None, 3_725_000), "Working for 1h 2m 5s · 2 steps");
}

// Pins: g0-session#12
#[test]
fn with_a_plan_the_footer_says_which_step_of_it_the_turn_is_on() {
    assert_eq!(
        footer(3, Some((3, 5)), 161_000),
        "Working for 2m 41s · Step 3 of 5"
    );
    assert_eq!(
        footer(0, Some((1, 4)), 3_400),
        "Working for 3s · Step 1 of 4"
    );
}

// Pins: g0-session#12
#[test]
fn a_running_step_counts_from_its_own_start_when_one_beside_it_finished_first() {
    let items = vec![tool("a", 3_000, "completed"), tool("b", 1_500, "started")];
    assert_eq!(steps(&items, "r1", 1_000, 5_000)[1].took_ms, 3_500);
}

#[test]
fn cancelled_step_duration_stops_at_its_observed_row_while_the_next_step_keeps_running() {
    let items = vec![
        tool("cancelled", 4000, "cancelled"),
        tool("next", 4500, "started"),
    ];
    let earlier = steps(&items, "r1", 1000, 6000);
    let later = steps(&items, "r1", 1000, 9000);
    assert_eq!(
        earlier[0],
        Step {
            at: 0,
            took_ms: 3000
        }
    );
    assert_eq!(later[0], earlier[0]);
    assert_eq!(earlier[1].took_ms, 2000);
    assert_eq!(later[1].took_ms, 5000);
}
