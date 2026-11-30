//! Security validation, URL allowlists, bounds clamping, PNG capture checks, and DOM payload sanitization for the
//! embedded browser host. Called by `browser/host.rs`, `browser/host_inspect.rs`, and `browser/surface.rs`.

use std::hash::{Hash, Hasher};

use serde::Deserialize;
use url::Url;

use super::protocol::{
    BrowserBounds, BrowserCommandError, BrowserElementMetadata, BrowserElementSelectedEvent,
    BrowserErrorCode, BrowserPickerStatus, BrowserRect, BrowserViewport, NativePickerPayload,
};
use crate::core::native_views::passthrough_surface::is_allowed_external_url;

pub(super) const MAX_WORKSPACE_ID_BYTES: usize = 256;
pub(super) const MAX_TAB_ID_BYTES: usize = 256;
pub(super) const MAX_PROFILE_ID_BYTES: usize = 128;
pub(super) const MAX_BROWSER_URL_BYTES: usize = 8 * 1024;
pub(super) const MAX_TITLE_BYTES: usize = 2 * 1024;
pub(super) const MAX_SELECTOR_BYTES: usize = 2 * 1024;
pub(super) const MAX_TEXT_CHARS: usize = 500;
pub(super) const MAX_ACCESSIBLE_NAME_CHARS: usize = 500;
pub(super) const MAX_ROLE_CHARS: usize = 64;
pub(super) const MAX_CLASSES: usize = 32;
pub(super) const MAX_CLASS_NAME_BYTES: usize = 128;
pub(super) const MAX_INSPECTOR_PAYLOAD_BYTES: usize = 64 * 1024;
pub(super) const MAX_BROWSER_COORDINATE: f64 = 100_000.0;
pub(super) const MAX_BROWSER_SIZE: f64 = 16_384.0;
/// Upper bound on a single captured viewport PNG image (16 MiB) before base64 IPC transport.
pub(crate) const MAX_CAPTURE_BYTES: usize = 16 * 1024 * 1024;

const PNG_MAGIC: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct BrowserPickerPayloadWire {
    status: BrowserPickerStatus,
    reason: Option<String>,
    url: Option<String>,
    title: Option<String>,
    selector: Option<String>,
    role: Option<String>,
    accessible_name: Option<String>,
    text_snippet: Option<String>,
    rect: Option<BrowserRect>,
    #[serde(default)]
    classes: Vec<String>,
    #[serde(default)]
    class_count: usize,
}

/// Rejects empty, control-character, or oversized workspace/tab identifiers.
pub(super) fn validate_identity(value: &str, label: &str) -> Result<(), BrowserCommandError> {
    if value.trim().is_empty()
        || value.len() > MAX_WORKSPACE_ID_BYTES.max(MAX_TAB_ID_BYTES)
        || value.chars().any(char::is_control)
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidIdentity,
            format!("Browser {label} identity is invalid"),
        ));
    }
    Ok(())
}

/// Validates an optional opaque browser profile identifier (never accepted as a filesystem path).
pub(super) fn validate_profile_id(value: &str) -> Result<(), BrowserCommandError> {
    if value.trim().is_empty()
        || value.len() > MAX_PROFILE_ID_BYTES
        || value.chars().any(char::is_control)
        || value.contains('/')
        || value.contains('\\')
        || value.contains("..")
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidProfile,
            "Browser profile id must be a short opaque label",
        ));
    }
    Ok(())
}

/// Validates and normalizes an embedded browser URL. Only `http://`, `https://`, and local existing `file://`
/// files are allowed; credentials, control characters, and script/data schemes are refused.
pub(crate) fn normalize_browser_url(
    raw: &str,
    allow_blank: bool,
) -> Result<Option<String>, BrowserCommandError> {
    let value = raw.trim();
    if value.is_empty() {
        return if allow_blank {
            Ok(None)
        } else {
            Err(BrowserCommandError::new(
                BrowserErrorCode::InvalidUrl,
                "Browser URL is required",
            ))
        };
    }
    if value.len() > MAX_BROWSER_URL_BYTES || value.chars().any(char::is_control) {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Browser URL is invalid",
        ));
    }
    if value.eq_ignore_ascii_case("about:blank") && allow_blank {
        return Ok(None);
    }
    let parsed = Url::parse(value).map_err(|_| {
        BrowserCommandError::new(BrowserErrorCode::InvalidUrl, "Browser URL is invalid")
    })?;
    if !parsed.username().is_empty() || parsed.password().is_some() {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Browser addresses cannot include sign-in information",
        ));
    }
    match parsed.scheme() {
        "http" | "https" => Ok(Some(parsed.to_string())),
        "file" => normalize_local_file_url(parsed).map(Some),
        _ => Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Only http, https, and file URLs are allowed",
        )),
    }
}

