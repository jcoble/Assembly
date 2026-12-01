//! `CappedScrollBox` is a shared reusable scroll container that caps tall vertical content (thinking traces, expanded
//! tool details, live activity steps, open turn folds, or composer answer panels) to a maximum height with a GPUIKit
//! vertical scrollbar and edge scroll handoff:
//!
//! - While content fits within `max_height`, the box shrinks to its content height and never captures wheel events.
//! - While content overflows, scrolling with the mouse wheel or trackpad moves only this box while leaving any outer
//!   scroll container (such as Chat's `MessageScroller`) pinned; once the inner box reaches its top or bottom edge,
//!   wheel events bubble cleanly outward so scrolling continues seamlessly.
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
    /// Creates a scroll box capped at `max_height` pixels, keyed by `id` for its persistent `ScrollHandle`.
    pub fn new(id: impl Into<SharedString>, max_height: Pixels) -> Self {
        Self {
            id: id.into(),
            max_height,
            content_gap: px(0.),
            children: Vec::new(),
        }
    }

    /// Sets the vertical gap between stacked child elements inside the scrollable viewport.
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
/// scroll boxes act first, and before an outer `MessageScroller`'s `ScrollBounce` capture listener consumes them).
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
#[path = "scroll_box_tests.rs"]
mod tests;
