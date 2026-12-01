//! Linux X11 WebKitGTK host for `PassthroughSurface` (`ASSEMBLY_HYBRID_SHELL=1`) and embedded browser child WebViews.
//!
//! Called by `passthrough_surface.rs`, `shared_webview.rs`, and `browser_view.rs` on Linux.
//! Bridges GPUI's `XcbWindowHandle` to `lb-wry`'s `XlibWindowHandle`, initializes GTK once, raises the shell X11
//! container above child browser X11 containers so SvelteKit overlays never get buried, and applies an X11 visual +
//! input shape cutout (`XShapeCombineRectangles`) on the shell window so `#native-chat-slot` reveals native GPUIKit
//! `SessionPane` and the active embedded browser hole reveals the child browser WebView underneath while floating
//! SvelteKit menus/dialogs (`occluders`) stay solid and interactive on top.

use std::ffi::{c_int, c_ulong, c_void};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use gdk::prelude::{Cast as _, ObjectType as _};
use gtk::prelude::WidgetExt as _;
use raw_window_handle::{
    HandleError, HasWindowHandle, RawWindowHandle, WindowHandle, XlibWindowHandle,
};
use wry::{WebViewBuilder, WebViewExtUnix as _};

use super::passthrough_surface::{HoleGeometry, LogicalRect};

const SHAPE_BOUNDING: c_int = 0;
const SHAPE_INPUT: c_int = 2;
const SHAPE_SET: c_int = 0;
const UNSORTED: c_int = 0;
const REVERT_TO_PARENT: c_int = 2;
const CURRENT_TIME: c_ulong = 0;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct XRectangle {
    pub(super) x: i16,
    pub(super) y: i16,
    pub(super) width: u16,
    pub(super) height: u16,
}

#[link(name = "Xext")]
unsafe extern "C" {
    fn XShapeCombineRectangles(
        display: *mut c_void,
        dest: c_ulong,
        dest_kind: c_int,
        x_off: c_int,
        y_off: c_int,
        rectangles: *const XRectangle,
        n_rects: c_int,
        op: c_int,
        ordering: c_int,
    );
}

#[link(name = "X11")]
unsafe extern "C" {
    fn XRaiseWindow(display: *mut c_void, window: c_ulong) -> c_int;
    fn XSetInputFocus(
        display: *mut c_void,
        focus: c_ulong,
        revert_to: c_int,
        time: c_ulong,
    ) -> c_int;
    fn XFlush(display: *mut c_void) -> c_int;
}

/// Extracts a non-zero X11 window ID from an XCB or Xlib `RawWindowHandle`.
pub(super) fn raw_handle_x11_id(raw: RawWindowHandle) -> Option<c_ulong> {
    match raw {
        RawWindowHandle::Xcb(xcb) => Some(xcb.window.get().into()),
        RawWindowHandle::Xlib(xlib) if xlib.window != 0 => Some(xlib.window),
        _ => None,
    }
}

/// Returns the parent GPUI window's X11 window ID when running on X11.
pub(super) fn parent_x11_window_id(window: &gpui_kit::Window) -> Option<c_ulong> {
    let raw = HasWindowHandle::window_handle(window).ok()?.as_raw();
    raw_handle_x11_id(raw)
}

/// Thin adapter presenting GPUI's XCB window ID as an Xlib handle for `lb-wry`'s `build_as_child`.
struct XlibParent(XlibWindowHandle);

impl HasWindowHandle for XlibParent {
    fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
        // SAFETY: The parent X11 window is owned by GPUI's live Window for the duration of `build_as_child`.
        Ok(unsafe { WindowHandle::borrow_raw(RawWindowHandle::Xlib(self.0)) })
    }
}

/// Initializes GTK once and builds a `wry::WebView` as an X11 child of the GPUI window.
pub(super) fn build_webview(
    builder: WebViewBuilder<'_>,
    window: &gpui_kit::Window,
) -> Result<wry::WebView, String> {
    gtk::init().map_err(|error| format!("gtk::init failed: {error}"))?;
    let raw = HasWindowHandle::window_handle(window)
        .map_err(|error| error.to_string())?
        .as_raw();
    let webview = match raw {
        RawWindowHandle::Xcb(xcb) => {
            let mut xlib = XlibWindowHandle::new(xcb.window.get().into());
            xlib.visual_id = xcb.visual_id.map_or(0, |id| id.get().into());
            builder.build_as_child(&XlibParent(xlib))
        }
        _ => builder.build_as_child(window),
    }
    .map_err(|error| error.to_string())?;
    pump_events();
    Ok(webview)
}