/// Strict allowlist for opening a tab address in the system browser: only `http://` and `https://`.
/// Refuses `file://` so OS openers can never launch local scripts (such as `.command` files on macOS).
pub(crate) fn validate_external_browser_url(raw: &str) -> Result<String, BrowserCommandError> {
    let trimmed = raw.trim();
    if trimmed.is_empty()
        || trimmed.len() > MAX_BROWSER_URL_BYTES
        || !is_allowed_external_url(trimmed)
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Only http and https addresses open in the external browser",
        ));
    }
    let parsed = Url::parse(trimmed).map_err(|_| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Only http and https addresses open in the external browser",
        )
    })?;
    if !parsed.username().is_empty() || parsed.password().is_some() {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Browser addresses cannot include sign-in information",
        ));
    }
    Ok(parsed.to_string())
}

fn normalize_local_file_url(mut url: Url) -> Result<String, BrowserCommandError> {
    if url
        .host_str()
        .is_some_and(|host| !host.is_empty() && host != "localhost")
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Local file addresses cannot name another computer",
        ));
    }
    if url.query().is_some() {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Local file addresses cannot include a query",
        ));
    }
    let fragment = url.fragment().map(str::to_string);
    url.set_fragment(None);
    let path = url.to_file_path().map_err(|_| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Local file address is invalid",
        )
    })?;
    let metadata = std::fs::metadata(&path).map_err(|error| {
        let message = if error.kind() == std::io::ErrorKind::NotFound {
            "Local file does not exist".to_string()
        } else {
            format!("Local file cannot be opened: {error}")
        };
        BrowserCommandError::new(BrowserErrorCode::InvalidUrl, message)
    })?;
    if !metadata.is_file() {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Local browser address must point to a file",
        ));
    }
    let canonical = std::fs::canonicalize(path).map_err(|error| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            format!("Local file cannot be opened: {error}"),
        )
    })?;
    let mut normalized = Url::from_file_path(canonical).map_err(|_| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidUrl,
            "Local file address is invalid",
        )
    })?;
    normalized.set_fragment(fragment.as_deref());
    Ok(normalized.to_string())
}

/// Checks window-space browser bounds are finite and within safe OS coordinate limits.
pub(super) fn clamp_browser_bounds(
    bounds: BrowserBounds,
) -> Result<BrowserBounds, BrowserCommandError> {
    if !bounds.x.is_finite()
        || !bounds.y.is_finite()
        || !bounds.width.is_finite()
        || !bounds.height.is_finite()
        || bounds.x.abs() > MAX_BROWSER_COORDINATE
        || bounds.y.abs() > MAX_BROWSER_COORDINATE
        || bounds.width <= 0.0
        || bounds.height <= 0.0
        || bounds.width > MAX_BROWSER_SIZE
        || bounds.height > MAX_BROWSER_SIZE
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidBounds,
            "Browser bounds are outside the allowed range",
        ));
    }
    Ok(bounds)
}

/// Computes actual native child-view bounds by fitting any active viewport preset inside the measured host bounds.
pub(super) fn effective_bounds(
    host: BrowserBounds,
    viewport: Option<&BrowserViewport>,
) -> BrowserBounds {
    let Some(viewport) = viewport else {
        return host;
    };
    let target_w = viewport
        .width
        .filter(|w| w.is_finite() && *w > 0.0)
        .map(|w| w.min(host.width))
        .unwrap_or(host.width);
    let target_h = viewport
        .height
        .filter(|h| h.is_finite() && *h > 0.0)
        .map(|h| h.min(host.height))
        .unwrap_or(host.height);
    let offset_x = ((host.width - target_w) / 2.0).max(0.0);
    BrowserBounds {
        x: host.x + offset_x,
        y: host.y,
        width: target_w.max(1.0),
        height: target_h.max(1.0),
    }
}

/// Validates a viewport preset name and optional custom pixel dimensions.
pub(super) fn validate_browser_viewport(
    viewport: &BrowserViewport,
) -> Result<(), BrowserCommandError> {
    if let Some(preset) = viewport.preset.as_deref()
        && !matches!(
            preset,
            "responsive"
                | "mobile-s"
                | "mobile-m"
                | "mobile-l"
                | "tablet"
                | "laptop"
                | "laptop-l"
                | "desktop"
                | "custom"
        )
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidBounds,
            "Browser viewport preset is not supported",
        ));
    }
    for dimension in [viewport.width, viewport.height].into_iter().flatten() {
        if !dimension.is_finite() || dimension <= 0.0 || dimension > MAX_BROWSER_SIZE {
            return Err(BrowserCommandError::new(
                BrowserErrorCode::InvalidBounds,
                "Browser viewport size is outside the allowed range",
            ));
        }
    }
    Ok(())
}

