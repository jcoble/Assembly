//! `PassthroughSurface` hosts a full-window transparent `WKWebView` directly above `GPUIView` on macOS while passing
//! mouse, drag, hover, and scroll hit-testing inside the unoccluded Chat slot rectangle straight down to GPUI
//! (`SessionPane`) underneath.
//!
//! Why it mounts `wry::WebView` directly inside our own `AssemblyPassthroughSurfaceView` container instead of going
//! through `gpui-fast`'s `WindowCompositionState::platform_surfaces`:
//! - `gpui-fast`'s `composition::hit_test` intentionally breaks hit-testing for GPUI base views whenever a registered
//!   native surface covers `(x, y)` (assuming opaque native content).
//! - Here the full-window `WKWebView` is transparent over `#native-chat-slot` and wants clicks/scrolls in that hole
//!   to reach GPUI's `SessionPane` natively, while keeping ALL SvelteKit chrome, Editor, Git, AND floating SvelteKit
//!   dropdowns/modals/dimmed backdrops drawn natively ON TOP of live GPUI Chat with zero blank-hole hiding.
//! - GPUI still runs on `gpui-fast` (retained layout/paint caching for smooth spinners, shimmers, and low Chat RAM).

use std::rc::Rc;
use std::sync::{Arc, Mutex};

use futures_channel::mpsc::UnboundedSender;
use gpui_kit::component::ActiveTheme as _;
use gpui_kit::*;
use serde::Deserialize;
use wry::WebViewBuilder;

use super::browser::BrowserCommand;
use super::native_surface::NativeSurface;
#[cfg(not(debug_assertions))]
use super::web_bootstrap::{APP_SCHEME, serve_embedded_asset};
use super::web_bootstrap::{hybrid_url, init_script};
use crate::core::socket::endpoint::Endpoint;

/// A rectangle in top-left window logical pixels (matching CSS `getBoundingClientRect()`).
#[derive(Clone, Copy, Debug, PartialEq, Deserialize)]
pub struct LogicalRect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl LogicalRect {
    /// True when logical window point `(px, py)` falls inside this non-empty rectangle.
    #[cfg_attr(not(target_os = "macos"), allow(dead_code))]
    pub fn contains(&self, px: f64, py: f64) -> bool {
        self.width > 0.0
            && self.height > 0.0
            && px >= self.x
            && px < self.x + self.width
            && py >= self.y
            && py < self.y + self.height
    }

    /// Converts to GPUI window-relative `Bounds<Pixels>`.
    pub fn to_gpui_bounds(self) -> Bounds<Pixels> {
        Bounds::new(
            point(px(self.x as f32), px(self.y as f32)),
            size(px(self.width as f32), px(self.height as f32)),
        )
    }
}

/// Live hit-test pass-through state shared between the SvelteKit IPC handler, `BrowserHost`, and macOS `hitTest:`.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct HoleGeometry {
    /// The transparent Chat slot rectangle; `None` when a non-Chat SvelteKit view covers the center.
    pub hole: Option<LogicalRect>,
    /// The transparent native Files slot rectangle; `None` when the Files tab is hidden or closed.
    pub files_hole: Option<LogicalRect>,
    /// The active visible embedded browser viewport rectangle; `None` when no native browser tab is visible.
    pub browser_hole: Option<LogicalRect>,
    /// Floating SvelteKit popups, menus, dialogs, or modal backdrops that must intercept clicks over Chat, Files, and Browser.
    pub occluders: Vec<LogicalRect>,
    /// Empty top-bar window-drag strips (`[data-window-drag-region]`) that pass clicks straight through
    /// to GPUI's native macOS titlebar drag handler for zero-lag window movement and double-click zoom.
    pub drag_rects: Vec<LogicalRect>,
}

