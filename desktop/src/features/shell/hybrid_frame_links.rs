//! Link-routing and session-selection push helpers for `HybridFrame`.
//! Called by `hybrid_frame.rs` when GPUI Chat emits link actions, when the selected session changes,
//! or when hybrid IPC asks to open an external URL in the OS browser; calls `SharedWebView`, deep-link
//! navigation, and GPUI window actions.

use gpui_kit::{App, Window};

use crate::core::intents::open_file::{OpenFile, OpenFileDiff};
use crate::core::intents::open_url::{OpenInBrowser, is_mail_link, is_web_page};
use crate::core::native_views::passthrough_surface::is_allowed_external_url;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::navigation::deep_links::handle_address;
use crate::core::navigation::web_links::{notion_page, pull_request};
use crate::core::state::selected_session::SelectedSession;

/// Pushes the currently committed GPUI session selection to SvelteKit so the rail stays synchronized across
/// new-session creation, deep links, offline cached opens, and live reconnect upgrades.
pub(super) fn push_selected_session(selected: &SelectedSession, cx: &App) {
    let Some(id) = selected.session_id() else {
        return;
    };
    let machine = selected
        .source()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "sessionCommitted",
            "id": id,
            "machine": machine,
            "readOnly": selected.read_only(),
            "offlineCached": selected.offline_cached(),
        }),
        cx,
    );
}

/// Routes file links clicked in GPUI Chat into SvelteKit's workbench Editor tab.
pub(super) fn push_open_file(intent: &OpenFile, cx: &mut App) {
    let machine = intent
        .expected_source
        .as_ref()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "openFile",
            "sessionId": intent.session_id,
            "path": intent.path,
            "line": intent.line,
            "column": intent.column,
            "machine": machine,
        }),
        cx,
    );
    SharedWebView::focus_webview(cx);
}

/// Routes `+N -M` file diff hover buttons clicked in GPUI Chat to SvelteKit's Changes tab focused on that file.
pub(super) fn push_open_diff(intent: &OpenFileDiff, cx: &mut App) {
    let machine = intent
        .expected_source
        .as_ref()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "openDiff",
            "sessionId": intent.session_id,
            "path": intent.path,
            "machine": machine,
        }),
        cx,
    );
    SharedWebView::focus_webview(cx);
}

/// Routes Notion task, pull request, web page, deep-link, and mailto URLs clicked in GPUI Chat to the right target.
pub(super) fn push_open_url(address: &str, cx: &mut App) {
    if handle_address(address, cx) {
        return;
    }
    if let Some(task_id) = address.strip_prefix("assembly-notion-task:") {
        SharedWebView::push_hybrid_event(
            &serde_json::json!({
                "type": "openNotionTask",
                "taskId": task_id,
                "url": serde_json::Value::Null,
            }),
            cx,
        );
        SharedWebView::focus_webview(cx);
        return;
    }
    if let Some(url) = url::Url::parse(address)
        .ok()
        .filter(|_| is_web_page(address))
    {
        if let Some(page_id) = notion_page(&url) {
            SharedWebView::push_hybrid_event(
                &serde_json::json!({
                    "type": "openNotionTask",
                    "taskId": page_id,
                    "url": address,
                }),
                cx,
            );
            SharedWebView::focus_webview(cx);
            return;
        }
        if let Some((repo, number)) = pull_request(&url) {
            SharedWebView::push_hybrid_event(
                &serde_json::json!({
                    "type": "openPullRequest",
                    "repo": repo,
                    "number": number,
                    "url": address,
                }),
                cx,
            );
            SharedWebView::focus_webview(cx);
            return;
        }
        SharedWebView::push_hybrid_event(
            &serde_json::json!({
                "type": "openBrowser",
                "url": address,
            }),
            cx,
        );
        SharedWebView::focus_webview(cx);
        return;
    }
    if is_mail_link(address) {
        cx.open_url(address);
    }
}

/// Dispatches an `OpenInBrowser` action for validated `http://`/`https://` URLs received over hybrid IPC (such as
/// GitHub/Notion OAuth sign-in pages), so they always open in the OS browser instead of the in-app browser tab.
/// Uses `window.dispatch_action` rather than `cx.dispatch_action`: inside `this.update_in`, GPUI temporarily
/// removes the active window from `cx`, so `cx.dispatch_action` would fail to re-borrow it and silently drop it.
pub(super) fn dispatch_open_external_url(url: String, window: &mut Window, cx: &mut App) {
    if is_allowed_external_url(&url) {
        window.dispatch_action(Box::new(OpenInBrowser { url }), cx);
    }
}
