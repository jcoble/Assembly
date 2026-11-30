//! `CappedScrollBox` caps a tall chat section (open fold work, live activity steps, expanded tool detail, or a long
//! thinking trace) to a maximum height with a real GPUIKit vertical scrollbar and Antigravity-style scroll handoff:
//!
//! - While content fits within `max_height`, the box shrinks to its content height and never captures wheel events.
//! - While content overflows, scrolling with the mouse wheel or trackpad moves only this box while leaving the outer
//!   chat `MessageScroller` pinned; once the inner box reaches its top or bottom edge, wheel events bubble cleanly to
//!   the outer chat timeline so scrolling continues seamlessly.
//! - Uses `ScrollbarMode::Always` so the vertical scrollbar is immediately visible whenever content overflows and
//!   disappears automatically with zero idle animation frames when content fits.

use gpui_kit::component::InteractiveElementExt as _;
use gpui_kit::component::scroll::{Scrollbar, ScrollbarMode};
use gpui_kit::component::v_flex;
use gpui_kit::*;

#[derive(IntoElement)]
pub struct CappedScrollBox {
    id: SharedString,
    max_height: Pixels,
    content_gap: Pixels,
    children: Vec<AnyElement>,
}

impl CappedScrollBox {
    pub fn new(id: impl Into<SharedString>, max_height: Pixels) -> Self {
        Self {
            id: id.into(),
            max_height,
            content_gap: px(0.),
            children: Vec::new(),
        }
    }

    pub fn gap(mut self, gap: Pixels) -> Self {
        self.content_gap = gap;
        self
    }
}

impl ParentElement for CappedScrollBox {
    fn extend(&mut self, elements: impl IntoIterator<Item = AnyElement>) {
        self.children.extend(elements);
    }
}

impl RenderOnce for CappedScrollBox {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let base_id: ElementId = self.id.into();
        let handle = window
            .use_keyed_state((base_id.clone(), "handle"), cx, |_, _| ScrollHandle::new())
            .read(cx)
            .clone();
        let scroll_id: ElementId = (base_id.clone(), "viewport").into();
        let scrollbar_id: ElementId = (base_id, "scrollbar").into();

        let body = div()
            .relative()
            .w_full()
            .max_h(self.max_height)
            .flex()
            .flex_col()
            .overflow_hidden()
            .child(
                div()
                    .id(scroll_id)
                    .w_full()
                    .flex_1()
                    .min_h_0()
                    .max_h(self.max_height)
                    .overflow_y_scroll()
                    .lock_scroll_axis()
                    .track_scroll(&handle)
                    .child(
                        v_flex()
                            .w_full()
                            .flex_none()
                            .gap(self.content_gap)
                            // Keep a clean gutter on the right so the scrollbar never covers diff counts or chevrons.
                            .pr(px(12.))
                            .children(self.children),
                    ),
            )
            .child(
                div().absolute().inset_0().child(
                    Scrollbar::vertical(&handle)
                        .id(scrollbar_id)
                        .mode(ScrollbarMode::Always)
                        .viewport_from_layout(),
                ),
            );

        ScrollCapture {
            handle,
            child: body.into_any_element(),
        }
    }
}

/// Intercepts vertical `ScrollEvent`s during `DispatchPhase::Capture` (after painting children so innermost nested
/// scroll boxes act first, and before the outer `MessageScroller`'s `ScrollBounce` capture listener consumes them).
/// Stops propagation only while this box can still scroll in the event's direction; at either edge the event passes
/// through cleanly to the enclosing scroll container.
struct ScrollCapture {
    handle: ScrollHandle,
    child: AnyElement,
}

impl IntoElement for ScrollCapture {
    type Element = Self;
    fn into_element(self) -> Self {
        self
    }
}

impl Element for ScrollCapture {
    type RequestLayoutState = ();
    type PrepaintState = Hitbox;

    fn id(&self) -> Option<ElementId> {
        None
    }

    fn source_location(&self) -> Option<&'static std::panic::Location<'static>> {
        None
    }

    fn request_layout(
        &mut self,
        _: Option<&GlobalElementId>,
        _: Option<&InspectorElementId>,
        window: &mut Window,
        cx: &mut App,
    ) -> (LayoutId, ()) {
        (self.child.request_layout(window, cx), ())
    }

    fn prepaint(
        &mut self,
        _: Option<&GlobalElementId>,
        _: Option<&InspectorElementId>,
        bounds: Bounds<Pixels>,
        _: &mut (),
        window: &mut Window,
        cx: &mut App,
    ) -> Hitbox {
        let hitbox = window.insert_hitbox(bounds, HitboxBehavior::Normal);
        self.child.prepaint(window, cx);
        hitbox
    }

    fn paint(
        &mut self,
        _: Option<&GlobalElementId>,
        _: Option<&InspectorElementId>,
        _: Bounds<Pixels>,
        _: &mut (),
        hitbox: &mut Hitbox,
        window: &mut Window,
        cx: &mut App,
    ) {
        // Paint children first so nested inner `ScrollCapture`s register their capture listeners before ours,
        // letting them consume wheel events first and hand off outward at their edges.
        self.child.paint(window, cx);
        let hitbox_id = hitbox.id;
        let handle = self.handle.clone();
        let view = window.current_view();
        window.on_mouse_event(move |event: &ScrollEvent, phase, window, cx| {
            if phase != DispatchPhase::Capture || !hitbox_id.should_handle_scroll(window) {
                return;
            }
            let max = handle.max_offset().y;
            if max <= px(0.) {
                return;
            }
            let delta = event.delta.pixel_delta(window.line_height());
            if delta.y == px(0.) || delta.x.abs() > delta.y.abs() {
                return;
            }
            let before = handle.offset();
            let after_y = (before.y + delta.y).clamp(-max, px(0.));
            if after_y != before.y {
                handle.set_offset(point(before.x, after_y));
                cx.notify(view);
                cx.stop_propagation();
            }
        });
    }
}

#[cfg(test)]
mod tests {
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
    fn inner_box_scrolls_independently_then_hands_off_to_outer_chat_at_bottom(
        cx: &mut TestAppContext,
    ) {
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
}
