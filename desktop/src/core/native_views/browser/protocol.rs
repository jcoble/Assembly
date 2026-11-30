//! Wire command, response, event, and error types shared between `passthrough_surface.rs`, `browser/host.rs`,
//! and `browser/validation.rs`. Pure data definitions with no platform WebView dependencies.

use serde::{Deserialize, Serialize};

use crate::core::native_views::passthrough_surface::LogicalRect;

/// Logical window-space rectangle matching SvelteKit's `BrowserFloatingBounds`.
#[derive(Debug, Clone, Copy, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserBounds {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl BrowserBounds {
    /// Converts to the shared `LogicalRect` used by `PassthroughSurface` hit-testing and X11 XShape cutouts.
    pub(super) fn to_logical_rect(self) -> LogicalRect {
        LogicalRect {
            x: self.x,
            y: self.y,
            width: self.width,
            height: self.height,
        }
    }
}

/// Device/responsive viewport preset applied inside the browser host panel.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserViewport {
    pub preset: Option<String>,
    pub width: Option<f64>,
    pub height: Option<f64>,
}

/// Element or region rectangle in viewport CSS pixels.
#[derive(Debug, Clone, Copy, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserRect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

/// Arguments for opening a new native browser tab.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserTabInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub url: String,
    pub bounds: Option<BrowserBounds>,
    pub viewport: Option<BrowserViewport>,
    pub profile_id: Option<String>,
}

/// Identifies an existing native browser tab at an exact navigation generation.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserTarget {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
}

/// Identifies all tabs belonging to one browser workspace.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserWorkspaceTarget {
    pub workspace_id: String,
}

/// Moves or resizes an existing native browser tab to the measured panel host rectangle.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserBoundsInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub bounds: BrowserBounds,
}

/// Updates the active viewport preset or custom pixel dimensions for a browser tab.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserViewportInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub viewport: BrowserViewport,
}

/// Navigates an existing native browser tab to a validated address and advances its generation.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserNavigationInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub url: String,
}

/// Picker intent chosen in the browser panel.
#[derive(Debug, Clone, Copy, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum BrowserPickerMode {
    Grab,
    Annotation,
}

/// Arms the DOM element picker inside a live browser tab.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserPickerInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub mode: BrowserPickerMode,
}

/// Queries bounded DOM metadata for a viewport rectangle (or 1x1 hover point).
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserRectInspectionInput {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub rect: BrowserRect,
}

/// Tagged union of every native embedded browser command sent from SvelteKit over `window.ipc.postMessage`.
#[derive(Debug, Clone, Deserialize, PartialEq)]
#[serde(tag = "op", content = "input", rename_all = "camelCase")]
pub enum BrowserCommand {
    CreateTab(BrowserTabInput),
    SetTabBounds(BrowserBoundsInput),
    SetTabViewport(BrowserViewportInput),
    ShowTab(BrowserTarget),
    HideWorkspace(BrowserWorkspaceTarget),
    CloseTab(BrowserTarget),
    NavigateTab(BrowserNavigationInput),
    ReloadTab(BrowserTarget),
    GoBack(BrowserTarget),
    GoForward(BrowserTarget),
    OpenDevtools(BrowserTarget),
    OpenExternal(BrowserTarget),
    ArmElementPicker(BrowserPickerInput),
    CancelElementPicker(BrowserTarget),
    InspectRect(BrowserRectInspectionInput),
    CaptureViewport(BrowserTarget),
}

/// Confirmation returned when `createTab` succeeds.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserTabResult {
    pub tab_id: String,
    pub generation: u64,
}

/// Rendered viewport PNG payload sent back to `AnnotationCanvas` as base64.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserCaptureResult {
    pub mime_type: String,
    pub bytes_base64: String,
    pub width: u32,
    pub height: u32,
    pub source_hash: String,
}

/// Navigation update pushed to SvelteKit when a browser tab finishes loading or changes title/history.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserTabNavigationEvent {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub url: String,
    pub title: String,
    pub can_go_back: bool,
    pub can_go_forward: bool,
}

/// Outcome of an armed DOM element picker click.
#[derive(Debug, Clone, Copy, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum BrowserPickerStatus {
    Selected,
    Unavailable,
}

/// Event pushed to SvelteKit when an armed element picker captures an element or reports unavailability.
#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserElementSelectedEvent {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
    pub status: BrowserPickerStatus,
    pub reason: Option<String>,
    pub url: Option<String>,
    pub title: Option<String>,
    pub selector: Option<String>,
    pub accessible_name: Option<String>,
    pub text_snippet: Option<String>,
    pub rect: Option<BrowserRect>,
    pub classes: Vec<String>,
    pub class_count: usize,
    pub source_hash: String,
}

/// Sanitized DOM and accessibility metadata returned by `inspectRect`.
#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserElementMetadata {
    pub selector: Option<String>,
    pub role: Option<String>,
    pub accessible_name: Option<String>,
    pub text_snippet: Option<String>,
    pub rect: Option<BrowserRect>,
    pub classes: Vec<String>,
    pub class_count: usize,
}

/// Event pushed to SvelteKit after a native browser tab is closed and disposed.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserTabClosedEvent {
    pub workspace_id: String,
    pub tab_id: String,
    pub generation: u64,
}

/// Structured error codes returned in `{ type: "browserResponse", ok: false, code, error }`.
#[derive(Debug, Clone, Copy, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum BrowserErrorCode {
    InvalidIdentity,
    InvalidUrl,
    InvalidBounds,
    InvalidProfile,
    UnknownWorkspace,
    UnknownTab,
    IdentityMismatch,
    StaleGeneration,
    GenerationNotMonotonic,
    Native,
    InvalidPickerPayload,
    #[cfg_attr(any(target_os = "linux", target_os = "macos"), allow(dead_code))]
    Unsupported,
    CaptureTooLarge,
}

/// Structured command failure returned by `BrowserHost`.
#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BrowserCommandError {
    pub code: BrowserErrorCode,
    pub message: String,
}

impl BrowserCommandError {
    pub(super) fn new(code: BrowserErrorCode, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
        }
    }
}

/// Raw deserialized output of `browser/inspector.js` before length and URL sanitization.
#[derive(Debug, Clone)]
pub(super) struct NativePickerPayload {
    pub(super) status: BrowserPickerStatus,
    pub(super) reason: Option<String>,
    pub(super) url: Option<String>,
    pub(super) title: Option<String>,
    pub(super) selector: Option<String>,
    pub(super) role: Option<String>,
    pub(super) accessible_name: Option<String>,
    pub(super) text_snippet: Option<String>,
    pub(super) rect: Option<BrowserRect>,
    pub(super) classes: Vec<String>,
    pub(super) class_count: usize,
}