/// Validates a viewport-relative rectangle passed to `inspectRect`.
pub(super) fn validate_inspection_rect(
    rect: BrowserRect,
) -> Result<BrowserRect, BrowserCommandError> {
    if !rect.x.is_finite()
        || !rect.y.is_finite()
        || !rect.width.is_finite()
        || !rect.height.is_finite()
        || rect.x < 0.0
        || rect.y < 0.0
        || rect.width <= 0.0
        || rect.height <= 0.0
        || rect.x > MAX_BROWSER_COORDINATE
        || rect.y > MAX_BROWSER_COORDINATE
        || rect.width > MAX_BROWSER_SIZE
        || rect.height > MAX_BROWSER_SIZE
    {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidBounds,
            "Browser inspection rectangle is outside the allowed range",
        ));
    }
    Ok(rect)
}

/// Enforces non-empty PNG magic bytes, non-zero dimensions, and the `MAX_CAPTURE_BYTES` ceiling.
pub(crate) fn validate_capture_png(
    bytes: &[u8],
    width: u32,
    height: u32,
) -> Result<(), BrowserCommandError> {
    if bytes.is_empty() || width == 0 || height == 0 {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::Native,
            "Captured browser viewport image was empty",
        ));
    }
    if bytes.len() > MAX_CAPTURE_BYTES {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::CaptureTooLarge,
            format!(
                "Captured browser viewport ({} bytes) exceeds the {} MiB limit",
                bytes.len(),
                MAX_CAPTURE_BYTES / (1024 * 1024)
            ),
        ));
    }
    if !bytes.starts_with(&PNG_MAGIC) {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::Native,
            "Captured browser viewport was not a valid PNG image",
        ));
    }
    Ok(())
}

/// Derives a short fallback tab title from a URL before the page reports `document.title`.
pub(super) fn title_from_url(url: Option<&str>) -> String {
    let title = url
        .and_then(|value| Url::parse(value).ok())
        .and_then(|parsed| {
            if parsed.scheme() == "file" {
                parsed.to_file_path().ok().and_then(|path| {
                    path.file_name()
                        .map(|name| name.to_string_lossy().into_owned())
                })
            } else {
                parsed.host_str().map(str::to_string)
            }
        });
    title
        .and_then(|value| bounded_chars(&value, MAX_TITLE_BYTES))
        .unwrap_or_else(|| "New browser tab".to_string())
}

pub(super) fn bounded_chars(value: &str, limit: usize) -> Option<String> {
    let trimmed = value.trim();
    if trimmed.is_empty() {
        return None;
    }
    let bounded: String = trimmed.chars().take(limit).collect();
    (!bounded.is_empty()).then_some(bounded)
}

pub(super) fn bounded_utf8_bytes(value: Option<&str>, limit: usize) -> Option<String> {
    let trimmed = value?.trim();
    if trimmed.is_empty() {
        return None;
    }
    if trimmed.len() <= limit {
        return Some(trimmed.to_string());
    }
    let end = trimmed
        .char_indices()
        .map(|(index, character)| index + character.len_utf8())
        .take_while(|end| *end <= limit)
        .last()
        .unwrap_or(0);
    (end > 0).then(|| trimmed[..end].to_string())
}

pub(super) fn sanitize_rect(rect: Option<BrowserRect>) -> Option<BrowserRect> {
    let rect = rect?;
    (rect.x.is_finite()
        && rect.y.is_finite()
        && rect.width.is_finite()
        && rect.height.is_finite()
        && rect.x.abs() <= MAX_BROWSER_COORDINATE
        && rect.y.abs() <= MAX_BROWSER_COORDINATE
        && rect.width >= 0.0
        && rect.height >= 0.0
        && rect.width <= MAX_BROWSER_SIZE
        && rect.height <= MAX_BROWSER_SIZE)
        .then_some(rect)
}

