//! Platform child-WebView surface trait and `lb-wry` implementation for embedded browser tabs.
//!
//! Called by `browser/host.rs` and `browser/host_inspect.rs`. Delegates OS-specific WebKitGTK and AppKit
//! operations (snapshot PNG encoding, history, leak-free close, and macOS subview stacking) to `surface_platform.rs`.

use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};

use futures_channel::mpsc::UnboundedSender;
use futures_channel::oneshot;
use gpui_kit::{App, Window};
use wry::{PageLoadEvent, WebViewBuilder};

use super::inspector_script::BROWSER_INSPECTOR_SCRIPT;
use super::protocol::{BrowserBounds, BrowserCommandError, BrowserErrorCode, BrowserTabInput};
use super::surface_platform;
use super::validation::{clamp_browser_bounds, normalize_browser_url};

/// Encoded PNG viewport snapshot `(bytes, width, height)` or a platform capture error message.
pub(super) type SnapshotPayload = Result<(Vec<u8>, u32, u32), String>;

/// Oneshot channel delivering one asynchronous viewport snapshot back to `BrowserHost`.
pub(super) type SnapshotReceiver = oneshot::Receiver<SnapshotPayload>;

/// Load lifecycle phase reported by the native WebView engine.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum BrowserLoadPhase {
    Started,
    Finished,
}

/// Asynchronous signals pushed from native WebView callbacks back to `BrowserHost` on the UI thread.
#[derive(Debug, Clone)]
pub(super) enum BrowserSurfaceEvent {
    PageLoad {
        workspace_id: String,
        tab_id: String,
        generation: u64,
        phase: BrowserLoadPhase,
        url: String,
    },
    TitleChanged {
        workspace_id: String,
        tab_id: String,
        generation: u64,
        title: String,
    },
}

/// Narrow native browser surface seam so tests can plug in a headless fake without starting GTK or AppKit.
pub(super) trait BrowserSurface {
    fn set_bounds(&mut self, bounds: BrowserBounds) -> Result<(), BrowserCommandError>;
    fn show(&mut self) -> Result<(), BrowserCommandError>;
    fn hide(&mut self) -> Result<(), BrowserCommandError>;
    fn close(&mut self) -> Result<(), BrowserCommandError>;
    fn navigate(&mut self, url: &str, generation: u64) -> Result<(), BrowserCommandError>;
    fn reload(&mut self) -> Result<(), BrowserCommandError>;
    fn go_back(&mut self) -> Result<(), BrowserCommandError>;
    fn go_forward(&mut self) -> Result<(), BrowserCommandError>;
    fn history_state(&self) -> Option<(bool, bool)> {
        None
    }
    fn eval(&self, script: &str) -> Result<(), BrowserCommandError>;
    fn eval_with_callback(
        &self,
        script: &str,
    ) -> Result<oneshot::Receiver<String>, BrowserCommandError>;
    fn snapshot(&self) -> Result<SnapshotReceiver, BrowserCommandError>;
    fn open_devtools(&self) -> Result<(), BrowserCommandError>;
}

/// Factory creating one native browser surface per `(workspace_id, tab_id)`.
pub(super) trait BrowserSurfaceFactory {
    fn create(
        &self,
        input: &BrowserTabInput,
        initial_url: Option<&str>,
        events: UnboundedSender<BrowserSurfaceEvent>,
        window: &mut Window,
        cx: &App,
    ) -> Result<Box<dyn BrowserSurface>, BrowserCommandError>;
}

/// Production factory building real `lb-wry` child WebViews stacked below `SharedWebView`.
pub(super) struct WryBrowserSurfaceFactory;

impl BrowserSurfaceFactory for WryBrowserSurfaceFactory {
    fn create(
        &self,
        input: &BrowserTabInput,
        initial_url: Option<&str>,
        events: UnboundedSender<BrowserSurfaceEvent>,
        window: &mut Window,
        cx: &App,
    ) -> Result<Box<dyn BrowserSurface>, BrowserCommandError> {
        let surface = WryBrowserSurface::build(input, initial_url, events, window, cx)?;
        Ok(Box::new(surface))
    }
}