fn x11_shell_handles(
    webview: &wry::WebView,
) -> Option<(gdkx11::X11Display, *mut c_void, c_ulong, bool)> {
    let widget = webview.webview();
    let toplevel = widget.toplevel()?;
    let gdk_win = toplevel.window()?;
    let viewable = gdk_win.is_viewable();
    let x11_display = gdk_win.display().downcast::<gdkx11::X11Display>().ok()?;
    let x11_win = gdk_win.downcast::<gdkx11::X11Window>().ok()?;
    let xdisplay =
        unsafe { gdkx11::ffi::gdk_x11_display_get_xdisplay(x11_display.as_ptr()) as *mut c_void };
    let xid = x11_win.xid();
    if xdisplay.is_null() || xid == 0 {
        return None;
    }
    Some((x11_display, xdisplay, xid, viewable))
}

fn set_x11_input_focus(
    x11_display: &gdkx11::X11Display,
    xdisplay: *mut c_void,
    target_xid: c_ulong,
) {
    if xdisplay.is_null() || target_xid == 0 {
        return;
    }
    x11_display.error_trap_push();
    unsafe {
        XSetInputFocus(xdisplay, target_xid, REVERT_TO_PARENT, CURRENT_TIME);
        XFlush(xdisplay);
    }
    x11_display.error_trap_pop_ignored();
}

/// Raises the shell `SharedWebView` X11 container window above sibling child windows (such as embedded browser tabs)
/// so SvelteKit menus, popovers, and drag shields always paint and capture input above browser content.
pub(super) fn raise_shell_window(webview: &wry::WebView) {
    let Some((_, xdisplay, xid, _)) = x11_shell_handles(webview) else {
        return;
    };
    unsafe {
        XRaiseWindow(xdisplay, xid);
        XFlush(xdisplay);
    }
}

/// Moves X11 keyboard input focus out of WebKitGTK's child X11 container back to GPUI's parent X11 window.
/// `lb-wry::WebView::focus_parent` only focuses `webview.parent_window()` (the WebView's own child container),
/// leaving keystrokes trapped in WebKitGTK/CodeMirror even after GPUI paints focus on a native input.
pub(super) fn focus_parent_window(webview: &wry::WebView, parent_xid: c_ulong) {
    if parent_xid == 0 {
        return;
    }
    if let Some((x11_display, xdisplay, _, _)) = x11_shell_handles(webview) {
        set_x11_input_focus(&x11_display, xdisplay, parent_xid);
    } else if let Some(display) = gdk::Display::default()
        && let Ok(x11_display) = display.downcast::<gdkx11::X11Display>()
    {
        let xdisplay = unsafe {
            gdkx11::ffi::gdk_x11_display_get_xdisplay(x11_display.as_ptr()) as *mut c_void
        };
        set_x11_input_focus(&x11_display, xdisplay, parent_xid);
    }
    pump_events();
}

/// Moves X11 keyboard input focus from GPUI's parent X11 window back into WebKitGTK's shell X11 window when
/// the user clicks SvelteKit chrome or CodeMirror after using native GPUI Chat or Files.
pub(super) fn focus_webview_window(webview: &wry::WebView) {
    let _ = webview.focus();
    if let Some((x11_display, xdisplay, toplevel_xid, viewable)) = x11_shell_handles(webview)
        && viewable
    {
        set_x11_input_focus(&x11_display, xdisplay, toplevel_xid);
    }
    pump_events();
}

/// Drains pending GTK/WebKitGTK events on the UI thread without blocking.
/// Callers must never hold any mutex shared with WebKit IPC handlers across this call.
pub(super) fn pump_events() {
    while gtk::events_pending() {
        gtk::main_iteration_do(false);
    }
}

fn to_cairo_rect(rect: LogicalRect) -> Option<cairo::RectangleInt> {
    if rect.width <= 0.0 || rect.height <= 0.0 {
        return None;
    }
    let x = rect.x.floor() as i32;
    let y = rect.y.floor() as i32;
    let width = rect.width.ceil().max(1.0) as i32;
    let height = rect.height.ceil().max(1.0) as i32;
    Some(cairo::RectangleInt::new(x, y, width, height))
}

fn region_to_xrects(region: &cairo::Region) -> Vec<XRectangle> {
    let count = region.num_rectangles();
    let mut rects = Vec::with_capacity(count.max(0) as usize);
    for idx in 0..count {
        let r = region.rectangle(idx);
        if r.width() > 0 && r.height() > 0 {
            rects.push(XRectangle {
                x: r.x().clamp(i16::MIN as i32, i16::MAX as i32) as i16,
                y: r.y().clamp(i16::MIN as i32, i16::MAX as i32) as i16,
                width: r.width().min(u16::MAX as i32) as u16,
                height: r.height().min(u16::MAX as i32) as u16,
            });
        }
    }
    rects
}

