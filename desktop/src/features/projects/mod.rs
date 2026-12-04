//! Projects collection and Composer picker, alongside the isolated sample screen used by the preview.
mod project_dialog;
mod projects_screen;
mod sample;
pub use projects_screen::{ProjectsEvent, ProjectsSampleScreen};
pub use sample::Machine;

// Renaming it would only conflict with the open branches, for a lint about the look of a path.
#[allow(clippy::module_inception)]
pub mod projects;

pub mod project_chooser;
