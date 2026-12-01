//! Opens an attached image in a tightly fitted, zoomable GPUIKit dialog: sized to the image's natural aspect ratio
//! (up to the viewport less margin), with −/Fit/+/click zoom controls and scrollable panning when zoomed in.
//! Esc or clicking outside closes it. Replaces FullImage.svelte.

use std::io::Cursor;
use std::rc::Rc;
use std::sync::Arc;

use crate::core::theme::text::{TextRole, TextRoleExt as _};
use base64::Engine as _;
use base64::engine::general_purpose::STANDARD;
use gpui_kit::assets::IconName as Glyph;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::scroll::{Scrollbar, ScrollbarMode};
use gpui_kit::component::{ActiveTheme as _, Sizable as _, WindowExt as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;
use serde_json::json;

use crate::features::session::client::session_client::{CallError, SessionClient};

const MIN_MODAL_WIDTH: f32 = 360.;
const TOOLBAR_HEIGHT: f32 = 34.;
const MODAL_PADDING: f32 = 12.;
const ZOOM_STEPS: &[f32] = &[0.5, 0.75, 1.0, 1.5, 2.0, 3.0, 4.0];

/// The part of a path or URL after its last slash or backslash: an attached image's file name in the store, or a
/// repo's last name.
pub fn last_part(path: &str) -> &str {
    path.rsplit(['/', '\\']).next().unwrap_or(path)
}

/// Reads a session's attached image piece by piece (`attachments/read`), by its file name in the store. Chat's chips
/// and the Context tab open images this way, and the Context tab's thumbnails read them the same way, with no window.
pub async fn read_image(
    client: Rc<dyn SessionClient>,
    session: String,
    file: String,
    expected_source: Option<crate::core::socket::row_source::ExpectedRowSource>,
    cx: &mut AsyncApp,
) -> Result<Arc<Image>, CallError> {
    let mut bytes: Vec<u8> = Vec::new();
    let mime = loop {
        let mut args = json!({ "session": session, "name": file, "offset": bytes.len() });
        if let Some(source) = &expected_source {
            args["expectedSource"] = json!(source);
        }
        let call = cx.update(|cx| client.call("attachments", "read", args, None, cx));
        let piece = call.await?;
        let data = piece["data"].as_str().unwrap_or_default().to_string();
        let decoded = cx
            .background_spawn(async move { STANDARD.decode(data) })
            .await
            .map_err(|error| CallError::Failed(error.to_string()))?;
        bytes.extend(decoded.iter());
        let size = piece["size"].as_u64().unwrap_or_default() as usize;
        if decoded.is_empty() || bytes.len() >= size {
            break piece["mime"].as_str().unwrap_or_default().to_string();
        }
    };
    let format = ImageFormat::from_mime_type(&mime)
        .ok_or_else(|| CallError::Failed(format!("it isn't an image ({mime})")))?;
    Ok(Arc::new(Image::from_bytes(format, bytes)))
}

/// Reads natural pixel dimensions from the image header without full pixel decoding.
fn natural_size(image: &Image) -> Option<(f32, f32)> {
    let reader = image::ImageReader::new(Cursor::new(image.bytes()))
        .with_guessed_format()
        .ok()?;
    let (w, h) = reader.into_dimensions().ok()?;
    (w > 0 && h > 0).then_some((w as f32, h as f32))
}

/// Fits an image's natural aspect ratio snugly inside `(max_w, max_h)` without leaving empty vertical void.
fn fitted_image_size(natural: Option<(f32, f32)>, max_w: f32, max_h: f32) -> (f32, f32) {
    let Some((nat_w, nat_h)) = natural else {
        return (max_w.min(900.), max_h.min(620.));
    };
    let scale = (max_w / nat_w).min(max_h / nat_h).min(1.0);
    // Allow modest upscale for crisp small screenshots up to 1.5x if plenty of room exists.
    let scale = if scale >= 1.0 {
        (max_w / nat_w).min(max_h / nat_h).min(1.5)
    } else {
        scale
    };
    (
        (nat_w * scale).round().max(120.),
        (nat_h * scale).round().max(90.),
    )
}

struct LightboxView {
    image: Arc<Image>,
    name: SharedString,
    fitted_w: f32,
    fitted_h: f32,
    zoom: f32,
    scroll: ScrollHandle,
}

impl LightboxView {
    fn step_zoom(&mut self, dir: i32, cx: &mut Context<Self>) {
        let next = if dir > 0 {
            ZOOM_STEPS
                .iter()
                .copied()
                .find(|z| *z > self.zoom + 0.01)
                .unwrap_or(*ZOOM_STEPS.last().unwrap())
        } else {
            ZOOM_STEPS
                .iter()
                .rev()
                .copied()
                .find(|z| *z < self.zoom - 0.01)
                .unwrap_or(ZOOM_STEPS[0])
        };
        self.set_zoom(next, cx);
    }

    fn toggle_zoom(&mut self, cx: &mut Context<Self>) {
        let next = if (self.zoom - 1.0).abs() < 0.05 {
            2.0
        } else {
            1.0
        };
        self.set_zoom(next, cx);
    }

    fn set_zoom(&mut self, zoom: f32, cx: &mut Context<Self>) {
        let clamped = zoom.clamp(ZOOM_STEPS[0], *ZOOM_STEPS.last().unwrap());
        if (clamped - self.zoom).abs() > 0.001 {
            self.zoom = clamped;
            if (self.zoom - 1.0).abs() < 0.01 {
                self.scroll.set_offset(point(px(0.), px(0.)));
            }
            cx.notify();
        }
    }
}

impl Render for LightboxView {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let theme = cx.theme();
        let zoomed = self.zoom > 1.01;
        let drawn_w = (self.fitted_w * self.zoom).round();
        let drawn_h = (self.fitted_h * self.zoom).round();
        let zoom_label = if (self.zoom - 1.0).abs() < 0.01 {
            "Fit".to_string()
        } else {
            format!("{}%", (self.zoom * 100.).round() as u32)
        };
        let can_zoom_out = self.zoom > ZOOM_STEPS[0] + 0.01;
        let can_zoom_in = self.zoom < *ZOOM_STEPS.last().unwrap() - 0.01;

        let toolbar = h_flex()
            .w_full()
            .h(px(TOOLBAR_HEIGHT))
            .items_center()
            .justify_between()
            .gap_2()
            .pb(px(6.))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .truncate()
                    .text_role(TextRole::Meta, cx)
                    .text_color(theme.muted_foreground)
                    .child(self.name.clone()),
            )
            .child(
                h_flex()
                    .flex_none()
                    .items_center()
                    .gap(px(4.))
                    .child(
                        Button::new("lightbox-zoom-out")
                            .ghost()
                            .xsmall()
                            .icon(Glyph::Minus)
                            .tooltip("Zoom out")
                            .on_click(cx.listener(move |view, _, _, cx| {
                                if can_zoom_out {
                                    view.step_zoom(-1, cx);
                                }
                            })),
                    )
                    .child(
                        Button::new("lightbox-zoom-reset")
                            .ghost()
                            .xsmall()
                            .label(zoom_label)
                            .tooltip("Reset zoom to fit")
                            .on_click(cx.listener(|view, _, _, cx| view.set_zoom(1.0, cx))),
                    )
                    .child(
                        Button::new("lightbox-zoom-in")
                            .ghost()
                            .xsmall()
                            .icon(Glyph::Plus)
                            .tooltip("Zoom in")
                            .on_click(cx.listener(move |view, _, _, cx| {
                                if can_zoom_in {
                                    view.step_zoom(1, cx);
                                }
                            })),
                    )
                    .child(
                        Button::new("lightbox-close")
                            .ghost()
                            .xsmall()
                            .icon(Glyph::Close)
                            .tooltip("Close (Esc)")
                            .on_click(|_, window, cx| window.close_dialog(cx)),
                    ),
            );

        let image_el = div()
            .id("lightbox-image-click")
            .flex_none()
            .w(px(drawn_w))
            .h(px(drawn_h))
            .cursor_pointer()
            .on_click(cx.listener(|view, _, _, cx| view.toggle_zoom(cx)))
            .child(
                img(self.image.clone())
                    .size_full()
                    .object_fit(ObjectFit::Contain),
            );

        let stage = div()
            .relative()
            .w(px(self.fitted_w))
            .h(px(self.fitted_h))
            .rounded(px(6.))
            .overflow_hidden()
            .on_scroll(cx.listener(|view, event: &ScrollEvent, window, cx| {
                if event.modifiers.platform || event.modifiers.control {
                    let dy = event.delta.pixel_delta(window.line_height()).y;
                    if dy < px(0.) {
                        view.step_zoom(-1, cx);
                    } else if dy > px(0.) {
                        view.step_zoom(1, cx);
                    }
                    cx.stop_propagation();
                }
            }))
            .child(
                div()
                    .id("lightbox-scroll")
                    .size_full()
                    .overflow_scroll()
                    .track_scroll(&self.scroll)
                    .child(
                        div()
                            .min_w_full()
                            .min_h_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(image_el),
                    ),
            )
            .when(zoomed, |stage| {
                stage
                    .child(
                        div().absolute().inset_0().child(
                            Scrollbar::vertical(&self.scroll)
                                .id("lightbox-vscroll")
                                .mode(ScrollbarMode::Always)
                                .viewport_from_layout(),
                        ),
                    )
                    .child(
                        div().absolute().inset_0().child(
                            Scrollbar::horizontal(&self.scroll)
                                .id("lightbox-hscroll")
                                .mode(ScrollbarMode::Always)
                                .viewport_from_layout(),
                        ),
                    )
            });

        v_flex().w_full().items_center().child(toolbar).child(stage)
    }
}

pub fn open_lightbox(image: Arc<Image>, name: SharedString, window: &mut Window, cx: &mut App) {
    let viewport = window.viewport_size();
    let max_w = (viewport.width.as_f32() - 72. - MODAL_PADDING * 2.).max(MIN_MODAL_WIDTH);
    let max_h = (viewport.height.as_f32() - 80. - TOOLBAR_HEIGHT - MODAL_PADDING * 2.).max(220.);
    let (fitted_w, fitted_h) = fitted_image_size(natural_size(&image), max_w, max_h);
    let modal_w = (fitted_w + MODAL_PADDING * 2.).max(MIN_MODAL_WIDTH);
    let view = cx.new(|_| LightboxView {
        image,
        name,
        fitted_w,
        fitted_h,
        zoom: 1.0,
        scroll: ScrollHandle::new(),
    });
    window.open_dialog(cx, move |dialog, _, _| {
        dialog
            .close_button(false)
            .centered()
            .w(px(modal_w))
            .max_w(px(modal_w))
            .p(px(MODAL_PADDING))
            .child(view.clone())
    });
}
