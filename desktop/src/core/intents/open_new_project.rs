//! `OpenNewProject`: asks the unified SvelteKit Project Setup modal to open, optionally pre-selecting a
//! machine and recording whether the Composer picker or the Command Palette triggered it.

use gpui_kit::*;

#[derive(Clone, PartialEq, Action)]
#[action(namespace = intents, no_json)]
pub struct OpenNewProject {
    pub machine: Option<String>,
    /// Origin surface sent to SvelteKit (`"composer"` or `"command_palette"`).
    pub source: SharedString,
}

impl OpenNewProject {
    /// Opens the Project Setup modal from the Command Palette with no pre-selected remote machine.
    pub fn from_command_palette() -> Self {
        Self {
            machine: None,
            source: "command_palette".into(),
        }
    }

    /// Opens the Project Setup modal from the Composer project picker, pre-selecting `machine` when set.
    pub fn from_composer(machine: Option<String>) -> Self {
        Self {
            machine,
            source: "composer".into(),
        }
    }
}
