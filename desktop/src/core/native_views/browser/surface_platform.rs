//! Platform-specific child-WebView operations for Linux (WebKitGTK/X11) and macOS (AppKit/`WKWebView`).
//!
//! Called only by `browser/surface.rs`. Handles child creation stacked below `SharedWebView`, coordinate placement,
//! history queries, leak-free teardown, and native visible-viewport PNG snapshot encoding.

use gpui_kit::{App, Window};
use wry::WebViewBuilder;

#[cfg(not(target_os = "macos"))]
use super::protocol::BrowserErrorCode;
use super::protocol::{BrowserBounds, BrowserCommandError};
#[cfg(not(target_os = "macos"))]
use super::surface::to_wry_rect;
use super::surface::{SnapshotPayload, SnapshotReceiver, native_error};

/// Builds a child browser `wry::WebView` and guarantees the SvelteKit shell stays stacked above it.
pub(super) fn build_child_webview(
    builder: WebViewBuilder<'_>,
    window: &Window,
    cx: &App,
) -> Result<wry::WebView, BrowserCommandError> {
    #[cfg(target_os = "linux")]
    {
        let webview = crate::core::native_views::linux_passthrough::build_webview(builder, window)
            .map_err(|error| BrowserCommandError::new(BrowserErrorCode::Native, error))?;
        let _ = webview.set_visible(false);
        crate::core::native_views::shared_webview::SharedWebView::raise_shell_above_children(cx);
        crate::core::native_views::linux_passthrough::pump_events();
        Ok(webview)
    }
    #[cfg(target_os = "macos")]
    {
        let webview = builder.build_as_child(window).map_err(native_error)?;
        crate::core::native_views::passthrough_surface::mount_browser_below_shell(&webview, cx);
        Ok(webview)
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        let _ = cx;
        let webview = builder.build_as_child(window).map_err(native_error)?;
        let _ = webview.set_visible(false);
        Ok(webview)
    }
}

pub(super) fn set_bounds(
    webview: &wry::WebView,
    bounds: BrowserBounds,
) -> Result<(), BrowserCommandError> {
    #[cfg(target_os = "macos")]
    {
        macos::set_bounds(webview, bounds);
        Ok(())
    }
    #[cfg(not(target_os = "macos"))]
    {
        webview
            .set_bounds(to_wry_rect(bounds))
            .map_err(native_error)?;
        pump_after_close();
        Ok(())
    }
}

pub(super) fn set_visible(
    webview: &wry::WebView,
    visible: bool,
) -> Result<(), BrowserCommandError> {
    #[cfg(target_os = "macos")]
    {
        macos::set_visible(webview, visible);
        Ok(())
    }
    #[cfg(not(target_os = "macos"))]
    {
        webview.set_visible(visible).map_err(native_error)?;
        pump_after_close();
        Ok(())
    }
}

pub(super) fn load_url(webview: &wry::WebView, url: &str) -> Result<(), BrowserCommandError> {
    #[cfg(target_os = "macos")]
    if url.starts_with("file://") {
        return macos::load_file_url(webview, url);
    }
    webview.load_url(url).map_err(native_error)?;
    pump_after_close();
    Ok(())
}

pub(super) fn go_back(webview: &wry::WebView) -> Result<(), BrowserCommandError> {
    #[cfg(target_os = "linux")]
    {
        linux::go_back(webview);
        Ok(())
    }
    #[cfg(target_os = "macos")]
    {
        macos::go_back(webview);
        Ok(())
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        webview
            .evaluate_script("window.history.back();")
            .map_err(native_error)
    }
}

pub(super) fn go_forward(webview: &wry::WebView) -> Result<(), BrowserCommandError> {
    #[cfg(target_os = "linux")]
    {
        linux::go_forward(webview);
        Ok(())
    }
    #[cfg(target_os = "macos")]
    {
        macos::go_forward(webview);
        Ok(())
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        webview
            .evaluate_script("window.history.forward();")
            .map_err(native_error)
    }
}

pub(super) fn history_state(webview: &wry::WebView) -> Option<(bool, bool)> {
    #[cfg(target_os = "linux")]
    return Some(linux::history_state(webview));
    #[cfg(target_os = "macos")]
    return Some(macos::history_state(webview));
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        let _ = webview;
        None
    }
}

