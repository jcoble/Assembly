//! One folder per feature, `features/<feature>/`, which never uses another feature's folder.

pub mod board;
pub mod changes;
pub mod files;
pub mod meter;
#[allow(dead_code)]
pub mod palette;
pub mod projects;
pub mod remote_install;
pub mod session;
pub mod sessions;
pub mod settings;
pub mod shell;
pub mod source_control;
pub mod tasks;
pub mod terminal;
pub mod worktrees;

#[allow(dead_code)]
pub mod component_gallery;
#[allow(dead_code)]
pub mod preview_screen;
pub mod workspaces;
