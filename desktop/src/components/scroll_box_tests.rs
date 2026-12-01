//! Tests for `CappedScrollBox` independent scrolling, shrink-to-fit sizing, and edge handoff to outer scrollers.

use super::CappedScrollBox;
use gpui::{TestAppContext, VisualTestContext};
use gpui_kit::component::message_scroller::{MessageScroller, MessageScrollerState};
use gpui_kit::component::v_flex;
use gpui_kit::{
    AppContext as _, Context, Entity, InteractiveElement as _, IntoElement, ParentElement as _,
    Pixels, Render, ScrollDelta, ScrollEvent, Styled as _, Window, div, point, px, size,
};

struct NestedScrollerHost {
    scroller: Entity<MessageScrollerState>,
    inner_rows: usize,
}

impl Render for NestedScrollerHost {
    fn render(&mut self, _window: &mut Window, _cx: &mut Context<Self>) -> impl IntoElement {
        let inner_rows = self.inner_rows;
        div().w(px(400.)).h(px(300.)).child(
            MessageScroller::new("outer-chat", self.scroller.clone(), move |ix, _, _| {
                if ix == 0 {
                    v_flex()
                        .w_full()
                        .child(div().h(px(24.)).child("Fold header"))
                        .child(CappedScrollBox::new("fold-inner", px(120.)).children(
                            (0..inner_rows).map(|row| {
                                div()
                                    .w_full()
                                    .h(px(30.))
                                    .debug_selector(move || format!("inner-row-{row}"))
                                    .child(format!("Step {row}"))
                            }),
                        ))
                        .into_any_element()
                } else {
                    div()
                        .w_full()
                        .h(px(80.))
                        .debug_selector(move || format!("outer-row-{ix}"))
                        .child(format!("Message {ix}"))
                        .into_any_element()
                }
            })
            .size_full(),
        )
    }
}

fn draw(cx: &mut VisualTestContext) {
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));
}

fn wheel(cx: &mut VisualTestContext, x: f32, y: f32, dy: f32) {
    cx.simulate_event(ScrollEvent {
        position: point(px(x), px(y)),
        delta: ScrollDelta::Pixels(point(px(0.), px(dy))),
        ..Default::default()
    });
    draw(cx);
}

#[gpui::test]
fn inner_box_scrolls_independently_then_hands_off_to_outer_chat_at_bottom(cx: &mut TestAppContext) {
    cx.update(gpui_kit::init);
    let (host, cx) = cx.add_window_view(|_, cx| {
        let scroller = cx.new(|cx| {
            let mut state = MessageScrollerState::new(10, cx);
            state.scroll_to_item(0, cx);
            state
        });
        NestedScrollerHost {
            scroller,
            inner_rows: 10, // 300px inside a 120px capped box -> 180px overflow
        }
    });
    cx.update(|window, _| window.resize(size(px(400.), px(300.))));
    draw(cx);

    let outer_before = cx.debug_bounds("outer-row-1").unwrap().origin.y;
    let inner0_before = cx.debug_bounds("inner-row-0").unwrap().origin.y;
    let inner_box_y: f32 = inner0_before.as_f32() + 20.;

    // Scrolling down inside the overflowing inner box moves inner rows while keeping outer chat pinned.
    wheel(cx, 100., inner_box_y, -60.);
    let inner0_after_one = cx.debug_bounds("inner-row-0").unwrap().origin.y;
    let outer_after_one = cx.debug_bounds("outer-row-1").unwrap().origin.y;
    assert!(
        inner0_after_one < inner0_before,
        "inner row must scroll up: before={inner0_before:?}, after={inner0_after_one:?}"
    );
    assert_eq!(
        outer_after_one, outer_before,
        "outer chat must stay pinned while inner box scrolls"
    );

    // Scroll past the bottom of the inner box (180px total overflow), then once more to hand off to outer chat.
    wheel(cx, 100., inner_box_y, -200.);
    let outer_at_edge = cx.debug_bounds("outer-row-1").unwrap().origin.y;
    wheel(cx, 100., inner_box_y, -60.);
    let outer_after_handoff = cx.debug_bounds("outer-row-1").unwrap().origin.y;
    assert!(
        outer_after_handoff < outer_at_edge,
        "outer chat must resume scrolling once inner box reaches bottom: edge={outer_at_edge:?}, after={outer_after_handoff:?}"
    );

    // Keep `host` live until assertions finish.
    let _ = host;
}

#[gpui::test]
fn short_content_shrinks_to_fit_without_capturing_chat_scroll(cx: &mut TestAppContext) {
    cx.update(gpui_kit::init);
    let (host, cx) = cx.add_window_view(|_, cx| {
        let scroller = cx.new(|cx| {
            let mut state = MessageScrollerState::new(10, cx);
            state.scroll_to_item(0, cx);
            state
        });
        NestedScrollerHost {
            scroller,
            inner_rows: 2, // 60px <= 120px cap -> shrinks to 60px, no inner overflow
        }
    });
    cx.update(|window, _| window.resize(size(px(400.), px(300.))));
    draw(cx);

    let inner0 = cx.debug_bounds("inner-row-0").unwrap();
    let outer1 = cx.debug_bounds("outer-row-1").unwrap();
    // Should sit close below the 2 rows (~60px) rather than leaving 120px of dead space.
    assert!(
        outer1.origin.y - inner0.origin.y < Pixels::from(115.),
        "short inner box should shrink to content height: gap={:?}",
        outer1.origin.y - inner0.origin.y
    );

    // Scrolling over the non-overflowing inner box scrolls outer chat immediately.
    wheel(cx, 100., inner0.origin.y.as_f32() + 10., -50.);
    let outer1_after = cx.debug_bounds("outer-row-1").unwrap().origin.y;
    assert!(outer1_after < outer1.origin.y);

    let _ = host;
}
