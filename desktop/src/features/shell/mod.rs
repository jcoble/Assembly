//! The window's root shell: `HybridFrame`, which hosts the full-window transparent SvelteKit
//! workbench over native GPUIKit Chat (`SessionPane`), Files (`HybridFilesPane`), and embedded
//! browser (`BrowserHost`) views. Opened by `desktop/src/main.rs`.

pub mod hybrid_frame;