/// Parses raw JS callback JSON from `browser/inspector.js`, unwrapping WebKitGTK's JSON-string wrapper.
pub(super) fn parse_picker_payload(raw: &str) -> Result<NativePickerPayload, BrowserCommandError> {
    if raw.len() > MAX_INSPECTOR_PAYLOAD_BYTES {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::InvalidPickerPayload,
            "Browser inspector payload is too large",
        ));
    }
    let value: serde_json::Value = serde_json::from_str(raw).map_err(|_| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidPickerPayload,
            "Browser inspector payload is not valid JSON",
        )
    })?;
    let value = match value {
        serde_json::Value::String(inner) => serde_json::from_str(&inner).map_err(|_| {
            BrowserCommandError::new(
                BrowserErrorCode::InvalidPickerPayload,
                "Browser inspector payload is not valid JSON",
            )
        })?,
        value => value,
    };
    let payload: BrowserPickerPayloadWire = serde_json::from_value(value).map_err(|_| {
        BrowserCommandError::new(
            BrowserErrorCode::InvalidPickerPayload,
            "Browser inspector payload has an invalid shape",
        )
    })?;
    Ok(NativePickerPayload {
        status: payload.status,
        reason: payload.reason,
        url: payload.url,
        title: payload.title,
        selector: payload.selector,
        role: payload.role,
        accessible_name: payload.accessible_name,
        text_snippet: payload.text_snippet,
        rect: payload.rect,
        class_count: payload.class_count.max(payload.classes.len()),
        classes: payload.classes,
    })
}

/// Converts a validated inspector payload into bounded `BrowserElementMetadata`.
pub(super) fn metadata_from_payload(payload: NativePickerPayload) -> BrowserElementMetadata {
    let classes: Vec<String> = payload
        .classes
        .into_iter()
        .take(MAX_CLASSES)
        .filter_map(|name| bounded_utf8_bytes(Some(&name), MAX_CLASS_NAME_BYTES))
        .collect();
    BrowserElementMetadata {
        selector: bounded_utf8_bytes(payload.selector.as_deref(), MAX_SELECTOR_BYTES),
        role: bounded_chars(payload.role.as_deref().unwrap_or_default(), MAX_ROLE_CHARS),
        accessible_name: bounded_chars(
            payload.accessible_name.as_deref().unwrap_or_default(),
            MAX_ACCESSIBLE_NAME_CHARS,
        ),
        text_snippet: bounded_chars(
            payload.text_snippet.as_deref().unwrap_or_default(),
            MAX_TEXT_CHARS,
        ),
        rect: sanitize_rect(payload.rect),
        class_count: payload.class_count.min(MAX_CLASSES).max(classes.len()),
        classes,
    }
}

/// Stable fingerprint for an element selection event.
pub(super) fn browser_source_hash(event: &BrowserElementSelectedEvent) -> String {
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    event.workspace_id.hash(&mut hasher);
    event.tab_id.hash(&mut hasher);
    event.generation.hash(&mut hasher);
    event.url.hash(&mut hasher);
    event.title.hash(&mut hasher);
    event.selector.hash(&mut hasher);
    event.accessible_name.hash(&mut hasher);
    event.text_snippet.hash(&mut hasher);
    event.classes.hash(&mut hasher);
    event.class_count.hash(&mut hasher);
    if let Some(rect) = event.rect {
        rect.x.to_bits().hash(&mut hasher);
        rect.y.to_bits().hash(&mut hasher);
        rect.width.to_bits().hash(&mut hasher);
        rect.height.to_bits().hash(&mut hasher);
    }
    format!("{:016x}", hasher.finish())
}

/// Stable fingerprint for a viewport capture still.
pub(super) fn capture_source_hash(tab_id: &str, generation: u64, bytes: &[u8]) -> String {
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    tab_id.hash(&mut hasher);
    generation.hash(&mut hasher);
    bytes.len().hash(&mut hasher);
    bytes[..bytes.len().min(4096)].hash(&mut hasher);
    if bytes.len() > 4096 {
        bytes[bytes.len() - 4096..].hash(&mut hasher);
    }
    format!("{:016x}", hasher.finish())
}

#[cfg(test)]
mod tests {
    use super::bounded_utf8_bytes;

    /// Kind 2 regression: truncating at a byte limit inside a multibyte UTF-8 scalar must stop at
    /// the preceding character boundary without panicking, and return `None` when even the first
    /// character exceeds `limit`.
    #[test]
    fn bounded_utf8_bytes_truncates_on_char_boundary_without_panicking() {
        let mut crossing = "a".repeat(127);
        crossing.push('é'); // 2 UTF-8 bytes crossing the 128-byte limit (127..129)
        assert_eq!(
            bounded_utf8_bytes(Some(&crossing), 128),
            Some("a".repeat(127))
        );
        assert_eq!(bounded_utf8_bytes(Some("é"), 1), None);
        assert_eq!(bounded_utf8_bytes(Some("😀"), 3), None);
        assert_eq!(bounded_utf8_bytes(Some("😀"), 4), Some("😀".into()));
    }
}