pub(super) fn prepare_close(webview: &wry::WebView) {
    #[cfg(target_os = "linux")]
    linux::prepare_close(webview);
    #[cfg(target_os = "macos")]
    macos::release(webview);
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    let _ = webview;
}

pub(super) fn pump_after_close() {
    #[cfg(target_os = "linux")]
    crate::core::native_views::linux_passthrough::pump_events();
}

pub(super) fn snapshot(webview: &wry::WebView) -> Result<SnapshotReceiver, BrowserCommandError> {
    #[cfg(target_os = "linux")]
    return Ok(linux::snapshot(webview));
    #[cfg(target_os = "macos")]
    return Ok(macos::snapshot(webview));
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        let _ = webview;
        Err(BrowserCommandError::new(
            BrowserErrorCode::Unsupported,
            "Viewport capture is not supported on this platform",
        ))
    }
}

#[cfg(target_os = "linux")]
mod linux {
    use futures_channel::oneshot;
    use gtk::glib::ObjectExt as _;
    use gtk::prelude::WidgetExt as _;
    use image::ImageEncoder as _;
    use webkit2gtk::{SnapshotOptions, SnapshotRegion, WebViewExt as _};
    use wry::WebViewExtUnix as _;

    use super::{SnapshotPayload, SnapshotReceiver};

    /// Breaks `lb-wry`'s `UserContentManager` -> `WebView` signal cycle so closing a tab stops its WebKitWebProcess.
    pub(super) fn prepare_close(webview: &wry::WebView) {
        if let Some(manager) = webview.webview().user_content_manager() {
            // SAFETY: Disconnects manager signal handlers immediately before `webview` is dropped.
            unsafe { manager.run_dispose() };
        }
    }

    pub(super) fn go_back(webview: &wry::WebView) {
        webview.webview().go_back();
        crate::core::native_views::linux_passthrough::pump_events();
    }

    pub(super) fn go_forward(webview: &wry::WebView) {
        webview.webview().go_forward();
        crate::core::native_views::linux_passthrough::pump_events();
    }

    pub(super) fn history_state(webview: &wry::WebView) -> (bool, bool) {
        let wk = webview.webview();
        (wk.can_go_back(), wk.can_go_forward())
    }

    pub(super) fn snapshot(webview: &wry::WebView) -> SnapshotReceiver {
        let (tx, rx) = oneshot::channel();
        let wk = webview.webview();
        let fallback_w = wk.allocated_width().max(1);
        let fallback_h = wk.allocated_height().max(1);
        let scale = wk.scale_factor().max(1);
        wk.snapshot(
            SnapshotRegion::Visible,
            SnapshotOptions::NONE,
            None::<&gtk::gio::Cancellable>,
            move |result| {
                let encoded = result
                    .map_err(|error| format!("Could not capture browser viewport: {error}"))
                    .and_then(|surface| {
                        encode_cairo_surface(surface, fallback_w * scale, fallback_h * scale)
                    });
                let _ = tx.send(encoded);
            },
        );
        crate::core::native_views::linux_passthrough::pump_events();
        rx
    }

    fn encode_cairo_surface(
        surface: cairo::Surface,
        fallback_w: i32,
        fallback_h: i32,
    ) -> SnapshotPayload {
        let mut img = match cairo::ImageSurface::try_from(surface) {
            Ok(img) if img.format() == cairo::Format::ARgb32 => img,
            Ok(other) => paint_to_argb32(&other, other.width(), other.height())?,
            Err(non_image) => paint_to_argb32(&non_image, fallback_w, fallback_h)?,
        };
        let width = img.width();
        let height = img.height();
        let stride = img.stride() as usize;
        if width <= 0 || height <= 0 {
            return Err("Captured browser viewport had zero size".into());
        }
        let data = img
            .data()
            .map_err(|error| format!("Could not read browser snapshot pixels: {error}"))?;
        let mut rgba = vec![0u8; (width as usize) * (height as usize) * 4];
        for row in 0..(height as usize) {
            let src_row = &data[row * stride..row * stride + (width as usize) * 4];
            let dst_row = &mut rgba[row * (width as usize) * 4..(row + 1) * (width as usize) * 4];
            for col in 0..(width as usize) {
                let src = &src_row[col * 4..col * 4 + 4];
                // Cairo ARGB32 stores premultiplied (A, R, G, B) in native endianness.
                let px = u32::from_ne_bytes([src[0], src[1], src[2], src[3]]);
                let a = ((px >> 24) & 0xff) as u8;
                let mut r = ((px >> 16) & 0xff) as u8;
                let mut g = ((px >> 8) & 0xff) as u8;
                let mut b = (px & 0xff) as u8;
                if a == 0 {
                    (r, g, b) = (0, 0, 0);
                } else if a < 255 {
                    let alpha = u16::from(a);
                    r = ((u16::from(r) * 255 + alpha / 2) / alpha).min(255) as u8;
                    g = ((u16::from(g) * 255 + alpha / 2) / alpha).min(255) as u8;
                    b = ((u16::from(b) * 255 + alpha / 2) / alpha).min(255) as u8;
                }
                let dst = &mut dst_row[col * 4..col * 4 + 4];
                dst[0] = r;
                dst[1] = g;
                dst[2] = b;
                dst[3] = a;
            }
        }
        let mut png = Vec::new();
        image::codecs::png::PngEncoder::new(&mut png)
            .write_image(
                &rgba,
                width as u32,
                height as u32,
                image::ExtendedColorType::Rgba8,
            )
            .map_err(|error| format!("Could not encode browser viewport PNG: {error}"))?;
        Ok((png, width as u32, height as u32))
    }