impl HoleGeometry {
    /// True when a pointer at window top-left logical `(x, y)` should pass through the transparent
    /// `WKWebView` directly to GPUI Chat, GPUI Files, an underlying embedded browser child view, or a titlebar drag strip.
    #[cfg_attr(not(target_os = "macos"), allow(dead_code))]
    pub fn passes_through(&self, x: f64, y: f64) -> bool {
        let in_hole = self.hole.is_some_and(|hole| hole.contains(x, y));
        let in_files = self.files_hole.is_some_and(|hole| hole.contains(x, y));
        let in_browser = self.browser_hole.is_some_and(|hole| hole.contains(x, y));
        let in_drag = self.drag_rects.iter().any(|rect| rect.contains(x, y));
        (in_hole || in_files || in_browser || in_drag)
            && !self.occluders.iter().any(|rect| rect.contains(x, y))
    }
}

/// Messages posted from the SvelteKit hybrid shell via `window.ipc.postMessage(JSON.stringify(...))`.
#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(tag = "t", rename_all = "snake_case")]
pub enum HybridIpcMessage {
    /// Updates the transparent Chat and Files slot bounds, floating SvelteKit overlays, and top-bar drag strips.
    Slot {
        hole: Option<LogicalRect>,
        #[serde(default)]
        files_hole: Option<LogicalRect>,
        #[serde(default)]
        occluders: Vec<LogicalRect>,
        #[serde(default)]
        drag_rects: Vec<LogicalRect>,
    },
    /// Tells native GPUIKit `SessionPane` to open the session picked in SvelteKit's sidebar.
    SelectSession {
        id: String,
        #[serde(default)]
        machine: Option<String>,
    },
    /// Updates the active session or folder-view target displayed in native GPUIKit `HybridFilesPane`.
    SetFilesTarget {
        #[serde(default)]
        session_id: Option<String>,
        #[serde(default)]
        machine: Option<String>,
        #[serde(default)]
        checkout_root: Option<String>,
        #[serde(default)]
        folder_view_id: Option<String>,
        #[serde(default)]
        read_only_reason: Option<String>,
    },
    /// Focuses the native GPUIKit Files filter input (e.g. from the top-bar shortcut).
    FocusFilesFilter,
    /// Refreshes the native GPUIKit Files tree after SvelteKit edits a file or changes git state.
    RefreshFiles,
    /// Executes a file action triggered from SvelteKit's `[data-occludes-chat]` context menu or confirmation dialog.
    FilesCommand {
        action: String,
        #[serde(default)]
        path: Option<String>,
        #[serde(default)]
        destination: Option<String>,
    },
    /// Opens the native GPUIKit `NewSessionForm` draft composer inside `#native-chat-slot`.
    NewSession,
    /// Sent by SvelteKit on mount/HMR reload when `window.__BACKEND__` needs to be pushed again.
    Ready,
    /// Moves native keyboard focus (`NSWindow.firstResponder`) into `WKWebView` when the user clicks
    /// SvelteKit chrome while GPUI Chat held focus, so `Escape` and shortcuts reach the web side.
    FocusWeb,
    /// Opens an `http://` or `https://` URL in the user's system browser through GPUI's `OpenUrl` handler.
    OpenExternalUrl { url: String },
    /// Drives the native embedded browser host (`BrowserHost`) and receives a matching `browserResponse` reply.
    BrowserCommand {
        request_id: u64,
        command: BrowserCommand,
    },
}

/// True only for plain `http://` and `https://` web addresses without control characters or whitespace.
/// Prevents SvelteKit IPC messages from launching arbitrary OS URL schemes (such as `file:` or `javascript:`).
pub(crate) fn is_allowed_external_url(url: &str) -> bool {
    crate::core::intents::open_url::is_web_page(url)
}

/// Built hybrid surface + shared handles handed back to `SharedWebView`.
pub(super) struct BuiltPassthrough {
    pub(super) surface: PassthroughSurface,
    pub(super) webview: Rc<wry::WebView>,
    /// Shared cutout geometry mutated by SvelteKit `Slot` IPC and `BrowserHost::sync_browser_hole`.
    pub(super) geometry: Arc<Mutex<HoleGeometry>>,
    #[cfg(target_os = "linux")]
    pub(super) linux_shape: super::linux_passthrough::LinuxShapeState,
}

