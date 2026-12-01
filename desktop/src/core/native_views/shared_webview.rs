//! `SharedWebView` owns the app's single full-window transparent SvelteKit WebView (`Assembly/web/`).
//!
//! Never spawns a second shell WebView per tab: `HybridFrame` opens one `PassthroughSurface` registered with
//! `NativeViews` (which owns its `NativeViewId`, bounds placement, and teardown). Whenever the `.NET`
//! backend starts or restarts, `set_backend` injects `window.__BACKEND__` and dispatches
//! `assembly:backend-ready` so SvelteKit reconnects directly over WebSockets. Also shares the shell's
//! `HoleGeometry` with `BrowserHost` so visible embedded browser child WebViews cut through the shell beneath
//! floating SvelteKit overlays.

use std::rc::Rc;
use std::sync::{Arc, Mutex};

use futures_channel::mpsc::UnboundedSender;
use gpui_kit::*;

use super::native_view_id::NativeViewId;
use super::passthrough_surface::{HoleGeometry, HybridIpcMessage, LogicalRect, PassthroughSurface};
use super::views::NativeViews;
use super::web_bootstrap::backend_script;
use crate::core::socket::endpoint::Endpoint;

/// App-wide global holding the single hybrid WebView's identity, JS handle, cutout geometry, and latest endpoint.
#[derive(Default)]
pub struct SharedWebView {
    /// The `NativeViews` handle for the one shared WebView, once created.
    id: Option<NativeViewId>,
    /// UI-thread handle to the underlying `wry::WebView` for `evaluate_script` and focus handoff calls.
    /// Dropped in `close()` before the parent window is destroyed.
    webview: Option<Rc<wry::WebView>>,
    /// Shared pass-through cutout state (`#native-chat-slot`, active embedded browser viewport, and overlays).
    geometry: Option<Arc<Mutex<HoleGeometry>>>,
    /// Latest `.NET` backend port + token from `Launcher::start`'s ready callback.
    endpoint: Option<Endpoint>,
    #[cfg(target_os = "linux")]
    linux_shape: Option<super::linux_passthrough::LinuxShapeState>,
    /// Last initialization error when a native WebView could not be built (for example in headless tests).
    last_error: Option<SharedString>,
    /// Records pushed hybrid events in headless unit tests where no native WebView exists.
    #[cfg(test)]
    test_events: std::cell::RefCell<Vec<serde_json::Value>>,
}

impl Global for SharedWebView {}

impl SharedWebView {
    /// Records the `.NET` backend port and token, and pushes `window.__BACKEND__` into the live WebView if it is
    /// already running. Called from `main.rs` on every backend ready line (initial start and restarts).
    pub fn set_backend(endpoint: Endpoint, cx: &mut App) {
        let js = backend_script(&endpoint);
        let state = cx.default_global::<Self>();
        state.endpoint = Some(endpoint);
        if let Some(webview) = &state.webview {
            let _ = webview.evaluate_script(&js);
            Self::pump_events();
        }
    }

    /// Drains recorded hybrid events in headless unit tests.
    #[cfg(test)]
    pub fn take_test_events(cx: &mut App) -> Vec<serde_json::Value> {
        let state = cx.default_global::<Self>();
        std::mem::take(&mut *state.test_events.borrow_mut())
    }

    /// Re-injects the latest known `.NET` backend endpoint into the live WebView (used after SvelteKit mounts or
    /// reloads via Vite HMR so `window.__BACKEND__` is never lost).
    pub fn push_backend(cx: &App) {
        let Some(state) = cx.try_global::<Self>() else {
            return;
        };
        if let (Some(endpoint), Some(webview)) = (&state.endpoint, &state.webview) {
            let _ = webview.evaluate_script(&backend_script(endpoint));
            Self::pump_events();
        }
    }

    /// Pushes a typed JSON event from GPUIKit into the hosted SvelteKit workbench (`window.__assemblyHybridSync`).
    pub fn push_hybrid_event(payload: &serde_json::Value, cx: &App) {
        #[cfg(test)]
        if let Some(state) = cx.try_global::<Self>() {
            state.test_events.borrow_mut().push(payload.clone());
        }
        let Some(webview) = cx
            .try_global::<Self>()
            .and_then(|state| state.webview.as_ref())
        else {
            return;
        };
        let Ok(serialized) = serde_json::to_string(payload) else {
            return;
        };
        // Escape Unicode line separators that are valid JSON but break JS script evaluation.
        let safe = serialized
            .replace('\u{2028}', "\\u2028")
            .replace('\u{2029}', "\\u2029");
        let script = format!("window.__assemblyHybridSync?.({safe});");
        let _ = webview.evaluate_script(&script);
        Self::pump_events();
    }

