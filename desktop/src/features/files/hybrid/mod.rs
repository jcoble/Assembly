//! Native GPUIKit Files pane for the hybrid workbench (`ASSEMBLY_HYBRID_SHELL=1`).
//!
//! Hosted by `HybridFrame` inside SvelteKit's transparent `#native-files-slot` cutout. Uses `gpui::uniform_list`
//! directly over `FileTree` for zero-clone virtualized rendering, bounded LRU warm session switching, single-RTT
//! `files/listBatch` cold restores, debounced workspace persistence, and native `files/search` filtering.

mod actions;
mod cache;
mod events;
mod loader;
mod pane;
mod persistence;
mod render;
mod rows;
mod rpc;
mod search;
mod target;

#[cfg(test)]
mod lifecycle_tests;
#[cfg(test)]
mod tests;

pub use pane::HybridFilesPane;
pub use target::FilesTarget;