/// Builds the solid X11 shape rectangles for the shell WebView: full window minus `#native-chat-slot`,
/// `#native-files-slot`, and any visible embedded browser viewport hole, with floating SvelteKit overlays
/// (`occluders`) unioned back on top.
pub(super) fn build_shape_rects(
    width: i32,
    height: i32,
    geometry: &HoleGeometry,
) -> Vec<XRectangle> {
    let region = cairo::Region::create_rectangle(&cairo::RectangleInt::new(0, 0, width, height));
    if let Some(hole) = geometry.hole
        && let Some(rect) = to_cairo_rect(hole)
    {
        let _ = region.subtract_rectangle(&rect);
    }
    if let Some(files_hole) = geometry.files_hole
        && let Some(rect) = to_cairo_rect(files_hole)
    {
        let _ = region.subtract_rectangle(&rect);
    }
    if let Some(browser_hole) = geometry.browser_hole
        && let Some(rect) = to_cairo_rect(browser_hole)
    {
        let _ = region.subtract_rectangle(&rect);
    }
    for occ in &geometry.occluders {
        if let Some(rect) = to_cairo_rect(*occ) {
            let _ = region.union_rectangle(&rect);
        }
    }
    region_to_xrects(&region)
}

fn apply_xshape(gdk_win: &gdk::Window, rects: &[XRectangle]) {
    let display = gdk_win.display();
    let Ok(x11_display) = display.downcast::<gdkx11::X11Display>() else {
        return;
    };
    let Ok(x11_win) = gdk_win.clone().downcast::<gdkx11::X11Window>() else {
        return;
    };
    let xdisplay =
        unsafe { gdkx11::ffi::gdk_x11_display_get_xdisplay(x11_display.as_ptr()) as *mut c_void };
    let xid = x11_win.xid();
    if xdisplay.is_null() || xid == 0 {
        return;
    }
    unsafe {
        XShapeCombineRectangles(
            xdisplay,
            xid,
            SHAPE_BOUNDING,
            0,
            0,
            rects.as_ptr(),
            rects.len() as c_int,
            SHAPE_SET,
            UNSORTED,
        );
        XShapeCombineRectangles(
            xdisplay,
            xid,
            SHAPE_INPUT,
            0,
            0,
            rects.as_ptr(),
            rects.len() as c_int,
            SHAPE_SET,
            UNSORTED,
        );
        XFlush(xdisplay);
    }
}

/// Shared shell-window XShape state synchronized between `PassthroughSurface`, `SharedWebView`, and `BrowserHost`.
#[derive(Clone)]
pub(super) struct LinuxShapeState {
    geometry: Arc<Mutex<HoleGeometry>>,
    size: Arc<Mutex<Option<(i32, i32)>>>,
    /// Parent GPUI X11 window ID (`0` when unset), stored lock-free so focus handoffs never risk mutex re-entrancy.
    parent_xid: Arc<AtomicU64>,
}

impl LinuxShapeState {
    pub(super) fn new(geometry: Arc<Mutex<HoleGeometry>>) -> Self {
        Self {
            geometry,
            size: Arc::new(Mutex::new(None)),
            parent_xid: Arc::new(AtomicU64::new(0)),
        }
    }

    pub(super) fn set_parent_xid(&self, xid: Option<c_ulong>) {
        self.parent_xid
            .store(xid.map_or(0, |id| id as u64), Ordering::Release);
    }

    pub(super) fn parent_xid(&self) -> Option<c_ulong> {
        let raw = self.parent_xid.load(Ordering::Acquire);
        (raw != 0).then_some(raw as c_ulong)
    }

    pub(super) fn set_size(&self, size: Option<(i32, i32)>) {
        if let Ok(mut guard) = self.size.lock() {
            *guard = size;
        }
    }

    /// Snapshots `size` and `geometry`, drops both locks, builds XShape rectangles, applies them via `apply_rects`,
    /// and pumps GTK events via `pump`. Keeping locks released across `pump` prevents re-entrant `Slot` IPC messages
    /// delivered during `gtk::main_iteration_do` from deadlocking on `geometry.lock()`.
    pub(super) fn apply_with<F, P>(&self, apply_rects: F, pump: P)
    where
        F: FnOnce(&[XRectangle]),
        P: FnOnce(),
    {
        let size = self.size.lock().ok().and_then(|guard| *guard);
        let Some((width, height)) = size else {
            return;
        };
        if width <= 0 || height <= 0 {
            return;
        }
        // Snapshot geometry in a tight block and explicitly drop the mutex guard before X11 or GTK calls.
        let geometry = {
            let Ok(guard) = self.geometry.lock() else {
                return;
            };
            guard.clone()
        };
        let rects = build_shape_rects(width, height, &geometry);
        apply_rects(&rects);
        pump();
    }

    /// Recomputes and applies the X11 bounding + input shape cutout on `webview`, then pumps GTK events safely.
    pub(super) fn apply(&self, webview: &wry::WebView) {
        self.apply_with(
            |rects| {
                let widget = webview.webview();
                let Some(toplevel) = widget.toplevel() else {
                    return;
                };
                let Some(gdk_win) = toplevel.window() else {
                    return;
                };
                apply_xshape(&gdk_win, rects);
                if let Some(widget_win) = widget.window() {
                    apply_xshape(&widget_win, rects);
                }
            },
            pump_events,
        );
    }
}

#[cfg(test)]
#[path = "linux_passthrough_tests.rs"]
mod tests;
