//! `Appearance` is what Settings saves for how the window looks and how code reads: the theme, the interface and code
//! faces, the interface size, and the editor's and terminal's own text. Each value is one key among the backend's
//! preferences; a missing, reset (null) or unreadable value reads as its default. Replaces settingsStore.svelte.ts's
//! appearance, editor and terminal sections.

use std::collections::HashMap;

use gpui_kit::{Pixels, SharedString, px};
use serde_json::Value;

pub use super::number_setting::NumberSetting;
use crate::core::theme::text::TextRole;
use crate::core::theme::theme_id::ThemeId;

pub const THEME: &str = "appearance.theme";
pub const UI_FONT: &str = "appearance.uiFont";
pub const CODE_FONT: &str = "appearance.codeFont";
pub const EDITOR_FONT: &str = "editor.fontFamily";
pub const TERMINAL_FONT: &str = "terminal.fontFamily";
pub const TERMINAL_CURSOR_BLINK: &str = "terminal.cursorBlink";
/// The SvelteKit hybrid Settings payload persisted under one JSON preference key.
pub const WORKBENCH_SETTINGS: &str = "workbench.settings";

/// The ranges are the old app's sliders (SettingsDialog.svelte:932-1017).
pub const UI_FONT_SIZE: NumberSetting = NumberSetting {
    key: "appearance.uiFontSize",
    min: 11.,
    max: 18.,
    step: 1.,
    default: 16.,
    unit: "px",
};
/// Interface leading; chat keeps its own reading ratio.
pub const UI_LINE_HEIGHT: NumberSetting = NumberSetting {
    key: "appearance.uiLineHeight",
    min: 1.2,
    max: 1.8,
    step: 0.05,
    default: 1.45,
    unit: "×",
};
pub const EDITOR_FONT_SIZE: NumberSetting = NumberSetting {
    key: "editor.fontSize",
    min: 10.,
    max: 24.,
    step: 1.,
    default: 13.,
    unit: "px",
};
/// In pixels. The default is the file view's and the diff's row height before this setting.
pub const EDITOR_LINE_HEIGHT: NumberSetting = NumberSetting {
    key: "editor.lineHeight",
    min: 14.,
    max: 36.,
    step: 1.,
    default: 20.,
    unit: "px",
};
pub const TERMINAL_FONT_SIZE: NumberSetting = NumberSetting {
    key: "terminal.fontSize",
    min: 10.,
    max: 24.,
    step: 1.,
    default: 15.,
    unit: "px",
};
/// A multiplier of the font size, as the terminal takes it.
pub const TERMINAL_LINE_HEIGHT: NumberSetting = NumberSetting {
    key: "terminal.lineHeight",
    min: 1.,
    max: 2.,
    step: 0.1,
    default: 1.2,
    unit: "×",
};

/// GPUI's name for the face the system draws its own interface in.
pub const SYSTEM_FONT: &str = ".SystemUIFont";
/// The kit's code face on the Mac.
pub const DEFAULT_CODE_FONT: &str = "Menlo";

#[derive(Clone, Debug, Default)]
pub struct Appearance {
    saved: HashMap<String, Value>,
}

impl Appearance {
    /// Takes one saved preference, from the backend's topic or a save just made.
    pub fn set(&mut self, key: String, value: Value) {
        if key == WORKBENCH_SETTINGS {
            self.apply_workbench_settings(&value);
        }
        self.saved.insert(key, value);
    }

    /// Mirrors the SvelteKit hybrid shell's appearance values into GPUI's preference keys so Chat tracks
    /// Settings changes live (theme, font families, and interface font size).
    pub fn apply_web_appearance(
        &mut self,
        theme_id: Option<&str>,
        app_font_size: Option<f64>,
        ui_font_id: Option<&str>,
        mono_font_id: Option<&str>,
    ) {
        if let Some(theme) = theme_id.map(map_web_theme_id) {
            self.saved.insert(THEME.into(), Value::String(theme.into()));
        }
        if let Some(size) = app_font_size.and_then(serde_json::Number::from_f64) {
            self.saved
                .insert(UI_FONT_SIZE.key.into(), Value::Number(size));
        }
        if let Some(font) = ui_font_id {
            let value = map_web_ui_font(font).map_or(Value::Null, Value::String);
            self.saved.insert(UI_FONT.into(), value);
        }
        if let Some(font) = mono_font_id {
            let value = map_web_mono_font(font).map_or(Value::Null, Value::String);
            self.saved.insert(CODE_FONT.into(), value);
        }
    }