    fn paint_to_argb32(
        surface: &cairo::Surface,
        width: i32,
        height: i32,
    ) -> Result<cairo::ImageSurface, String> {
        let target =
            cairo::ImageSurface::create(cairo::Format::ARgb32, width.max(1), height.max(1))
                .map_err(|error| format!("Could not allocate browser snapshot image: {error}"))?;
        let ctx = cairo::Context::new(&target)
            .map_err(|error| format!("Could not create Cairo context for snapshot: {error}"))?;
        ctx.set_source_surface(surface, 0.0, 0.0)
            .map_err(|error| format!("Could not copy browser snapshot surface: {error}"))?;
        ctx.paint()
            .map_err(|error| format!("Could not paint browser snapshot surface: {error}"))?;
        drop(ctx);
        Ok(target)
    }
}

#[cfg(target_os = "macos")]
mod macos {
    use std::ffi::CStr;

    use futures_channel::oneshot;
    use objc2::rc::Retained;
    use objc2::runtime::{AnyObject, Bool};
    use objc2::{class, msg_send};
    use objc2_foundation::{NSPoint, NSRect, NSSize, NSString};
    use url::Url;
    use wry::WebViewExtMacOS as _;

    use super::super::protocol::{BrowserBounds, BrowserCommandError, BrowserErrorCode};
    use super::{SnapshotPayload, SnapshotReceiver};

    pub(super) fn set_bounds(webview: &wry::WebView, bounds: BrowserBounds) {
        let wk = webview.webview();
        unsafe {
            let Some(parent) = wk.superview() else {
                return;
            };
            let parent_bounds: NSRect = msg_send![&*parent, bounds];
            let y = parent_bounds.size.height - bounds.y - bounds.height;
            let frame = NSRect::new(
                NSPoint::new(bounds.x, y),
                NSSize::new(bounds.width.max(1.0), bounds.height.max(1.0)),
            );
            let _: () = msg_send![&*wk, setFrame: frame];
        }
    }

    pub(super) fn set_visible(webview: &wry::WebView, visible: bool) {
        let wk = webview.webview();
        unsafe {
            let _: () = msg_send![&*wk, setHidden: Bool::new(!visible)];
        }
    }

    pub(super) fn release(webview: &wry::WebView) {
        let wk = webview.webview();
        unsafe {
            let _: () = msg_send![&*wk, setHidden: Bool::YES];
            let _: () = msg_send![&*wk, removeFromSuperview];
        }
    }

    pub(super) fn go_back(webview: &wry::WebView) {
        let wk = webview.webview();
        unsafe {
            let _: *mut AnyObject = msg_send![&*wk, goBack];
        }
    }

    pub(super) fn go_forward(webview: &wry::WebView) {
        let wk = webview.webview();
        unsafe {
            let _: *mut AnyObject = msg_send![&*wk, goForward];
        }
    }

    pub(super) fn history_state(webview: &wry::WebView) -> (bool, bool) {
        let wk = webview.webview();
        unsafe {
            let back: Bool = msg_send![&*wk, canGoBack];
            let forward: Bool = msg_send![&*wk, canGoForward];
            (back.as_bool(), forward.as_bool())
        }
    }