    /// Opens the single shared WebView in full-window transparent pass-through mode (`HybridFrame`),
    /// forwarding SvelteKit's `window.ipc.postMessage(...)` slot/session/browser messages through `ipc_tx`.
    pub fn open_hybrid(
        ipc_tx: UnboundedSender<HybridIpcMessage>,
        window: &mut Window,
        cx: &mut App,
    ) -> Option<NativeViewId> {
        if let Some(id) = Self::id(cx) {
            return Some(id);
        }
        let endpoint = cx.default_global::<Self>().endpoint.clone();
        match PassthroughSurface::build(endpoint.as_ref(), ipc_tx, window, cx) {
            Ok(built) => {
                let id = cx
                    .default_global::<NativeViews>()
                    .open(Box::new(built.surface));
                let state = cx.default_global::<Self>();
                state.id = Some(id);
                state.webview = Some(built.webview);
                state.geometry = Some(built.geometry);
                #[cfg(target_os = "linux")]
                {
                    state.linux_shape = Some(built.linux_shape);
                }
                state.last_error = None;
                Some(id)
            }
            Err(error) => {
                eprintln!("[hybrid] SharedWebView::open_hybrid failed: {error}");
                cx.default_global::<Self>().last_error = Some(error.into());
                None
            }
        }
    }

    /// Updates the transparent cutout reserved for the currently visible embedded browser child WebView,
    /// keeping macOS hit-testing and Linux X11 XShape synchronized without touching `#native-chat-slot`.
    pub(super) fn set_browser_hole(rect: Option<LogicalRect>, cx: &App) {
        let Some(state) = cx.try_global::<Self>() else {
            return;
        };
        if let Some(geometry) = &state.geometry
            && let Ok(mut guard) = geometry.lock()
        {
            if guard.browser_hole == rect {
                return;
            }
            guard.browser_hole = rect;
        }
        #[cfg(target_os = "linux")]
        if let Some(webview) = &state.webview {
            super::linux_passthrough::raise_shell_window(webview);
            if let Some(shape) = &state.linux_shape {
                shape.apply(webview);
            }
        }
    }

    /// Raises the Linux shell X11 container window above newly created sibling browser child windows.
    #[cfg(target_os = "linux")]
    pub(super) fn raise_shell_above_children(cx: &App) {
        if let Some(webview) = cx
            .try_global::<Self>()
            .and_then(|state| state.webview.as_ref())
        {
            super::linux_passthrough::raise_shell_window(webview);
        }
    }

    /// Borrows the underlying shell `wry::WebView` for platform subview stacking inside `core/native_views/`.
    #[cfg(target_os = "macos")]
    pub(super) fn webview_ref(cx: &App) -> Option<&wry::WebView> {
        cx.try_global::<Self>()
            .and_then(|state| state.webview.as_deref())
    }

    /// Re-applies the Linux X11 visual + input shape cutout after a SvelteKit slot/occluder IPC update.
    pub fn sync_shape(cx: &App) {
        #[cfg(target_os = "linux")]
        if let Some(state) = cx.try_global::<Self>()
            && let (Some(shape), Some(webview)) = (&state.linux_shape, &state.webview)
        {
            shape.apply(webview);
        }
        #[cfg(not(target_os = "linux"))]
        let _ = cx;
    }

    /// Pumps pending GTK/WebKitGTK main-context events on Linux (no-op on other platforms).
    pub fn pump_events() {
        #[cfg(target_os = "linux")]
        super::linux_passthrough::pump_events();
    }

    /// Moves keyboard focus into the hosted `WKWebView` / WebKitGTK shell when SvelteKit receives a click while
    /// GPUI Chat or Files held focus (no-op if the WebView or one of its `<input>` descendants already holds focus).
    pub fn focus_webview(cx: &App) {
        let Some(state) = cx.try_global::<Self>() else {
            return;
        };
        let Some(webview) = state.webview.as_ref() else {
            return;
        };
        #[cfg(target_os = "linux")]
        if let Some(shape) = state.linux_shape.as_ref() {
            shape.focus_webview(webview);
            return;
        }
        super::passthrough_surface::focus_webview(webview);
    }

    /// Returns keyboard focus from the `WKWebView` / WebKitGTK shell back to the parent GPUI window (for example
    /// when the user clicks into native GPUIKit Chat or Files after interacting with SvelteKit).
    pub fn focus_parent(cx: &App) {
        let Some(state) = cx.try_global::<Self>() else {
            return;
        };
        let Some(webview) = state.webview.as_ref() else {
            return;
        };
        #[cfg(target_os = "linux")]
        {
            if let Some(shape) = state.linux_shape.as_ref()
                && shape.parent_xid().is_some()
            {
                shape.focus_parent(webview);
            } else {
                let _ = webview.focus_parent();
                super::linux_passthrough::pump_events();
            }
        }
        #[cfg(not(target_os = "linux"))]
        {
            let _ = webview.focus_parent();
        }
    }

    /// Returns the single shared WebView's `NativeViewId` once created.
    pub fn id(cx: &App) -> Option<NativeViewId> {
        cx.try_global::<Self>().and_then(|state| state.id)
    }

    /// Releases the single shared WebView and drops its native handle before window teardown.
    pub fn close(cx: &mut App) {
        let id = cx.try_global::<Self>().and_then(|state| state.id);
        if cx.has_global::<Self>() {
            let state = cx.global_mut::<Self>();
            // Drop the `wry::WebView` clone before releasing the owning surface so native teardown runs immediately.
            state.webview = None;
            state.geometry = None;
            #[cfg(target_os = "linux")]
            {
                state.linux_shape = None;
            }
            state.id = None;
        }
        if let Some(id) = id {
            NativeViews::close(id, cx);
        }
    }
}
