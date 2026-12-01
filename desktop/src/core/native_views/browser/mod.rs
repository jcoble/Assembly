//! Native embedded browser host inside `desktop/src/core/native_views/browser/`.
//!
//! Owns child OS WebViews (`lb-wry`) for `web/src/pages/web-browser/`, URL/bounds/capture validation, DOM element
//! inspection, and viewport PNG capture. `HybridFrame` interacts only through `BrowserHost` and `BrowserCommand`.

pub mod host;
mod host_inspect;
mod host_state;
mod inspector_script;
pub mod protocol;
mod surface;
mod surface_platform;
pub mod validation;

pub use host::BrowserHost;
pub use protocol::BrowserCommand;
