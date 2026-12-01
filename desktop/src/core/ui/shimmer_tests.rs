//! Tests for isolated `Shimmer` redraw containment and UTF-8 highlight boundaries.

use std::cell::Cell;
use std::rc::Rc;
use std::time::Duration;

use gpui::TestAppContext;
use gpui_kit::{Context, Hsla, IntoElement, ParentElement as _, Render, Window, div};

use super::{Shimmer, shimmer_highlights};

struct ParentHost {
    renders: Rc<Cell<u32>>,
}

impl Render for ParentHost {
    fn render(&mut self, _: &mut Window, _: &mut Context<Self>) -> impl IntoElement {
        self.renders.set(self.renders.get() + 1);
        div().child(Shimmer::new("thinking", "Thinking"))
    }
}

/// `Shimmer` ticks inside its own isolated `Entity`, so `gpui-fast`'s retained splice replays its parent
/// without re-rendering the enclosing view on every shimmer tick.
#[gpui::test]
fn shimmer_ticks_do_not_rerender_its_parent_view(cx: &mut TestAppContext) {
    cx.update(gpui_kit::init);
    let renders = Rc::new(Cell::new(0));
    let seen = renders.clone();
    let (_, cx) = cx.add_window_view(move |_, _| ParentHost { renders: seen });
    cx.run_until_parked();
    let before = renders.get();
    for _ in 0..1000 {
        cx.executor().advance_clock(Duration::from_millis(1));
        cx.run_until_parked();
    }
    assert_eq!(
        renders.get() - before,
        0,
        "parent view should not re-render while an isolated Shimmer animates"
    );
}

#[test]
fn shimmer_highlights_stay_on_utf8_boundaries() {
    let text = "Working for 2m 5s · 3 steps";
    let highlights = shimmer_highlights(text, 0.5, Hsla::black(), Hsla::white());
    assert!(!highlights.is_empty());
    for (range, _) in highlights {
        assert!(text.is_char_boundary(range.start));
        assert!(text.is_char_boundary(range.end));
    }
}
