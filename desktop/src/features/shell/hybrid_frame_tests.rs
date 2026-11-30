//! Regression tests for `HybridFrame` IPC dispatch inside an active window update.

use gpui::TestAppContext;
use gpui_kit::{AppContext as _, EmptyView};

use super::dispatch_open_external_url;
use crate::core::navigation::open_url_handler;

/// Regression test for `OpenExternalUrl` arriving inside `HybridFrame`'s `this.update_in` loop while the
/// window is active: GPUI temporarily removes the active window from `cx`, so dispatching via `window` must
/// still reach `open_url_handler` and invoke the system browser, while non-web schemes stay blocked.
#[gpui::test]
fn open_external_url_inside_active_window_update_reaches_open_url_handler(cx: &mut TestAppContext) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        open_url_handler::register(cx);
    });
    let (entity, cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });
    cx.update(|window, _| window.activate_window());
    cx.run_until_parked();

    // Reject non-http(s) URLs from hybrid IPC before reaching GPUI's OpenUrl handler.
    cx.update(|window, cx| {
        dispatch_open_external_url("javascript:alert(1)".into(), window, cx);
        dispatch_open_external_url("file:///etc/passwd".into(), window, cx);
    });
    cx.run_until_parked();
    assert_eq!(cx.opened_url(), None);

    // Mirror HybridFrame's `cx.spawn_in(window, async move |this, cx| this.update_in(cx, ...))` path while
    // the window is active. Hold the task until parked (never `.detach()`).
    let oauth_url =
        "https://github.com/login/oauth/authorize?client_id=test&scope=repo+read%3Auser&state=abc";
    let expected = oauth_url.to_string();
    let task = cx.update(|window, cx| {
        entity.update(cx, |_, cx| {
            cx.spawn_in(window, async move |this, cx| {
                this.update_in(cx, |_, window, cx| {
                    dispatch_open_external_url(expected, window, cx);
                })
                .expect("active window update should succeed");
            })
        })
    });
    cx.run_until_parked();
    drop(task);

    assert_eq!(cx.opened_url().as_deref(), Some(oauth_url));
}
