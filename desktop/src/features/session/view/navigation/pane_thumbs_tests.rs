//! Tests for Chat attachment thumbnail loading and terminal failure cleanup in `pane_thumbs.rs`.

use gpui::TestAppContext;
use gpui_kit::{px, size};

use super::tests::{jump, open, page, show, user};
use crate::features::session::client::session_client::CallError;
use crate::features::session::view::sent_message::ThumbnailState;

/// Kind 2 bug test: when `attachments/read` fails, `SessionPane` marks the path terminally failed,
/// notifies the timeline, and replaces `WorkingSpinner` with the static fallback icon.
#[gpui::test]
fn failed_thumbnail_read_stops_loading_state_and_paints_static_fallback(cx: &mut TestAppContext) {
    let (pane, client, cx) = open(cx);
    cx.update(|window, _| window.resize(size(px(640.), px(480.))));
    let attachment = "/tmp/missing-shot.png";
    show(&pane, "s1", cx);
    // Queue the initial `rows/page` response and hold the subsequent `attachments/read` call.
    client.queue_answer(Ok(page(
        vec![user(
            1,
            &format!("check this\nAttached image: {attachment} (missing-shot.png)"),
        )],
        false,
        None,
    )));
    let pending_read = client.queue_pending();
    jump(&client, 1, cx);
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let while_loading = cx.update(|_, cx| pane.read(cx).thumbnail_state(attachment));
    assert!(
        matches!(while_loading, ThumbnailState::Loading),
        "thumbnail should be Loading while attachments/read is in flight"
    );
    assert!(
        cx.debug_bounds("sent-message-image-fallback").is_none(),
        "fallback should not draw while still loading"
    );

    // Fail the attachment read and verify the pane stops loading and repaints the static fallback.
    let _ = pending_read.send(Err(CallError::Failed("not found".into())));
    cx.run_until_parked();
    cx.update(|window, cx| window.draw(cx).clear(cx));

    let after_failure = cx.update(|_, cx| pane.read(cx).thumbnail_state(attachment));
    assert!(
        matches!(after_failure, ThumbnailState::Failed),
        "failed thumbnail read must transition to ThumbnailState::Failed"
    );
    assert!(
        cx.debug_bounds("sent-message-image-fallback").is_some(),
        "timeline must repaint failed tile to static fallback"
    );
}
