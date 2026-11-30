//! Applies the Assembly application icon at runtime on macOS from `desktop/resources/icon.icns` so unbundled dev
//! launches (`cargo run`, `hybrid-dev.ts`) display the real Dock and App Switcher icon instead of macOS's generic
//! executable icon.

#[cfg(target_os = "macos")]
pub fn apply_app_icon() {
    use std::ffi::c_void;

    use objc2::rc::Retained;
    use objc2::runtime::AnyObject;
    use objc2::{class, msg_send};

    const ICON_ICNS: &[u8] = include_bytes!("../../../resources/icon.icns");

    unsafe {
        let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
        if app.is_null() {
            return;
        }
        let raw_data: *mut AnyObject = msg_send![class!(NSData), alloc];
        let raw_data: *mut AnyObject = msg_send![
            raw_data,
            initWithBytes: ICON_ICNS.as_ptr() as *const c_void,
            length: ICON_ICNS.len()
        ];
        let Some(data) = Retained::from_raw(raw_data) else {
            return;
        };
        let raw_image: *mut AnyObject = msg_send![class!(NSImage), alloc];
        let raw_image: *mut AnyObject = msg_send![raw_image, initWithData: &*data];
        if let Some(image) = Retained::from_raw(raw_image) {
            let _: () = msg_send![app, setApplicationIconImage: &*image];
        }
    }
}

#[cfg(not(target_os = "macos"))]
pub fn apply_app_icon() {}
