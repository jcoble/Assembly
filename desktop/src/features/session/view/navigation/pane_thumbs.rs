//! Thumbnail loader for sent images displayed inside Chat (`SentMessage`).
//! Reads one attached image at a time through `attachments/read`, scales it on a background thread via
//! `context::thumbnails::scale`, caches the `RenderImage` on `SessionPane`, and releases every sprite-atlas
//! entry on session switch or pane close so Chat never leaks GPU memory.

use std::sync::Arc;

use gpui_kit::*;

use super::SessionPane;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::features::session::client::session_client::{CallError, SessionClient};
use crate::features::session::composer::attachment::Attachment;
use crate::features::session::context::thumbnails::scale;
use crate::features::session::model::item::ItemKind;
use crate::features::session::view::lightbox::{last_part, read_image};
use crate::features::session::view::sent_message::ThumbnailState;

/// One attached image waiting to be fetched and scaled for Chat.
struct ThumbJob {
    client: std::rc::Rc<dyn SessionClient>,
    session: String,
    source: Option<ExpectedRowSource>,
    /// Keyed by the attachment's primary path (matches `SentMessage.images`).
    key_path: String,
    /// File path to fetch from `attachments/read` (prefers stored thumbnail when present).
    fetch_path: String,
}

impl SessionPane {
    /// Returns whether a sent attachment thumbnail is ready, actively loading, or terminally failed.
    /// Returning `Failed` whenever a path was skipped or no read is active ensures idle transcripts never spin.
    pub(super) fn thumbnail_state(&self, path: &str) -> ThumbnailState {
        if let Some(image) = self.thumb_images.get(path) {
            return ThumbnailState::Ready(image.clone());
        }
        if self.thumb_skipped.contains(path) {
            return ThumbnailState::Failed;
        }
        if self.thumb_reading && self.thumb_wanted.iter().any(|(key, _)| key == path) {
            ThumbnailState::Loading
        } else {
            ThumbnailState::Failed
        }
    }

    /// Scans loaded user rows for attached images and starts the sequential thumbnail reader for any missing ones.
    pub(super) fn sync_thumbnails(&mut self, cx: &mut Context<Self>) {
        if self.session.is_none() {
            return;
        }
        // Collect newest-first so visible recent messages populate their thumbnails first.
        let mut wanted = Vec::new();
        for item in self.view.items.iter().rev() {
            let ItemKind::User { text, .. } = &item.kind else {
                continue;
            };
            let (_, attached) = Attachment::split_lines(text);
            for (path, _, thumb) in attached {
                let fetch = thumb.unwrap_or_else(|| path.clone());
                if !wanted.iter().any(|(k, _)| k == &path) {
                    wanted.push((path, fetch));
                }
            }
        }
        self.thumb_wanted = wanted;
        if self.thumb_reading || self.thumb_wanted.is_empty() {
            return;
        }
        if self.next_thumb_job().is_none() {
            return;
        }
        self.thumb_reading = true;
        self._thumb_queue = Some(cx.spawn(async move |pane, cx| run_thumb_queue(pane, cx).await));
    }

    /// Cancels any in-flight thumbnail reads and drops every cached `RenderImage` from GPUI's sprite atlas.
    /// Passes the actively updating `window` when available because GPUI holds that window apart during updates.
    pub(super) fn clear_thumbnails(&mut self, mut window: Option<&mut Window>, cx: &mut App) {
        self._thumb_queue = None;
        self.thumb_reading = false;
        self.thumb_wanted.clear();
        self.thumb_skipped.clear();
        for (_, image) in self.thumb_images.drain() {
            cx.drop_image(image, window.as_deref_mut());
        }
    }

    fn next_thumb_job(&self) -> Option<ThumbJob> {
        let session = self.session.clone()?;
        let (key_path, fetch_path) = self
            .thumb_wanted
            .iter()
            .find(|(key, _)| {
                !self.thumb_images.contains_key(key) && !self.thumb_skipped.contains(key)
            })?
            .clone();
        Some(ThumbJob {
            client: self.client.clone(),
            session,
            source: self.row_source.clone(),
            key_path,
            fetch_path,
        })
    }

    fn take_thumb(
        &mut self,
        session: &str,
        key_path: String,
        result: Result<RenderImage, CallError>,
        cx: &mut Context<Self>,
    ) -> bool {
        if self.session.as_deref() != Some(session) {
            self.thumb_reading = false;
            return false;
        }
        match result {
            Ok(image) => {
                let image = Arc::new(image);
                if self.thumb_wanted.iter().any(|(k, _)| k == &key_path) {
                    self.thumb_images.insert(key_path.clone(), image);
                    // Sent-image tiles hold the exact same 80x80 footprint before and after decode, so notify the
                    // timeline to repaint without calling `remeasure_items` (avoiding mid-scroll height resets).
                    self.timeline.update(cx, |_, cx| cx.notify());
                    cx.notify();
                } else {
                    cx.drop_image(image, None);
                }
                true
            }
            Err(error) if error.is_source_changed() => {
                self.thumb_reading = false;
                // Repaint so any queued tiles stop showing `WorkingSpinner` once the queue halts.
                self.timeline.update(cx, |_, cx| cx.notify());
                cx.notify();
                false
            }
            Err(_) => {
                self.thumb_skipped.insert(key_path);
                // Repaint the timeline immediately so the failed tile switches from `WorkingSpinner` to a static fallback.
                self.timeline.update(cx, |_, cx| cx.notify());
                cx.notify();
                true
            }
        }
    }
}

/// Sequential background worker that reads and scales one Chat attachment thumbnail at a time.
async fn run_thumb_queue(pane: WeakEntity<SessionPane>, cx: &mut AsyncApp) {
    loop {
        let job = pane.update(cx, |pane, _| match pane.next_thumb_job() {
            Some(job) => Some(job),
            None => {
                pane.thumb_reading = false;
                None
            }
        });
        let Ok(Some(job)) = job else {
            return;
        };
        let file = last_part(&job.fetch_path).to_string();
        let made = match read_image(job.client, job.session.clone(), file, job.source, cx).await {
            Ok(image) => cx
                .background_spawn(async move { scale(&image) })
                .await
                .map_err(|error| CallError::Failed(error.to_string())),
            Err(error) => Err(error),
        };
        let keep_going = pane.update(cx, |pane, cx| {
            pane.take_thumb(&job.session, job.key_path, made, cx)
        });
        if !matches!(keep_going, Ok(true)) {
            return;
        }
    }
}