/// Full-window transparent `wry::WebView` with selective hit-test pass-through for the Chat hole.
pub(super) struct PassthroughSurface {
    webview: Rc<wry::WebView>,
    #[cfg(target_os = "macos")]
    mac_host: Option<macos_hit_test::PassthroughContainer>,
    #[cfg(target_os = "linux")]
    linux_shape: super::linux_passthrough::LinuxShapeState,
}

impl PassthroughSurface {
    /// Builds the full-window transparent `wry::WebView` directly as a child of `window` (bypassing `gpui-fast`'s
    /// opaque native-surface hitbox blocker), mounts it inside our `AssemblyPassthroughSurfaceView` container on
    /// macOS (or X11 XShape cutout host on Linux), and wires `window.ipc.postMessage(...)` to update `HoleGeometry`
    /// synchronously.
    pub(super) fn build(
        endpoint: Option<&Endpoint>,
        ipc_tx: UnboundedSender<HybridIpcMessage>,
        window: &mut Window,
        cx: &mut App,
    ) -> Result<BuiltPassthrough, String> {
        let geometry = Arc::new(Mutex::new(HoleGeometry::default()));
        let ipc_geometry = geometry.clone();

        let mut builder = WebViewBuilder::new().with_transparent(true);
        let bootstrap = init_script(endpoint);
        if !bootstrap.is_empty() {
            builder = builder.with_initialization_script(bootstrap);
        }

        #[cfg(not(debug_assertions))]
        {
            builder = builder.with_custom_protocol(APP_SCHEME.to_owned(), |_id, request| {
                serve_embedded_asset(request.uri().path())
            });
        }

        builder = builder.with_ipc_handler(move |request| {
            let Ok(message) = serde_json::from_str::<HybridIpcMessage>(request.body()) else {
                return;
            };
            // Update `hitTest:` state synchronously so popups, drag strips, and resizes take effect immediately.
            if let HybridIpcMessage::Slot {
                hole,
                files_hole,
                occluders,
                drag_rects,
            } = &message
                && let Ok(mut guard) = ipc_geometry.lock()
            {
                if debug_enabled() {
                    eprintln!(
                        "[hybrid] slot update: hole={hole:?} files_hole={files_hole:?} occluders={occluders:?} drag_rects={drag_rects:?}"
                    );
                }
                guard.hole = *hole;
                guard.files_hole = *files_hole;
                guard.occluders = occluders.clone();
                guard.drag_rects = drag_rects.clone();
            }
            let _ = ipc_tx.unbounded_send(message);
        });

        builder = builder.with_url(hybrid_url());

        #[cfg(target_os = "linux")]
        let parent_xid = super::linux_passthrough::parent_x11_window_id(window);
        #[cfg(target_os = "linux")]
        let raw = super::linux_passthrough::build_webview(builder, window)?;
        #[cfg(not(target_os = "linux"))]
        let raw = builder
            .build_as_child(&*window)
            .map_err(|error| error.to_string())?;
        let webview = Rc::new(raw);
        let is_dark = cx.theme().is_dark();

        #[cfg(target_os = "macos")]
        let mac_host = macos_hit_test::mount(&webview, geometry.clone(), is_dark);

        #[cfg(target_os = "linux")]
        let linux_shape = {
            let state = super::linux_passthrough::LinuxShapeState::new(geometry.clone());
            state.set_parent_xid(parent_xid);
            state
        };

        #[cfg(not(target_os = "macos"))]
        {
            let _ = is_dark;
            let _ = webview.set_visible(false);
            let _ = webview.set_bounds(wry::Rect::default());
        }

        Ok(BuiltPassthrough {
            surface: Self {
                webview: webview.clone(),
                #[cfg(target_os = "macos")]
                mac_host,
                #[cfg(target_os = "linux")]
                linux_shape: linux_shape.clone(),
            },
            webview,
            geometry,
            #[cfg(target_os = "linux")]
            linux_shape,
        })
    }
}