    pub(super) fn load_file_url(
        webview: &wry::WebView,
        raw_url: &str,
    ) -> Result<(), BrowserCommandError> {
        let parsed = Url::parse(raw_url).map_err(|_| {
            BrowserCommandError::new(
                BrowserErrorCode::InvalidUrl,
                "Local file address is invalid",
            )
        })?;
        let path = parsed.to_file_path().map_err(|_| {
            BrowserCommandError::new(
                BrowserErrorCode::InvalidUrl,
                "Local file address is invalid",
            )
        })?;
        let read_root = path.parent().ok_or_else(|| {
            BrowserCommandError::new(
                BrowserErrorCode::InvalidUrl,
                "Local file address is invalid",
            )
        })?;
        let wk = webview.webview();
        unsafe {
            let path_ns = NSString::from_str(&path.to_string_lossy());
            let root_ns = NSString::from_str(&read_root.to_string_lossy());
            let target: Retained<AnyObject> = msg_send![class!(NSURL), fileURLWithPath: &*path_ns];
            let read_access: Retained<AnyObject> =
                msg_send![class!(NSURL), fileURLWithPath: &*root_ns, isDirectory: Bool::YES];
            let _: *mut AnyObject = msg_send![
                &*wk,
                loadFileURL: &*target,
                allowingReadAccessToURL: &*read_access
            ];
        }
        Ok(())
    }

    pub(super) fn snapshot(webview: &wry::WebView) -> SnapshotReceiver {
        let (tx, rx) = oneshot::channel();
        let slot = std::sync::Mutex::new(Some(tx));
        let wk = webview.webview();
        unsafe {
            let config: Retained<AnyObject> = msg_send![class!(WKSnapshotConfiguration), new];
            let block =
                block2::RcBlock::new(move |image: *mut AnyObject, error: *mut AnyObject| {
                    if let Ok(mut guard) = slot.lock()
                        && let Some(sender) = guard.take()
                    {
                        let _ = sender.send(encode_snapshot_png(image, error));
                    }
                });
            let _: () = msg_send![
                &*wk,
                takeSnapshotWithConfiguration: &*config,
                completionHandler: &*block
            ];
        }
        rx
    }

    unsafe fn encode_snapshot_png(image: *mut AnyObject, error: *mut AnyObject) -> SnapshotPayload {
        unsafe {
            if image.is_null() {
                if !error.is_null() {
                    let description: Option<Retained<AnyObject>> =
                        msg_send![&*error, localizedDescription];
                    if let Some(description) = description {
                        let utf8: *const std::ffi::c_char = msg_send![&*description, UTF8String];
                        if !utf8.is_null()
                            && let Ok(text) = CStr::from_ptr(utf8).to_str()
                        {
                            return Err(text.to_string());
                        }
                    }
                }
                return Err("The browser page could not be captured".into());
            }
            let tiff: Option<Retained<AnyObject>> = msg_send![&*image, TIFFRepresentation];
            let Some(tiff) = tiff else {
                return Err("The captured browser page held no image data".into());
            };
            let rep: Option<Retained<AnyObject>> =
                msg_send![class!(NSBitmapImageRep), imageRepWithData: &*tiff];
            let Some(rep) = rep else {
                return Err("The captured browser page could not be decoded".into());
            };
            let width: isize = msg_send![&*rep, pixelsWide];
            let height: isize = msg_send![&*rep, pixelsHigh];
            if width <= 0 || height <= 0 {
                return Err("The captured browser page had zero size".into());
            }
            let properties: Retained<AnyObject> = msg_send![class!(NSDictionary), dictionary];
            // 4 is NSBitmapImageFileTypePNG.
            let png: Option<Retained<AnyObject>> =
                msg_send![&*rep, representationUsingType: 4usize, properties: &*properties];
            let Some(png) = png else {
                return Err("The captured browser page could not be encoded as PNG".into());
            };
            let bytes: *const u8 = msg_send![&*png, bytes];
            let length: usize = msg_send![&*png, length];
            if bytes.is_null() || length == 0 {
                return Err("The encoded browser snapshot PNG was empty".into());
            }
            Ok((
                std::slice::from_raw_parts(bytes, length).to_vec(),
                width as u32,
                height as u32,
            ))
        }
    }
}
