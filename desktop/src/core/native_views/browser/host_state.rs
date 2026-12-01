//! Internal tab/workspace state containers and event-emitter seam owned by `BrowserHost`.
//!
//! Split out of `browser/host.rs` so `host.rs` focuses on lifecycle commands while this file holds the owned
//! tab struct (`BrowserTab`), its picker/in-flight task cancellation helpers, and the `BrowserEventEmitter` seam.

use std::collections::HashMap;

use gpui_kit::*;
use serde_json::{Value, json};

use super::protocol::{BrowserBounds, BrowserCommandError, BrowserErrorCode, BrowserViewport};
use super::surface::BrowserSurface;
use super::validation::effective_bounds;
use crate::core::intents::open_url::OpenUrl;
use crate::core::native_views::passthrough_surface::LogicalRect;
use crate::core::native_views::shared_webview::SharedWebView;

pub(super) const INSPECTOR_CANCEL_SCRIPT: &str = "window.__assemblyBrowserInspector?.cancel?.();";

/// Output sink decoupling `BrowserHost` from `SharedWebView` and `OpenUrl` so tests run without a live WebView.
pub(super) trait BrowserEventEmitter {
    fn push_event(&self, payload: Value, cx: &App);
    fn set_browser_hole(&self, rect: Option<LogicalRect>, cx: &App);
    fn open_external_url(&self, url: String, window: &mut Window, cx: &mut App);
}

pub(super) struct HybridBrowserEventEmitter;

impl BrowserEventEmitter for HybridBrowserEventEmitter {
    fn push_event(&self, payload: Value, cx: &App) {
        SharedWebView::push_hybrid_event(&payload, cx);
    }

    fn set_browser_hole(&self, rect: Option<LogicalRect>, cx: &App) {
        SharedWebView::set_browser_hole(rect, cx);
    }

    fn open_external_url(&self, url: String, window: &mut Window, cx: &mut App) {
        // Dispatch via `window` because GPUI temporarily removes the active window from `cx` inside `update_in`.
        window.dispatch_action(Box::new(OpenUrl { url }), cx);
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct PickerState {
    pub(super) generation: u64,
    pub(super) epoch: u64,
}

/// Owned runtime state and cancellable tasks for one embedded browser tab.
pub(super) struct BrowserTab {
    pub(super) workspace_id: String,
    pub(super) tab_id: String,
    pub(super) generation: u64,
    pub(super) url: String,
    pub(super) title: String,
    pub(super) can_go_back: bool,
    pub(super) can_go_forward: bool,
    pub(super) host_bounds: Option<BrowserBounds>,
    pub(super) viewport: Option<BrowserViewport>,
    pub(super) visible: bool,
    pub(super) surface: Box<dyn BrowserSurface>,
    pub(super) picker: Option<PickerState>,
    /// Owned GPUI task polling the armed element picker; dropped immediately on cancel, hide, navigate, or close.
    pub(super) picker_task: Option<Task<()>>,
    /// Owned GPUI tasks for in-flight `inspectRect` and `captureViewport` calls on this tab.
    pub(super) inflight_tasks: HashMap<u64, Task<()>>,
}

impl BrowserTab {
    pub(super) fn effective_rect(&self) -> Option<LogicalRect> {
        self.host_bounds
            .map(|host| effective_bounds(host, self.viewport.as_ref()).to_logical_rect())
    }

    pub(super) fn cancel_picker_state(&mut self) {
        self.picker = None;
        self.picker_task = None;
        let _ = self.surface.eval(INSPECTOR_CANCEL_SCRIPT);
    }

    pub(super) fn cancel_inflight_tasks(&mut self, emitter: &dyn BrowserEventEmitter, cx: &App) {
        for (request_id, task) in self.inflight_tasks.drain() {
            drop(task);
            emit_err(
                emitter,
                request_id,
                BrowserCommandError::new(
                    BrowserErrorCode::UnknownTab,
                    "The browser tab closed before the request finished",
                ),
                cx,
            );
        }
    }
}

pub(super) struct BrowserWorkspace {
    pub(super) profile_id: Option<String>,
    pub(super) last_generation: u64,
    pub(super) tabs: HashMap<String, BrowserTab>,
}

pub(super) fn unknown_workspace() -> BrowserCommandError {
    BrowserCommandError::new(
        BrowserErrorCode::UnknownWorkspace,
        "That browser workspace is no longer available",
    )
}

pub(super) fn unknown_tab() -> BrowserCommandError {
    BrowserCommandError::new(
        BrowserErrorCode::UnknownTab,
        "That browser tab is no longer available",
    )
}

pub(super) fn stale_generation() -> BrowserCommandError {
    BrowserCommandError::new(
        BrowserErrorCode::StaleGeneration,
        "The browser tab target is stale",
    )
}

pub(super) fn emit_ok<T: serde::Serialize>(
    emitter: &dyn BrowserEventEmitter,
    request_id: u64,
    result: T,
    cx: &App,
) {
    emitter.push_event(
        json!({ "type": "browserResponse", "requestId": request_id, "ok": true, "result": result }),
        cx,
    );
}

pub(super) fn emit_err(
    emitter: &dyn BrowserEventEmitter,
    request_id: u64,
    error: BrowserCommandError,
    cx: &App,
) {
    emitter.push_event(
        json!({
            "type": "browserResponse",
            "requestId": request_id,
            "ok": false,
            "code": error.code,
            "error": error.message,
        }),
        cx,
    );
}
