//! Settings: the page that sets how the window looks and how code reads, and lists the machines. It opens from the
//! Home button's menu, the palette and Cmd-, (Ctrl-, elsewhere), all through the `OpenSettings` intent. Replaces
//! mac-command-bar's shell/settings/.

#[cfg_attr(not(test), allow(dead_code))]
pub(crate) mod connections;
#[cfg_attr(not(test), allow(dead_code))]
mod fonts;
#[cfg_attr(not(test), allow(dead_code))]
mod machine_edits;
#[cfg_attr(not(test), allow(dead_code))]
mod machine_update_buttons;
#[cfg_attr(not(test), allow(dead_code))]
mod page_content;
pub mod preview;
#[cfg_attr(not(test), allow(dead_code))]
mod row;
#[cfg_attr(not(test), allow(dead_code))]
mod search;
#[cfg_attr(not(test), allow(dead_code))]
mod section;
#[allow(dead_code)]
mod settings_page;
pub mod sign_in_panel;
#[cfg_attr(not(test), allow(dead_code))]
mod ssh_picker;

#[allow(dead_code)]
use gpui_kit::*;

#[allow(dead_code)]
use crate::core::commands::command_registry::CommandRegistry;
#[allow(dead_code)]
use crate::core::intents::open_settings::OpenSettings;
#[allow(dead_code)]
use settings_page::SettingsPage;

/// Binds `secondary-,` to `OpenSettings`, lists it in the palette, and opens the page in the active window.
#[allow(dead_code)]
pub fn init(cx: &mut App) {
    let open = KeyBinding::load("secondary-,", Box::new(OpenSettings), None, false, None, cx);
    cx.bind_keys([open.expect("the settings key binding parses")]);
    cx.on_action(|_: &OpenSettings, cx| {
        // A key press or a menu click runs this while its window is being updated, so the window is updated once
        // that's done.
        if let Some(window) = cx.active_window() {
            cx.defer(move |cx| {
                _ = window.update(cx, |_, window, cx| SettingsPage::open(window, cx))
            });
        }
    });
    CommandRegistry::add("Open settings", Box::new(OpenSettings), cx);
}