/// Real child `wry::WebView` owned by one embedded browser tab.
struct WryBrowserSurface {
    /// Held in `Option` so `close()` explicitly drops the OS view and frees its web process immediately.
    webview: Option<wry::WebView>,
    /// Shared with WebKit callbacks so stale loads from an older navigation generation are ignored.
    navigation_generation: Arc<AtomicU64>,
    /// Deferred local `file://` URL loaded once measured panel bounds arrive on macOS.
    pending_initial_url: Option<String>,
    /// True once `BrowserPanel` has delivered measured window-space bounds via `set_bounds`.
    placed: bool,
    /// True when `show()` arrived before first measured bounds; honored immediately on first `set_bounds`.
    pending_show: bool,
}

impl WryBrowserSurface {
    fn build(
        input: &BrowserTabInput,
        initial_url: Option<&str>,
        events: UnboundedSender<BrowserSurfaceEvent>,
        window: &mut Window,
        cx: &App,
    ) -> Result<Self, BrowserCommandError> {
        let effective_initial = initial_url.unwrap_or("about:blank");
        let deferred_file_url = (cfg!(target_os = "macos")
            && effective_initial.starts_with("file://"))
        .then(|| effective_initial.to_string());
        let builder_url = if deferred_file_url.is_some() {
            "about:blank"
        } else {
            effective_initial
        };
        let has_initial_bounds = input.bounds.is_some();
        let bounds = input
            .bounds
            .map(clamp_browser_bounds)
            .transpose()?
            .unwrap_or(BrowserBounds {
                x: 0.0,
                y: 0.0,
                width: 1.0,
                height: 1.0,
            });
        let navigation_generation = Arc::new(AtomicU64::new(input.generation));
        let load_gen = navigation_generation.clone();
        let title_gen = navigation_generation.clone();
        let load_tx = events.clone();
        let title_tx = events;
        let load_ws = input.workspace_id.clone();
        let load_tab = input.tab_id.clone();
        let title_ws = input.workspace_id.clone();
        let title_tab = input.tab_id.clone();

        let builder = WebViewBuilder::new()
            .with_bounds(to_wry_rect(bounds))
            .with_visible(false)
            .with_devtools(cfg!(debug_assertions))
            .with_initialization_script(BROWSER_INSPECTOR_SCRIPT)
            .with_navigation_handler(|url| normalize_browser_url(&url, true).is_ok())
            .with_on_page_load_handler(move |event, url| {
                let phase = match event {
                    PageLoadEvent::Started => BrowserLoadPhase::Started,
                    PageLoadEvent::Finished => BrowserLoadPhase::Finished,
                };
                let _ = load_tx.unbounded_send(BrowserSurfaceEvent::PageLoad {
                    workspace_id: load_ws.clone(),
                    tab_id: load_tab.clone(),
                    generation: load_gen.load(Ordering::Acquire),
                    phase,
                    url,
                });
            })
            .with_document_title_changed_handler(move |title| {
                let _ = title_tx.unbounded_send(BrowserSurfaceEvent::TitleChanged {
                    workspace_id: title_ws.clone(),
                    tab_id: title_tab.clone(),
                    generation: title_gen.load(Ordering::Acquire),
                    title,
                });
            })
            .with_url(builder_url);

        let webview = surface_platform::build_child_webview(builder, window, cx)?;
        let mut pending_initial_url = deferred_file_url;
        if has_initial_bounds && let Some(file_url) = pending_initial_url.take() {
            surface_platform::load_url(&webview, &file_url)?;
        }
        Ok(Self {
            webview: Some(webview),
            navigation_generation,
            pending_initial_url,
            placed: has_initial_bounds,
            pending_show: false,
        })
    }

    fn require_webview(&self) -> Result<&wry::WebView, BrowserCommandError> {
        self.webview.as_ref().ok_or_else(|| {
            BrowserCommandError::new(
                BrowserErrorCode::UnknownTab,
                "The native browser view has already closed",
            )
        })
    }
}

impl BrowserSurface for WryBrowserSurface {
    fn set_bounds(&mut self, bounds: BrowserBounds) -> Result<(), BrowserCommandError> {
        surface_platform::set_bounds(self.require_webview()?, bounds)?;
        self.placed = true;
        if let Some(url) = self.pending_initial_url.take() {
            surface_platform::load_url(self.require_webview()?, &url)?;
        }
        if self.pending_show {
            self.pending_show = false;
            self.show()?;
        }
        Ok(())
    }

