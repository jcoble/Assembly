//! Linux X11 keyboard focus handoff between GPUI's parent window and WebKitGTK's shell child window.
//!
//! Under the X11 Core Protocol, whenever the input-focus window (`parent_xid`, GPUI) is an ancestor of the window
//! under the mouse pointer (`toplevel_xid`, WebKitGTK's child container), X11 delivers `KeyPress` / `KeyRelease`
//! to the child window if that child selects `KeyPressMask` / `KeyReleaseMask`. That caused keystrokes typed
//! right after dismissing a centered SvelteKit modal (like `"Rename anyway"`) to keep leaking into CodeMirror
//! whenever the cursor sat outside `#native-files-slot`, even though `XGetInputFocus` was already GPUI.
//!
//! To hand keyboard focus cleanly to GPUI regardless of pointer position without moving X11 focus off `parent_xid`
//! (which would trigger `FocusOut` in GPUI's X11 client), we temporarily strip `KeyPressMask | KeyReleaseMask`
//! from the shell WebKitGTK GDK + X11 window subtree while leaving pointer/button masks completely intact, and
//! restore the exact saved key bits when the user clicks back into WebKitGTK (`FocusWeb`).

use std::collections::{HashMap, HashSet};
use std::ffi::{c_int, c_long, c_uint, c_ulong, c_void};
use std::ptr;
use std::sync::{Arc, Mutex};

use gdk::prelude::{Cast as _, ObjectType as _};
use gtk::prelude::WidgetExt as _;
use wry::WebViewExtUnix as _;

use super::linux_passthrough::{pump_events, x11_shell_handles};

const REVERT_TO_PARENT: c_int = 2;
const CURRENT_TIME: c_ulong = 0;
const CW_DONT_PROPAGATE: c_ulong = 1 << 12;

/// Core X11 `KeyPressMask | KeyReleaseMask` (`(1 << 0) | (1 << 1)`).
pub(super) const X11_KEY_EVENT_MASK: c_long = (1 << 0) | (1 << 1);
/// GDK key event bits cleared while GPUI owns keyboard focus (also unsubscribes XI2 `XI_KeyPress`/`XI_KeyRelease`).
pub(super) const GDK_KEY_EVENT_MASK: gdk::EventMask =
    gdk::EventMask::KEY_PRESS_MASK.union(gdk::EventMask::KEY_RELEASE_MASK);

#[repr(C)]
struct XWindowAttributes {
    x: c_int,
    y: c_int,
    width: c_int,
    height: c_int,
    border_width: c_int,
    depth: c_int,
    visual: *mut c_void,
    root: c_ulong,
    class: c_int,
    bit_gravity: c_int,
    win_gravity: c_int,
    backing_store: c_int,
    backing_planes: c_ulong,
    backing_pixel: c_ulong,
    save_under: c_int,
    colormap: c_ulong,
    map_installed: c_int,
    map_state: c_int,
    all_event_masks: c_long,
    your_event_mask: c_long,
    do_not_propagate_mask: c_long,
    override_redirect: c_int,
    screen: *mut c_void,
}

#[repr(C)]
struct XSetWindowAttributes {
    background_pixmap: c_ulong,
    background_pixel: c_ulong,
    border_pixmap: c_ulong,
    border_pixel: c_ulong,
    bit_gravity: c_int,
    win_gravity: c_int,
    backing_store: c_int,
    backing_planes: c_ulong,
    backing_pixel: c_ulong,
    save_under: c_int,
    event_mask: c_long,
    do_not_propagate_mask: c_long,
    override_redirect: c_int,
    colormap: c_ulong,
    cursor: c_ulong,
}

