//! `AttachmentCard` renders one draft attachment using GPUIKit's `Attachment` control: thumbnail media, filename and
//! size metadata, click-to-preview, and hover-reveal corner remove button. Uploading uses our `gpui-fast`-isolated
//! spinner and shimmer (`AttachmentStatus::Pending`) so uploads never drive uncapped redraws of the composer.

use std::rc::Rc;
use std::sync::Arc;

use crate::core::ui::shimmer::Shimmer;
use crate::core::ui::spinner::WorkingSpinner;
use gpui_kit::assets::IconName as Glyph;
use gpui_kit::component::Icon;
use gpui_kit::component::attachment::{
    Attachment as KitAttachment, AttachmentContent, AttachmentDescription, AttachmentMedia,
    AttachmentStatus, AttachmentTitle,
};
use gpui_kit::*;

use crate::features::session::composer::attachment::{Attachment, AttachmentState};

/// Removes the card's attachment, or opens it full size.
pub type OnCard = Rc<dyn Fn(&mut Window, &mut App)>;

#[derive(IntoElement)]
pub struct AttachmentCard {
    pub id: u64,
    pub name: SharedString,
    pub size: u64,
    pub uploading: bool,
    pub preview: Option<Arc<Image>>,
    /// Why its upload failed.
    pub failed: Option<SharedString>,
    pub on_open: OnCard,
    pub on_remove: OnCard,
}

impl AttachmentCard {
    pub fn of(attachment: &Attachment, on_open: OnCard, on_remove: OnCard) -> Self {
        AttachmentCard {
            id: attachment.id,
            name: attachment.name.clone(),
            size: attachment.size,
            preview: attachment.shown_image(),
            uploading: matches!(attachment.state, AttachmentState::Uploading),
            failed: match &attachment.state {
                AttachmentState::Failed(why) => Some(why.clone()),
                _ => None,
            },
            on_open,
            on_remove,
        }
    }
}

impl RenderOnce for AttachmentCard {
    fn render(self, _window: &mut Window, _cx: &mut App) -> impl IntoElement {
        let (on_open, on_remove) = (self.on_open, self.on_remove);
        let status = if self.failed.is_some() {
            AttachmentStatus::Failed
        } else if self.uploading {
            // Use `Pending` (dashed border, zero uncapped kit animations) and overlay our gpui-fast-isolated
            // 20fps spinner + shimmer so uploading never forces full composer re-renders.
            AttachmentStatus::Pending
        } else {
            AttachmentStatus::Complete
        };
        let mut media = match self.preview {
            Some(image) => AttachmentMedia::new().src(image),
            None => AttachmentMedia::new().child(Icon::new(if self.failed.is_some() {
                Glyph::CircleAlert
            } else {
                Glyph::Image
            })),
        };
        if self.uploading {
            media = media.overlay(
                div()
                    .size_full()
                    .flex()
                    .items_center()
                    .justify_center()
                    .bg(black().opacity(0.42))
                    .child(WorkingSpinner::new(
                        format!("attachment-upload:{}", self.id),
                        px(18.),
                    )),
            );
        }
        let mut content = AttachmentContent::new();
        if self.uploading {
            content = content
                .child(div().max_w_full().min_w_0().truncate().child(Shimmer::new(
                    format!("attachment-shimmer:{}", self.id),
                    self.name.clone(),
                )))
                .description(AttachmentDescription::new("Uploading…"));
        } else {
            content = content.title(AttachmentTitle::new(self.name.clone()));
            if let Some(why) = &self.failed {
                content = content.description(AttachmentDescription::new(why.clone()));
            } else if self.size > 0 {
                content = content
                    .description(AttachmentDescription::new(Attachment::size_text(self.size)));
            }
        }
        let card = KitAttachment::new()
            .id(("attachment", self.id))
            .status(status)
            .media(media)
            .content(content)
            .on_click(move |_, window, cx| on_open(window, cx))
            .on_remove(move |_, window, cx| on_remove(window, cx));
        match self.failed {
            Some(why) => card.tooltip(why),
            None => card.tooltip(self.name),
        }
    }
}