    fn show(&mut self) -> Result<(), BrowserCommandError> {
        if !self.placed {
            self.pending_show = true;
            return Ok(());
        }
        let webview = self.require_webview()?;
        surface_platform::set_visible(webview, true)
    }

    fn hide(&mut self) -> Result<(), BrowserCommandError> {
        self.pending_show = false;
        let webview = self.require_webview()?;
        surface_platform::set_visible(webview, false)
    }

    fn close(&mut self) -> Result<(), BrowserCommandError> {
        self.pending_show = false;
        let Some(webview) = self.webview.take() else {
            return Ok(());
        };
        let _ = webview.evaluate_script("window.__assemblyBrowserInspector?.cancel?.();");
        surface_platform::prepare_close(&webview);
        let _ = webview.set_visible(false);
        drop(webview);
        surface_platform::pump_after_close();
        Ok(())
    }

    fn navigate(&mut self, url: &str, generation: u64) -> Result<(), BrowserCommandError> {
        let previous = self
            .navigation_generation
            .swap(generation, Ordering::AcqRel);
        let webview = self.require_webview()?;
        if let Err(error) = surface_platform::load_url(webview, url) {
            self.navigation_generation
                .store(previous, Ordering::Release);
            return Err(error);
        }
        Ok(())
    }

    fn reload(&mut self) -> Result<(), BrowserCommandError> {
        let webview = self.require_webview()?;
        webview.reload().map_err(native_error)?;
        surface_platform::pump_after_close();
        Ok(())
    }

    fn go_back(&mut self) -> Result<(), BrowserCommandError> {
        let webview = self.require_webview()?;
        surface_platform::go_back(webview)
    }

    fn go_forward(&mut self) -> Result<(), BrowserCommandError> {
        let webview = self.require_webview()?;
        surface_platform::go_forward(webview)
    }

    fn history_state(&self) -> Option<(bool, bool)> {
        surface_platform::history_state(self.webview.as_ref()?)
    }

    fn eval(&self, script: &str) -> Result<(), BrowserCommandError> {
        let webview = self.require_webview()?;
        webview.evaluate_script(script).map_err(native_error)?;
        surface_platform::pump_after_close();
        Ok(())
    }

    fn eval_with_callback(
        &self,
        script: &str,
    ) -> Result<oneshot::Receiver<String>, BrowserCommandError> {
        let webview = self.require_webview()?;
        let (tx, rx) = oneshot::channel();
        let slot = std::sync::Mutex::new(Some(tx));
        webview
            .evaluate_script_with_callback(script, move |value| {
                if let Ok(mut guard) = slot.lock()
                    && let Some(sender) = guard.take()
                {
                    let _ = sender.send(value);
                }
            })
            .map_err(native_error)?;
        surface_platform::pump_after_close();
        Ok(rx)
    }

    fn snapshot(&self) -> Result<SnapshotReceiver, BrowserCommandError> {
        let webview = self.require_webview()?;
        surface_platform::snapshot(webview)
    }

    fn open_devtools(&self) -> Result<(), BrowserCommandError> {
        let webview = self.require_webview()?;
        #[cfg(debug_assertions)]
        {
            webview.open_devtools();
            surface_platform::pump_after_close();
            Ok(())
        }
        #[cfg(not(debug_assertions))]
        {
            let _ = webview;
            Err(BrowserCommandError::new(
                BrowserErrorCode::Unsupported,
                "Browser devtools are available only in debug builds",
            ))
        }
    }
}

impl Drop for WryBrowserSurface {
    fn drop(&mut self) {
        let _ = self.close();
    }
}

pub(super) fn to_wry_rect(bounds: BrowserBounds) -> wry::Rect {
    wry::Rect {
        position: wry::dpi::LogicalPosition::new(bounds.x, bounds.y).into(),
        size: wry::dpi::LogicalSize::new(bounds.width.max(1.0), bounds.height.max(1.0)).into(),
    }
}

pub(super) fn native_error(error: impl std::fmt::Display) -> BrowserCommandError {
    BrowserCommandError::new(BrowserErrorCode::Native, error.to_string())
}