#[link(name = "X11")]
unsafe extern "C" {
    fn XSetInputFocus(
        display: *mut c_void,
        focus: c_ulong,
        revert_to: c_int,
        time: c_ulong,
    ) -> c_int;
    fn XQueryTree(
        display: *mut c_void,
        window: c_ulong,
        root_return: *mut c_ulong,
        parent_return: *mut c_ulong,
        children_return: *mut *mut c_ulong,
        nchildren_return: *mut c_uint,
    ) -> c_int;
    fn XGetWindowAttributes(
        display: *mut c_void,
        window: c_ulong,
        window_attributes_return: *mut XWindowAttributes,
    ) -> c_int;
    fn XSelectInput(display: *mut c_void, window: c_ulong, event_mask: c_long) -> c_int;
    fn XChangeWindowAttributes(
        display: *mut c_void,
        window: c_ulong,
        valuemask: c_ulong,
        attributes: *mut XSetWindowAttributes,
    ) -> c_int;
    fn XFree(data: *mut c_void) -> c_int;
    fn XFlush(display: *mut c_void) -> c_int;
}

/// Strips `KeyPressMask | KeyReleaseMask` from an X11 event mask, returning `(next_mask, cleared_key_bits)`.
/// All pointer, button, enter/leave, and structure bits remain untouched.
pub(super) fn strip_x11_key_mask(current: c_long) -> (c_long, c_long) {
    let cleared = current & X11_KEY_EVENT_MASK;
    (current & !X11_KEY_EVENT_MASK, cleared)
}

/// Restores previously stripped key bits into an X11 event mask without clobbering other mask bits.
pub(super) fn restore_x11_key_mask(current: c_long, saved_key_bits: c_long) -> c_long {
    current | (saved_key_bits & X11_KEY_EVENT_MASK)
}

/// Strips `KEY_PRESS_MASK | KEY_RELEASE_MASK` from a `gdk::EventMask`, returning `(next_mask, cleared_key_bits)`.
pub(super) fn strip_gdk_key_mask(current: gdk::EventMask) -> (gdk::EventMask, gdk::EventMask) {
    let cleared = current.intersection(GDK_KEY_EVENT_MASK);
    (current.difference(GDK_KEY_EVENT_MASK), cleared)
}

/// Restores previously stripped GDK key bits without clobbering pointer or button event bits.
pub(super) fn restore_gdk_key_mask(
    current: gdk::EventMask,
    saved_key_bits: gdk::EventMask,
) -> gdk::EventMask {
    current.union(saved_key_bits.intersection(GDK_KEY_EVENT_MASK))
}

/// Tracks the exact key-event mask bits temporarily stripped from shell WebKitGTK windows while GPUI holds focus.
/// OR-merges saved bits on repeated disables so back-to-back `focus_parent` calls never lose the original mask.
#[derive(Default)]
pub(super) struct ShellKeyMaskState {
    gdk: HashMap<usize, gdk::EventMask>,
    x11: HashMap<c_ulong, c_long>,
    dont_propagate: HashMap<c_ulong, c_long>,
}

impl ShellKeyMaskState {
    pub(super) fn record_x11(&mut self, xid: c_ulong, cleared_bits: c_long) {
        let bits = cleared_bits & X11_KEY_EVENT_MASK;
        if bits != 0 {
            *self.x11.entry(xid).or_insert(0) |= bits;
        }
    }

    pub(super) fn record_dont_propagate(&mut self, xid: c_ulong, cleared_bits: c_long) {
        let bits = cleared_bits & X11_KEY_EVENT_MASK;
        if bits != 0 {
            *self.dont_propagate.entry(xid).or_insert(0) |= bits;
        }
    }

    fn record_gdk(&mut self, gdk_win: &gdk::Window, cleared_bits: gdk::EventMask) {
        let bits = cleared_bits.intersection(GDK_KEY_EVENT_MASK);
        if bits.is_empty() {
            return;
        }
        let key = gdk_win.as_ptr() as usize;
        self.gdk
            .entry(key)
            .and_modify(|saved| *saved = saved.union(bits))
            .or_insert(bits);
    }

    pub(super) fn drain_x11(&mut self) -> Vec<(c_ulong, c_long)> {
        self.x11.drain().collect()
    }