    /// Unpacks the nested `workbench.settings` object written by SvelteKit Settings into the scalar keys GPUI reads.
    pub fn apply_workbench_settings(&mut self, value: &Value) {
        let Some(root) = value.as_object() else {
            return;
        };
        if let Some(appearance) = root.get("appearance").and_then(Value::as_object) {
            self.apply_web_appearance(
                appearance.get("themeId").and_then(Value::as_str),
                appearance.get("appFontSize").and_then(Value::as_f64),
                appearance.get("uiFontId").and_then(Value::as_str),
                appearance.get("monoFontId").and_then(Value::as_str),
            );
        }
    }

    /// The saved value for a setting with a type-specific reader.
    pub(crate) fn saved_value(&self, key: &str) -> Option<&Value> {
        self.saved.get(key)
    }

    /// Whether the terminal's cursor blinks; on unless saved off.
    pub fn terminal_cursor_blink(&self) -> bool {
        (self.saved.get(TERMINAL_CURSOR_BLINK))
            .and_then(Value::as_bool)
            .unwrap_or(true)
    }

    pub fn number(&self, setting: &NumberSetting) -> f32 {
        setting.read(self.saved.get(setting.key))
    }

    /// Text sizes share the interface scale; line height follows the selected role.
    pub fn ui_text(&self, role: TextRole) -> (Pixels, Pixels) {
        role.metrics(self.number(&UI_FONT_SIZE), self.number(&UI_LINE_HEIGHT))
    }

    pub fn theme(&self) -> ThemeId {
        self.saved
            .get(THEME)
            .and_then(Value::as_str)
            .map_or(ThemeId::DEFAULT, ThemeId::resolve)
    }

    /// The face saved under `key`, when one is.
    pub fn font(&self, key: &str) -> Option<SharedString> {
        let name = self.saved.get(key)?.as_str()?.trim();
        (!name.is_empty()).then(|| SharedString::from(name.to_string()))
    }

    pub fn ui_font(&self) -> SharedString {
        self.font(UI_FONT).unwrap_or(SYSTEM_FONT.into())
    }

    /// The shared code face: paths, commands and code outside the editor, and the editor's and terminal's until
    /// they're given their own.
    pub fn code_font(&self) -> SharedString {
        self.font(CODE_FONT).unwrap_or(DEFAULT_CODE_FONT.into())
    }

    pub fn editor_font(&self) -> SharedString {
        self.font(EDITOR_FONT).unwrap_or_else(|| self.code_font())
    }

    pub fn terminal_font(&self) -> SharedString {
        self.font(TERMINAL_FONT).unwrap_or_else(|| self.code_font())
    }

    /// The terminal's face, text size and line height.
    pub fn terminal_text(&self) -> (SharedString, Pixels, Pixels) {
        let size = self.number(&TERMINAL_FONT_SIZE);
        let line_height = size * self.number(&TERMINAL_LINE_HEIGHT);
        (self.terminal_font(), px(size), px(line_height))
    }
}

/// Maps SvelteKit's theme id onto the matching GPUI shell theme id.
/// ThemeMirror entries (`amy`, `ayu-light`, `cobalt`, `rose-pine-dawn`, `tomorrow`) keep the dark Assembly shell
/// in `web/src/shared/theme/themeRegistry.ts`, so GPUI stays on `assembly` too instead of flipping to a light card.
fn map_web_theme_id(id: &str) -> &'static str {
    match id {
        "houston" => "houston",
        "dracula" => "dracula",
        "tokyo-night" => "tokyo-night",
        "graphite" => "graphite",
        "assembly-light" => "assembly-light",
        _ => "assembly",
    }
}

/// Maps SvelteKit's UI font preset id (or raw installed family name) onto a GPUI font family (`None` = system font).
fn map_web_ui_font(id: &str) -> Option<String> {
    match id.trim() {
        "" | "system" => None,
        "inter" => Some("Inter".into()),
        "figtree" => Some("Figtree".into()),
        "manrope" => Some("Manrope".into()),
        "dm-sans" => Some("DM Sans".into()),
        "plus-jakarta" => Some("Plus Jakarta Sans".into()),
        family => Some(family.into()),
    }
}

/// Maps SvelteKit's mono font preset id (or raw installed family name) onto a GPUI code font (`None` = default Menlo).
fn map_web_mono_font(id: &str) -> Option<String> {
    match id.trim() {
        "" | "system" | "menlo" => None,
        "jetbrains-mono" => Some("JetBrains Mono".into()),
        "fira-code" => Some("Fira Code".into()),
        "geist-mono" => Some("Geist Mono".into()),
        family => Some(family.into()),
    }
}

#[cfg(test)]
#[path = "appearance_tests.rs"]
mod tests;