impl NativeSurface for PassthroughSurface {
    fn place(&mut self, frame: Option<Bounds<Pixels>>) {
        #[cfg(target_os = "macos")]
        if let Some(host) = &self.mac_host {
            host.place(&self.webview, frame);
            return;
        }

        match frame {
            Some(bounds) => {
                let rect = wry::Rect {
                    position: wry::dpi::LogicalPosition::new(
                        f64::from(bounds.origin.x),
                        f64::from(bounds.origin.y),
                    )
                    .into(),
                    size: wry::dpi::LogicalSize::new(
                        f64::from(bounds.size.width),
                        f64::from(bounds.size.height),
                    )
                    .into(),
                };
                let _ = self.webview.set_bounds(rect);
                let _ = self.webview.set_visible(true);
                #[cfg(target_os = "linux")]
                {
                    let w = f64::from(bounds.size.width).round() as i32;
                    let h = f64::from(bounds.size.height).round() as i32;
                    self.linux_shape.set_size(Some((w, h)));
                    self.linux_shape.apply(&self.webview);
                }
            }
            None => {
                #[cfg(target_os = "linux")]
                self.linux_shape.set_size(None);
                let _ = self.webview.set_visible(false);
                let _ = self.webview.set_bounds(wry::Rect::default());
            }
        }
    }

    fn composites_under_overlays(&self) -> bool {
        true
    }

    #[cfg_attr(not(target_os = "macos"), allow(unused_mut))]
    fn release(mut self: Box<Self>) {
        #[cfg(target_os = "macos")]
        if let Some(host) = self.mac_host.take() {
            host.release(&self.webview);
        }
        let _ = self.webview.set_visible(false);
    }
}

/// Gives keyboard focus to the hosted `WebView` unless it (or a descendant input) already owns focus.
pub(super) fn focus_webview(webview: &wry::WebView) {
    #[cfg(target_os = "macos")]
    macos_hit_test::focus_webview(webview);
    #[cfg(target_os = "linux")]
    super::linux_passthrough::focus_webview_window_untracked(webview);
    #[cfg(not(any(target_os = "macos", target_os = "linux")))]
    {
        let _ = webview.focus();
    }
}

/// Mounts an embedded browser child `WKWebView` directly on `GPUIView` below the shell `PassthroughContainer`
/// so SvelteKit menus, popovers, and drag shields always composite above the live web page on macOS.
#[cfg(target_os = "macos")]
pub(super) fn mount_browser_below_shell(browser_webview: &wry::WebView, cx: &App) {
    if let Some(shell) = super::shared_webview::SharedWebView::webview_ref(cx) {
        macos_hit_test::mount_browser_below_shell(shell, browser_webview);
    }
}

fn debug_enabled() -> bool {
    std::env::var("ASSEMBLY_HYBRID_DEBUG")
        .ok()
        .is_some_and(|v| matches!(v.trim(), "1" | "true" | "TRUE" | "yes"))
}

#[cfg(target_os = "macos")]
mod macos_hit_test {
    //! macOS AppKit container `NSView` (`AssemblyPassthroughSurfaceView`) hosting the transparent `WKWebView` as a
    //! direct subview of `GPUIView`. Because it is not registered in `gpui-fast`'s `WindowCompositionState`, GPUI
    //! hit-tests `SessionPane` normally whenever `hitTest:` returns `nil` for points inside the unoccluded Chat hole.

    use std::collections::HashMap;
    use std::ptr;
    use std::sync::{Arc, Mutex, OnceLock};

    use gpui_kit::{Bounds, Pixels};
    use objc2::rc::Retained;
    use objc2::runtime::{AnyClass, AnyObject, Bool, ClassBuilder, Sel};
    use objc2::{class, msg_send, sel};
    use objc2_app_kit::{
        NSAppearance, NSAppearanceCustomization as _, NSAppearanceNameAqua,
        NSAppearanceNameDarkAqua, NSView,
    };
    use objc2_foundation::{NSNumber, NSPoint, NSRect, NSSize, ns_string};
    use wry::WebViewExtMacOS as _;