    pub(super) fn drain_dont_propagate(&mut self) -> Vec<(c_ulong, c_long)> {
        self.dont_propagate.drain().collect()
    }

    fn drain_gdk(&mut self) -> HashMap<usize, gdk::EventMask> {
        std::mem::take(&mut self.gdk)
    }
}

fn collect_gdk_windows(webview: &wry::WebView) -> Vec<gdk::Window> {
    let widget = webview.webview();
    let mut stack = Vec::new();
    if let Some(toplevel) = widget.toplevel()
        && let Some(win) = toplevel.window()
    {
        stack.push(win);
    }
    if let Some(win) = widget.window() {
        stack.push(win);
    }
    let mut visited = HashSet::new();
    let mut windows = Vec::new();
    while let Some(win) = stack.pop() {
        let ptr_key = win.as_ptr() as usize;
        if !visited.insert(ptr_key) {
            continue;
        }
        for child in win.children() {
            stack.push(child);
        }
        windows.push(win);
    }
    windows
}

fn collect_x11_subtree(xdisplay: *mut c_void, root_xid: c_ulong) -> Vec<c_ulong> {
    let mut stack = vec![root_xid];
    let mut visited = HashSet::new();
    let mut result = Vec::new();
    while let Some(xid) = stack.pop() {
        if xid == 0 || !visited.insert(xid) {
            continue;
        }
        result.push(xid);
        let mut root: c_ulong = 0;
        let mut parent: c_ulong = 0;
        let mut children: *mut c_ulong = ptr::null_mut();
        let mut count: c_uint = 0;
        let ok = unsafe {
            XQueryTree(
                xdisplay,
                xid,
                &mut root,
                &mut parent,
                &mut children,
                &mut count,
            )
        };
        if ok != 0 && !children.is_null() {
            let slice = unsafe { std::slice::from_raw_parts(children, count as usize) };
            stack.extend_from_slice(slice);
            unsafe {
                XFree(children as *mut c_void);
            }
        }
    }
    result
}

