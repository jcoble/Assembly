//! `SentMessage` draws a prompt: its selectable plain text (folded past ten lines until opened), the images attached
//! to it (their "Attached image:" lines stripped from the text) as clickable thumbnail tiles that open the lightbox,
//! and who sent it when another session did. When a message contains only attached images, no empty text bubble is
//! drawn. Replaces SentText.svelte, SentImage.svelte and chat/sender.ts.

use std::sync::Arc;

use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::spinner::WorkingSpinner;
use gpui_kit::assets::IconName;
use gpui_kit::component::attachment::{Attachment as KitAttachment, AttachmentMedia};
use gpui_kit::component::bubble::{Bubble, BubbleContent, BubbleVariant};
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::message::MessageAlignment;
use gpui_kit::component::text::TextView;
use gpui_kit::component::{Icon, Sizable as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use crate::core::state::preferences::Preferences;
use crate::core::theme::look::Look;
use crate::core::theme::metrics::CORNER_BUBBLE;

use super::session_action::{OnAction, SessionAction};
use crate::core::ui::access::Named as _;

/// The bubble's widest and tighter padding for a cleaner, more compact prompt bubble.
const BUBBLE_WIDTH: Pixels = px(470.);
const BUBBLE_PADDING_X: Pixels = px(12.);
const BUBBLE_PADDING_Y: Pixels = px(7.);
/// Square GPUIKit Attachment tile dimension (exact 8×10 px grid) for attached images sent in a prompt.
const THUMB_TILE: Pixels = px(80.);
/// A prompt folds past this many lines.
pub const FOLD_LINES: usize = 10;

/// Loading state of a sent image thumbnail tile in Chat.
#[derive(Clone)]
pub enum ThumbnailState {
    /// The attachment thumbnail is actively queued or decoding on a background worker.
    Loading,
    /// The scaled `RenderImage` is cached and ready to paint.
    Ready(Arc<RenderImage>),
    /// Reading or decoding failed (or no load is active); show a static fallback with zero animation.
    Failed,
}

#[derive(IntoElement)]
pub struct SentMessage {
    /// The item's key, which its fold toggle sends.
    pub key: String,
    pub text: String,
    /// The session that sent it, when another one did.
    pub sender: Option<String>,
    pub sender_machine: Option<String>,
    pub sender_label: Option<String>,
    /// The attached images its lines name, as (path, name, thumbnail state); a click opens the image full size.
    pub images: Vec<(String, String, ThumbnailState)>,
    pub open: bool,
    pub on_action: OnAction,
}

/// Escapes markdown metacharacters and preserves single line breaks so plain user text stays literal inside a
/// selectable `TextView`.
fn escape_plain_markdown(text: &str) -> String {
    let mut out = String::with_capacity(text.len() + 16);
    for ch in text.chars() {
        match ch {
            '\\' | '`' | '*' | '_' | '{' | '}' | '[' | ']' | '(' | ')' | '#' | '+' | '-' | '.'
            | '!' | '|' | '>' | '~' => {
                out.push('\\');
                out.push(ch);
            }
            '\n' => out.push_str("  \n"),
            _ => out.push(ch),
        }
    }
    out
}

/// The text to show, and whether more is folded away: the first `FOLD_LINES` lines of a longer prompt, until opened.
pub fn shown(text: &str, open: bool) -> (&str, bool) {
    let long = text.lines().count() > FOLD_LINES;
    if open || !long {
        return (text, long);
    }
    let end = text
        .match_indices('\n')
        .nth(FOLD_LINES - 1)
        .map_or(text.len(), |(at, _)| at);
    (&text[..end], true)
}

impl RenderOnce for SentMessage {
    fn render(self, _window: &mut Window, cx: &mut App) -> impl IntoElement {
        let look = Look::of(cx);
        let (chat_size, chat_height) =
            Preferences::read(cx, |appearance| appearance.ui_text(TextRole::Chat));
        let (text, long) = shown(&self.text, self.open);
        // Show more and less: the kit's text button, in Meta.
        let toggle = long.then(|| {
            let (key, on_action) = (self.key.clone(), self.on_action.clone());
            Button::new(SharedString::from(format!("{}:more", self.key)))
                .text()
                .self_start()
                .child(div().text_role(TextRole::Meta, cx).child(if self.open {
                    "Show less"
                } else {
                    "Show more"
                }))
                .on_click(move |_, window, cx| {
                    on_action(SessionAction::Toggle { key: key.clone() }, window, cx)
                })
        });
        let sender = self
            .sender_label
            .clone()
            .or_else(|| self.sender.as_ref().map(|_| "From another session".into()))
            .map(|label| {
                // A sender whose session can be opened is the kit's link button; one that can't is plain words.
                let linked = self
                    .sender_machine
                    .clone()
                    .filter(|machine| !machine.is_empty())
                    .zip(self.sender.clone().filter(|id| !id.is_empty()));
                match linked {
                    Some((machine, session_id)) => {
                        let on_action = self.on_action.clone();
                        Button::new(SharedString::from(format!("{}:sender", self.key)))
                            .named(label.clone())
                            .link()
                            .self_end()
                            .debug_selector(|| "sent-message-sender".into())
                            .child(div().text_role(TextRole::Meta, cx).child(label))
                            .on_click(move |_, window, cx| {
                                on_action(
                                    SessionAction::OpenSender {
                                        key: crate::core::engine::SessionKey {
                                            machine: machine.clone(),
                                            id: session_id.clone(),
                                        },
                                    },
                                    window,
                                    cx,
                                )
                            })
                            .into_any_element()
                    }
                    None => div()
                        .debug_selector(|| "sent-message-sender".into())
                        .text_role(TextRole::Meta, cx)
                        .text_color(look.text_2)
                        .child(label)
                        .into_any_element(),
                }
            });
        // Each attached image uses GPUIKit's Attachment control at a uniform 80x80 tile size: our neon WorkingSpinner
        // only while its thumbnail is actively loading (preventing row-height jumps on decode), the flush thumbnail
        // once ready, and a static image icon fallback with zero idle animation when reading or decoding fails.
        // Clicking opens the full-size lightbox.
        let images = self
            .images
            .iter()
            .enumerate()
            .map(|(at, (path, name, thumb))| {
                let on_action = self.on_action.clone();
                let file = super::lightbox::last_part(path).to_string();
                let id = SharedString::from(format!("{}:image:{at}", self.key));
                let media = match thumb {
                    ThumbnailState::Ready(image) => AttachmentMedia::new().src(image.clone()),
                    ThumbnailState::Loading => AttachmentMedia::new()
                        .child(WorkingSpinner::new(id.clone(), px(22.)).seed(path.clone())),
                    ThumbnailState::Failed => AttachmentMedia::new().child(
                        div()
                            .debug_selector(|| "sent-message-image-fallback".into())
                            .size_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(
                                Icon::new(IconName::Image)
                                    .size(px(22.))
                                    .text_color(look.text_3),
                            ),
                    ),
                };
                KitAttachment::new()
                    .id(id)
                    .axis(Axis::Vertical)
                    .large()
                    .size(THUMB_TILE)
                    .cursor_pointer()
                    .media(media)
                    .tooltip(name.clone())
                    .on_click(move |_, window, cx| {
                        on_action(SessionAction::ShowImage { name: file.clone() }, window, cx)
                    })
                    .into_any_element()
            });
        let has_bubble = !text.is_empty() || toggle.is_some();
        let text_id = SharedString::from(format!("{}:user-text", self.key));
        v_flex()
            .ml_auto()
            .items_end()
            .max_w(BUBBLE_WIDTH)
            .gap_1()
            .children(sender)
            // Render the bubble only when there is prompt text (image-only messages show thumbnails alone).
            .when(has_bubble, |column| {
                column.child(
                    Bubble::new()
                        .with_variant(BubbleVariant::Outline)
                        .alignment(MessageAlignment::End)
                        .max_w_full()
                        .content(
                            BubbleContent::new()
                                .flex()
                                .flex_col()
                                .gap_1()
                                .px(BUBBLE_PADDING_X)
                                .py(BUBBLE_PADDING_Y)
                                .text_size(chat_size)
                                .line_height(chat_height)
                                .rounded(CORNER_BUBBLE)
                                .bg(look.bubble)
                                .border_color(look.bubble_border),
                        )
                        .when(!text.is_empty(), |bubble| {
                            bubble.child(
                                TextView::markdown(text_id.clone(), escape_plain_markdown(text))
                                    .selectable(true),
                            )
                        })
                        .children(toggle),
                )
            })
            .when(!self.images.is_empty(), |column| {
                column.child(h_flex().justify_end().gap_2().flex_wrap().children(images))
            })
    }
}

#[cfg(test)]
#[path = "tests/sent_message_tests.rs"]
mod tests;