    use super::HoleGeometry;

    type Id = *mut AnyObject;

    static REGISTRY: OnceLock<Mutex<HashMap<usize, Arc<Mutex<HoleGeometry>>>>> = OnceLock::new();

    fn registry() -> &'static Mutex<HashMap<usize, Arc<Mutex<HoleGeometry>>>> {
        REGISTRY.get_or_init(|| Mutex::new(HashMap::new()))
    }

    fn passthrough_class() -> &'static AnyClass {
        static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
        CLASS.get_or_init(|| {
            if let Some(existing) = AnyClass::get(c"AssemblyPassthroughSurfaceView") {
                return existing;
            }
            let mut decl = ClassBuilder::new(c"AssemblyPassthroughSurfaceView", class!(NSView))
                .expect("register AssemblyPassthroughSurfaceView");
            unsafe {
                decl.add_method(
                    sel!(hitTest:),
                    passthrough_hit_test as extern "C" fn(_, Sel, NSPoint) -> Id,
                );
            }
            decl.register()
        })
    }

    extern "C" fn passthrough_hit_test(this: &AnyObject, _: Sel, point: NSPoint) -> Id {
        let key = this as *const AnyObject as usize;
        let geometry = registry()
            .lock()
            .ok()
            .and_then(|map| map.get(&key).cloned());

        if let Some(geometry) = geometry {
            let (px, py) = unsafe {
                let parent: Id = msg_send![this, superview];
                let local: NSPoint = if parent.is_null() {
                    point
                } else {
                    msg_send![this, convertPoint: point, fromView: parent]
                };
                let bounds: NSRect = msg_send![this, bounds];
                let flipped: Bool = msg_send![this, isFlipped];
                let y = if flipped.as_bool() {
                    local.y
                } else {
                    bounds.size.height - local.y
                };
                (local.x, y)
            };

            let pass = geometry
                .lock()
                .is_ok_and(|state| state.passes_through(px, py));
            if super::debug_enabled() {
                eprintln!(
                    "[hybrid] hitTest px={px:.1} py={py:.1} -> {}",
                    if pass { "PASS(GPUI)" } else { "WEBVIEW" }
                );
            }
            if pass {
                // Returning `nil` lets AppKit fall straight through to `GPUIView` (`SessionPane`) underneath.
                return ptr::null_mut();
            }
        }

        unsafe { msg_send![super(this, class!(NSView)), hitTest: point] }
    }

    pub(super) struct PassthroughContainer {
        container: Retained<NSView>,
        gpui_view: Retained<NSView>,
    }

    impl PassthroughContainer {
        pub(super) fn place(&self, webview: &wry::WebView, frame: Option<Bounds<Pixels>>) {
            let wk = webview.webview();
            unsafe {
                match frame {
                    Some(bounds) => {
                        let parent_bounds: NSRect = msg_send![&*self.gpui_view, bounds];
                        let w = f64::from(bounds.size.width);
                        let h = f64::from(bounds.size.height);
                        let x = f64::from(bounds.origin.x);
                        let y = parent_bounds.size.height - f64::from(bounds.origin.y) - h;
                        let container_frame = NSRect::new(NSPoint::new(x, y), NSSize::new(w, h));
                        let child_frame = NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(w, h));
                        let _: () = msg_send![&*self.container, setFrame: container_frame];
                        let _: () = msg_send![&*wk, setFrame: child_frame];
                        let _: () = msg_send![&*self.container, setHidden: Bool::NO];
                        let _: () = msg_send![&*wk, setHidden: Bool::NO];
                    }
                    None => {
                        let zero = NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(0.0, 0.0));
                        let _: () = msg_send![&*self.container, setHidden: Bool::YES];
                        let _: () = msg_send![&*wk, setHidden: Bool::YES];
                        let _: () = msg_send![&*self.container, setFrame: zero];
                        let _: () = msg_send![&*wk, setFrame: zero];
                    }
                }
            }
        }

        pub(super) fn release(self, webview: &wry::WebView) {
            let key = (&*self.container as *const NSView) as usize;
            if let Ok(mut map) = registry().lock() {
                map.remove(&key);
            }
            let wk = webview.webview();
            unsafe {
                let _: () = msg_send![&*wk, removeFromSuperview];
                let _: () = msg_send![&*self.container, removeFromSuperview];
            }
        }
    }

    pub(super) fn focus_webview(webview: &wry::WebView) {
        let wk = webview.webview();
        unsafe {
            let window: Id = msg_send![&*wk, window];
            if window.is_null() {
                return;
            }
            let responder: Id = msg_send![window, firstResponder];
            let already_in_web = !responder.is_null() && {
                let is_view: Bool = msg_send![responder, isKindOfClass: class!(NSView)];
                if is_view.as_bool() {
                    let descendant: Bool = msg_send![responder, isDescendantOf: &*wk];
                    descendant.as_bool()
                } else {
                    false
                }
            };
            if !already_in_web {
                let _: Bool = msg_send![window, makeFirstResponder: &*wk];
            }
        }
    }

    pub(super) fn mount(
        webview: &wry::WebView,
        geometry: Arc<Mutex<HoleGeometry>>,
        is_dark: bool,
    ) -> Option<PassthroughContainer> {
        let wk = webview.webview();
        unsafe {
            // Ensure WKWebView itself paints no opaque background behind transparent HTML regions.
            let no = NSNumber::new_bool(false);
            let _: () = msg_send![&*wk, setValue: &*no, forKey: ns_string!("drawsBackground")];

            let appearance_name = if is_dark {
                NSAppearanceNameDarkAqua
            } else {
                NSAppearanceNameAqua
            };
            let appearance = NSAppearance::appearanceNamed(appearance_name);
            wk.setAppearance(appearance.as_deref());

            let Some(gpui_view) = wk.superview() else {
                eprintln!("[hybrid] mount failed: WKWebView has no GPUIView superview");
                return None;
            };

            let cls = passthrough_class();
            let raw_container: Id = msg_send![cls, alloc];
            let zero = NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(0.0, 0.0));
            let raw_container: Id = msg_send![raw_container, initWithFrame: zero];
            let container = Retained::from_raw(raw_container.cast::<NSView>())?;
            let _: () = msg_send![&*container, setWantsLayer: Bool::YES];
            let _: () = msg_send![&*container, setHidden: Bool::YES];

            let key = (&*container as *const NSView) as usize;
            if let Ok(mut map) = registry().lock() {
                map.insert(key, geometry);
            }

            // Mount container directly on GPUIView and reparent WKWebView inside it.
            gpui_view.addSubview(&container);
            container.addSubview(&wk);

            if super::debug_enabled() {
                eprintln!(
                    "[hybrid] mounted direct PassthroughContainer={key:#x} on GPUIView={:#x}",
                    (&*gpui_view as *const NSView) as usize
                );
            }

            Some(PassthroughContainer {
                container,
                gpui_view,
            })
        }
    }

    pub(super) fn mount_browser_below_shell(shell: &wry::WebView, browser: &wry::WebView) {
        let shell_wk = shell.webview();
        let browser_wk = browser.webview();
        unsafe {
            let Some(container) = shell_wk.superview() else {
                return;
            };
            let Some(gpui_view) = container.superview() else {
                return;
            };
            // `-1` is `NSWindowBelow`, placing the embedded browser directly beneath the transparent SvelteKit shell.
            let _: () = msg_send![&*browser_wk, setHidden: Bool::YES];
            let _: () = msg_send![&*browser_wk, removeFromSuperview];
            let _: () = msg_send![
                &*gpui_view,
                addSubview: &*browser_wk,
                positioned: -1isize,
                relativeTo: &*container
            ];
        }
    }
}

#[cfg(test)]
#[path = "passthrough_surface_tests.rs"]
mod tests;
