//! Theme-aware loading shimmer built for `gpui-fast`: 20 fps instead of display refresh rate, a single `StyledText`
//! highlight pass (no 12-layer glyph overdraw), and an isolated child `Entity` stored in element state without
//! subscribing its parent view. On every tick `Animation::with_max_fps` notifies only `ShimmerView`, so `gpui-fast`'s
//! retained splice replays the surrounding timeline and visible messages untouched.

use std::f32::consts::PI;
use std::time::Duration;

use gpui_kit::component::ActiveTheme as _;
use gpui_kit::*;

/// Twenty ticks a second keeps the highlight sweep fluid while cutting redraws 6x on 120 Hz displays.
const SHIMMER_FPS: f32 = 20.;
/// One full left-to-right sweep across the label.
const SWEEP: Duration = Duration::from_secs(2);
/// Highlight band half-width as a fraction of the label's length.
const HALF_WIDTH: f32 = 0.28;
/// Minimum lightness gap before the highlight sweeps toward the opposite pole.
const MIN_LIGHTNESS_GAP: f32 = 0.1;

#[derive(IntoElement)]
pub struct Shimmer {
    id: SharedString,
    text: SharedString,
    once: bool,
}

impl Shimmer {
    pub fn new(id: impl Into<SharedString>, text: impl Into<SharedString>) -> Self {
        Self {
            id: id.into(),
            text: text.into(),
            once: false,
        }
    }

    /// Runs a single left-to-right sweep and then stops, instead of repeating.
    pub fn once(mut self, once: bool) -> Self {
        self.once = once;
        self
    }
}

struct ShimmerView {
    id: SharedString,
    text: SharedString,
    base: Hsla,
    highlight: Hsla,
    once: bool,
    #[cfg(test)]
    ticks: Option<std::rc::Rc<std::cell::Cell<u32>>>,
}

impl Render for ShimmerView {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        #[cfg(test)]
        if let Some(ticks) = &self.ticks {
            ticks.set(ticks.get() + 1);
        }
        if cx.reduce_motion() {
            return div()
                .child(StyledText::new(self.text.clone()))
                .into_any_element();
        }
        let animation = if self.once {
            Animation::new(SWEEP).with_max_fps(SHIMMER_FPS)
        } else {
            Animation::new(SWEEP)
                .repeat_synced()
                .with_max_fps(SHIMMER_FPS)
        };
        let text = self.text.clone();
        let base = self.base;
        let highlight = self.highlight;
        div()
            .child(
                div().with_animation(self.id.clone(), animation, move |container, delta| {
                    let highlights = shimmer_highlights(&text, delta, base, highlight);
                    container.child(StyledText::new(text.clone()).with_highlights(highlights))
                }),
            )
            .into_any_element()
    }
}

impl RenderOnce for Shimmer {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        if cx.reduce_motion() {
            return div().child(StyledText::new(self.text)).into_any_element();
        }
        let theme = cx.theme();
        let base = window.text_style().color;
        let highlight = highlight_color(base, theme.background, theme.foreground, theme.is_dark());
        let key: ElementId = SharedString::from(format!("shimmer:{}", self.id)).into();
        let id = self.id;
        let text = self.text;
        let once = self.once;
        // Stored in element state without `observe_keyed_state`, so `ShimmerView`'s ticks never mark the enclosing
        // timeline dirty and GPUI automatically drops the entity the frame after it unmounts.
        let view = window.with_global_id(key, |global_id, window| {
            window.with_element_state(global_id, |state: Option<Entity<ShimmerView>>, _window| {
                let entity = match state {
                    Some(entity) => {
                        let needs_update = {
                            let current = entity.read(cx);
                            current.text != text
                                || current.base != base
                                || current.highlight != highlight
                                || current.once != once
                        };
                        if needs_update {
                            entity.update(cx, |view, _| {
                                view.text = text.clone();
                                view.base = base;
                                view.highlight = highlight;
                                view.once = once;
                            });
                        }
                        entity
                    }
                    None => cx.new(|_| ShimmerView {
                        id: id.clone(),
                        text: text.clone(),
                        base,
                        highlight,
                        once,
                        #[cfg(test)]
                        ticks: None,
                    }),
                };
                (entity.clone(), entity)
            })
        });
        view.into_any_element()
    }
}

/// Computes the highlight target color from the inherited text color and active theme.
fn highlight_color(base: Hsla, background: Hsla, foreground: Hsla, dark: bool) -> Hsla {
    let (target, opposite) = if dark {
        (foreground, background)
    } else {
        (background, foreground)
    };
    let target = if (target.l - base.l).abs() < MIN_LIGHTNESS_GAP {
        opposite
    } else {
        target
    };
    blend_rgba(base, target, if dark { 0.8 } else { 0.7 })
}

/// Linear RGBA blend avoiding hue-interpolation jumps on muted grayscale text.
fn blend_rgba(a: Hsla, b: Hsla, t: f32) -> Hsla {
    let t = t.clamp(0., 1.);
    let a = a.to_rgb();
    let b = b.to_rgb();
    Rgba {
        r: a.r + (b.r - a.r) * t,
        g: a.g + (b.g - a.g) * t,
        b: a.b + (b.b - a.b) * t,
        a: a.a + (b.a - a.a) * t,
    }
    .into()
}

/// Per-character cosine highlight sweep across valid UTF-8 character ranges.
fn shimmer_highlights(
    text: &str,
    phase: f32,
    base: Hsla,
    highlight: Hsla,
) -> Vec<(std::ops::Range<usize>, HighlightStyle)> {
    let total = text.chars().count();
    if total == 0 {
        return Vec::new();
    }
    let center = phase * (1. + 2. * HALF_WIDTH) - HALF_WIDTH;
    let denom = total.max(1) as f32;
    let mut out = Vec::new();
    for (index, (start, ch)) in text.char_indices().enumerate() {
        let pos = (index as f32 + 0.5) / denom;
        let dist = (pos - center).abs();
        if dist >= HALF_WIDTH {
            continue;
        }
        let weight = 0.5 * (1. + (PI * dist / HALF_WIDTH).cos());
        let color = blend_rgba(base, highlight, weight);
        out.push((
            start..start + ch.len_utf8(),
            HighlightStyle {
                color: Some(color),
                ..Default::default()
            },
        ));
    }
    out
}

#[cfg(test)]
mod tests {
    use std::cell::Cell;
    use std::rc::Rc;
    use std::time::Duration;

    use gpui::TestAppContext;
    use gpui_kit::{Context, IntoElement, ParentElement as _, Render, Window, div};

    use super::{Shimmer, shimmer_highlights};
    use gpui_kit::Hsla;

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
}