/// Suppresses or restores WebKitGTK's X11/GDK `KeyPressMask | KeyReleaseMask` across the shell WebView's
/// GDK and X11 window subtrees while preserving all pointer and button masks.
/// Never calls `pump_events()` while holding `key_masks`.
pub(super) fn set_shell_key_events_enabled(
    webview: &wry::WebView,
    key_masks: &Arc<Mutex<ShellKeyMaskState>>,
    enabled: bool,
) {
    let Ok(mut state) = key_masks.lock() else {
        return;
    };
    if !enabled {
        // 1. Strip GDK key masks first so GDK unsubscribes both XI2 (`XI_KeyPress`/`XI_KeyRelease`) and core masks.
        for gdk_win in collect_gdk_windows(webview) {
            let (next, cleared) = strip_gdk_key_mask(gdk_win.events());
            if !cleared.is_empty() {
                state.record_gdk(&gdk_win, cleared);
                gdk_win.set_events(next);
            }
        }
        // 2. Also strip any remaining core X11 `KeyPressMask | KeyReleaseMask` across the X11 child tree so
        //    ancestor-focused `KeyPress` events propagate straight up to GPUI's `parent_xid`.
        if let Some((x11_display, xdisplay, toplevel_xid, _)) = x11_shell_handles(webview) {
            x11_display.error_trap_push();
            for xid in collect_x11_subtree(xdisplay, toplevel_xid) {
                let mut attrs: XWindowAttributes = unsafe { std::mem::zeroed() };
                if unsafe { XGetWindowAttributes(xdisplay, xid, &mut attrs) } == 0 {
                    continue;
                }
                let (next_mask, cleared) = strip_x11_key_mask(attrs.your_event_mask);
                if cleared != 0 {
                    state.record_x11(xid, cleared);
                    unsafe {
                        XSelectInput(xdisplay, xid, next_mask);
                    }
                }
                let (next_dnp, cleared_dnp) = strip_x11_key_mask(attrs.do_not_propagate_mask);
                if cleared_dnp != 0 {
                    state.record_dont_propagate(xid, cleared_dnp);
                    let mut set_attrs: XSetWindowAttributes = unsafe { std::mem::zeroed() };
                    set_attrs.do_not_propagate_mask = next_dnp;
                    unsafe {
                        XChangeWindowAttributes(xdisplay, xid, CW_DONT_PROPAGATE, &mut set_attrs);
                    }
                }
            }
            unsafe {
                XFlush(xdisplay);
            }
            x11_display.error_trap_pop_ignored();
        }
        return;
    }

    // Re-enabling WebKitGTK keyboard input: restore exact saved GDK and X11 key bits.
    let saved_gdk = state.drain_gdk();
    let saved_x11 = state.drain_x11();
    let saved_dnp = state.drain_dont_propagate();
    drop(state);

    if !saved_gdk.is_empty() {
        for gdk_win in collect_gdk_windows(webview) {
            let key = gdk_win.as_ptr() as usize;
            if let Some(saved_bits) = saved_gdk.get(&key).copied() {
                let restored = restore_gdk_key_mask(gdk_win.events(), saved_bits);
                gdk_win.set_events(restored);
            }
        }
    }

    if (!saved_x11.is_empty() || !saved_dnp.is_empty())
        && let Some((x11_display, xdisplay, _, _)) = x11_shell_handles(webview)
    {
        x11_display.error_trap_push();
        for (xid, saved_bits) in saved_x11 {
            let mut attrs: XWindowAttributes = unsafe { std::mem::zeroed() };
            if unsafe { XGetWindowAttributes(xdisplay, xid, &mut attrs) } != 0 {
                let restored = restore_x11_key_mask(attrs.your_event_mask, saved_bits);
                unsafe {
                    XSelectInput(xdisplay, xid, restored);
                }
            }
        }
        for (xid, saved_bits) in saved_dnp {
            let mut attrs: XWindowAttributes = unsafe { std::mem::zeroed() };
            if unsafe { XGetWindowAttributes(xdisplay, xid, &mut attrs) } != 0 {
                let mut set_attrs: XSetWindowAttributes = unsafe { std::mem::zeroed() };
                set_attrs.do_not_propagate_mask =
                    restore_x11_key_mask(attrs.do_not_propagate_mask, saved_bits);
                unsafe {
                    XChangeWindowAttributes(xdisplay, xid, CW_DONT_PROPAGATE, &mut set_attrs);
                }
            }
        }
        unsafe {
            XFlush(xdisplay);
        }
        x11_display.error_trap_pop_ignored();
    }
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

/// Moves X11 keyboard input focus out of WebKitGTK's child X11 container back to GPUI's parent X11 window
/// and suppresses WebKitGTK's key-event masks so keystrokes reach GPUI even while the pointer sits over WebKitGTK.
pub(super) fn focus_parent_window(
    webview: &wry::WebView,
    parent_xid: c_ulong,
    key_masks: &Arc<Mutex<ShellKeyMaskState>>,
) {
    if parent_xid == 0 {
        return;
    }
    set_shell_key_events_enabled(webview, key_masks, false);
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

/// Restores WebKitGTK's key-event masks and moves X11 keyboard input focus from GPUI's parent window back into
/// WebKitGTK's shell window when the user clicks SvelteKit chrome or CodeMirror.
pub(super) fn focus_webview_window(
    webview: &wry::WebView,
    key_masks: Option<&Arc<Mutex<ShellKeyMaskState>>>,
) {
    if let Some(masks) = key_masks {
        set_shell_key_events_enabled(webview, masks, true);
    }
    let _ = webview.focus();
    if let Some((x11_display, xdisplay, toplevel_xid, viewable)) = x11_shell_handles(webview)
        && viewable
    {
        set_x11_input_focus(&x11_display, xdisplay, toplevel_xid);
    }
    pump_events();
}
