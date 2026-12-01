//! `FileTree` owns what the Files pane knows of a session's folder: each loaded folder's entries, which folders are
//! open, which are loading and why one failed. It draws nothing; the pane loads what it asks for and draws `rows`.

use std::collections::{HashMap, HashSet};

use super::entry::{FileEntry, FileListing, PageCursor};

/// One line of the tree, in drawing order.
#[derive(Debug)]
pub enum Row<'a> {
    Entry {
        entry: &'a FileEntry,
        depth: usize,
        open: bool,
    },
    /// The folder above is loading.
    Loading {
        depth: usize,
    },
    Failed {
        depth: usize,
        message: &'a str,
    },
    /// The folder above held more than the backend answers at once.
    Truncated {
        depth: usize,
        dir: &'a str,
    },
}

/// One line drawn by the hybrid Files pane, including an explicit empty-folder row when an expanded folder has no items.
#[derive(Debug)]
pub enum HybridRow<'a> {
    Entry {
        entry: &'a FileEntry,
        depth: usize,
        open: bool,
    },
    /// An expanded folder whose loaded listing has zero entries.
    Empty {
        depth: usize,
    },
    /// The folder above is loading.
    Loading {
        depth: usize,
    },
    Failed {
        depth: usize,
        message: &'a str,
    },
    /// The folder above held more than the backend answers at once.
    Truncated {
        depth: usize,
        dir: &'a str,
    },
}

pub enum RevealStep {
    Load {
        dir: String,
        cursor: Option<PageCursor>,
    },
    Waiting,
    Ready,
    Missing,
}

/// The root folder is "", as `files/list` takes it.
#[derive(Default)]
pub struct FileTree {
    loaded: HashMap<String, FileListing>,
    open: HashSet<String>,
    loading: HashSet<String>,
    failed: HashMap<String, String>,
}

impl FileTree {
    /// Starts loading the root and returns it, for the pane to load.
    pub fn start(&mut self) -> &'static str {
        *self = Self::default();
        self.loading.insert(String::new());
        ""
    }

    /// Opens or closes a folder. Opening one that isn't loaded starts loading it and returns it; closing one drops
    /// its load, so the pane drops its call.
    pub fn toggle(&mut self, dir: &str) -> Option<String> {
        if self.open.remove(dir) {
            let prefix = dir.to_owned() + "/";
            self.loading
                .retain(|path| path != dir && !path.starts_with(&prefix));
            self.open.retain(|path| !path.starts_with(&prefix));
            self.loaded
                .retain(|path, _| path != dir && !path.starts_with(&prefix));
            self.failed
                .retain(|path, _| path != dir && !path.starts_with(&prefix));
            return None;
        }
        self.open.insert(dir.to_string());
        if self.loaded.contains_key(dir) {
            return None;
        }
        self.failed.remove(dir);
        self.loading.insert(dir.to_string());
        Some(dir.to_string())
    }

    pub fn more(&mut self, dir: &str) -> Option<PageCursor> {
        if self.loading.contains(dir) {
            return None;
        }
        let cursor = self.loaded.get(dir)?.next_cursor.clone()?;
        self.failed.remove(dir);
        self.loading.insert(dir.to_owned());
        Some(cursor)
    }

    /// Takes a folder's answer; one for a folder no longer loading is dropped.
    pub fn loaded(&mut self, dir: &str, answer: Result<FileListing, String>) {
        if !self.loading.remove(dir) {
            return;
        }
        match answer {
            Ok(listing) => {
                if let Some(previous) = self.loaded.get_mut(dir) {
                    let mut paths: HashSet<_> =
                        previous.entries.iter().map(|e| e.path.clone()).collect();
                    previous.entries.extend(
                        listing
                            .entries
                            .into_iter()
                            .filter(|e| paths.insert(e.path.clone())),
                    );
                    previous.truncated = listing.truncated;
                    previous.next_cursor = listing.next_cursor;
                } else {
                    self.loaded.insert(dir.to_string(), listing);
                }
            }
            Err(message) => {
                self.failed.insert(dir.to_string(), message);
            }
        }
    }

    pub fn entry_state(&self, path: &str) -> Option<(bool, bool)> {
        self.rows().into_iter().find_map(|row| match row {
            Row::Entry { entry, open, .. } if entry.path == path => {
                Some((entry.is_directory, open))
            }
            _ => None,
        })
    }

    pub fn adjacent(&self, selected: Option<&str>, delta: i32) -> Option<(String, bool, usize)> {
        let entries: Vec<_> = self
            .rows()
            .into_iter()
            .enumerate()
            .filter_map(|(ix, row)| match row {
                Row::Entry { entry, .. } => Some((entry.path.clone(), entry.is_directory, ix)),
                _ => None,
            })
            .collect();
        if entries.is_empty() {
            return None;
        }
        let at =
            selected.and_then(|selected| entries.iter().position(|(path, _, _)| path == selected));
        let index = at
            .map(|at| (at as i64 + i64::from(delta)).clamp(0, entries.len() as i64 - 1) as usize)
            .unwrap_or(0);
        Some(entries[index].clone())
    }

    pub fn reveal_failed(&self, path: &str) -> bool {
        self.failed.keys().any(|failed| {
            failed.is_empty() || path == failed || path.starts_with(&(failed.clone() + "/"))
        })
    }

    pub fn expanded_paths(&self) -> Vec<String> {
        let mut paths: Vec<_> = self.open.iter().cloned().collect();
        paths.sort();
        paths
    }

    /// Loads only the pages needed to reveal a folder, keeping its ancestors expanded.
    pub fn reveal(&mut self, path: &str) -> RevealStep {
        self.reveal_path(path, true)
    }
    pub fn reveal_entry(&mut self, path: &str) -> RevealStep {
        self.reveal_path(path, false)
    }
    fn reveal_path(&mut self, path: &str, expand_last: bool) -> RevealStep {
        let mut parent = String::new();
        let mut parts = path.split('/').filter(|part| !part.is_empty()).peekable();
        while let Some(part) = parts.next() {
            if self.loading.contains(&parent) {
                return RevealStep::Waiting;
            }
            let Some(listing) = self.loaded.get(&parent) else {
                return RevealStep::Missing;
            };
            let target = if parent.is_empty() {
                part.to_string()
            } else {
                format!("{parent}/{part}")
            };
            let last = parts.peek().is_none();
            if !listing
                .entries
                .iter()
                .any(|entry| entry.path == target && (entry.is_directory || (last && !expand_last)))
            {
                return match self.more(&parent) {
                    Some(cursor) => RevealStep::Load {
                        dir: parent,
                        cursor: Some(cursor),
                    },
                    None => RevealStep::Missing,
                };
            }
            if last && !expand_last {
                return RevealStep::Ready;
            }
            self.open.insert(target.clone());
            if self.failed.contains_key(&target) {
                return RevealStep::Missing;
            }
            if !self.loaded.contains_key(&target) {
                if !self.loading.insert(target.clone()) {
                    return RevealStep::Waiting;
                }
                return RevealStep::Load {
                    dir: target,
                    cursor: None,
                };
            }
            parent = target;
        }
        RevealStep::Ready
    }

    /// Whether the root's load failed, so showing the tree again retries it (its folder may exist by now).
    pub fn root_failed(&self) -> bool {
        self.failed.contains_key("")
    }

    /// The root folder's failure message, if the root failed to load.
    pub fn root_error(&self) -> Option<&str> {
        self.failed.get("").map(String::as_str)
    }

    /// True once the root directory listing has been loaded into the tree.
    pub fn is_root_loaded(&self) -> bool {
        self.loaded.contains_key("")
    }

    /// True when the root directory has loaded with zero entries and is neither loading nor failed.
    pub fn is_root_empty(&self) -> bool {
        self.loaded
            .get("")
            .is_some_and(|listing| listing.entries.is_empty())
            && !self.loading.contains("")
            && !self.failed.contains_key("")
    }

    /// True while any directory in the tree has an in-flight load.
    pub fn is_loading(&self) -> bool {
        !self.loading.is_empty()
    }

    /// Stops displaying loading placeholders after an explicit user stop or cancellation.
    pub fn clear_loading(&mut self) {
        self.loading.clear();
    }

    /// Clones every loaded directory listing so warm workspace switching can paint the tree in one frame.
    pub fn snapshot_listings(&self) -> HashMap<String, FileListing> {
        self.loaded.clone()
    }

    /// Commits a batched directory restore atomically so all saved expanded folders appear together in one frame.
    /// Expanded paths whose folder or ancestor is missing from `listings` are pruned automatically.
    pub fn restore_atomic(
        &mut self,
        listings: HashMap<String, FileListing>,
        expanded: impl IntoIterator<Item = String>,
    ) {
        self.loaded = listings;
        self.loading.clear();
        self.failed.clear();
        self.open.clear();
        for dir in expanded {
            if !dir.is_empty() && self.loaded.contains_key(&dir) && self.ancestors_present(&dir) {
                self.open.insert(dir);
            }
        }
    }

    /// Silently refreshes loaded folders from a background batch without collapsing or flickering open folders.
    /// Any directory reported in `missing` (and its descendants) is removed from both `loaded` and `open`.
    pub fn merge_listings(&mut self, listings: HashMap<String, FileListing>, missing: &[String]) {
        for dir in missing {
            let prefix = format!("{dir}/");
            self.loaded
                .retain(|path, _| path != dir && !path.starts_with(&prefix));
            self.open
                .retain(|path| path != dir && !path.starts_with(&prefix));
            self.loading
                .retain(|path| path != dir && !path.starts_with(&prefix));
            self.failed
                .retain(|path, _| path != dir && !path.starts_with(&prefix));
        }
        for (dir, listing) in listings {
            self.loading.remove(&dir);
            self.failed.remove(&dir);
            self.loaded.insert(dir, listing);
        }
        // Drop any open folder whose parent listing no longer reports it as a directory.
        let keep_open: HashSet<String> = self
            .open
            .iter()
            .filter(|dir| self.ancestors_present(dir))
            .cloned()
            .collect();
        self.open = keep_open;
    }

    fn ancestors_present(&self, dir: &str) -> bool {
        let mut parent = String::new();
        for part in dir.split('/').filter(|part| !part.is_empty()) {
            let target = if parent.is_empty() {
                part.to_string()
            } else {
                format!("{parent}/{part}")
            };
            let Some(listing) = self.loaded.get(&parent) else {
                return false;
            };
            let in_page = listing
                .entries
                .iter()
                .any(|entry| entry.path == target && entry.is_directory);
            // When `parent` is truncated (>500 entries), a saved expanded subfolder past entry 500
            // won't appear in page 1 even though `files/listBatch` returned its listing in `self.loaded`.
            let confirmed_beyond_page = listing.truncated && self.loaded.contains_key(&target);
            if !in_page && !confirmed_beyond_page {
                return false;
            }
            parent = target;
        }
        true
    }

    /// The lines drawn by `HybridFilesPane`, including `HybridRow::Empty` inside expanded empty directories.
    pub fn hybrid_rows(&self) -> Vec<HybridRow<'_>> {
        let mut rows = Vec::new();
        self.push_hybrid(&mut rows, "", 0);
        rows
    }

    fn push_hybrid<'a>(&'a self, rows: &mut Vec<HybridRow<'a>>, dir: &'a str, depth: usize) {
        if let Some(listing) = self.loaded.get(dir) {
            if !dir.is_empty()
                && listing.entries.is_empty()
                && !self.loading.contains(dir)
                && !self.failed.contains_key(dir)
                && !listing.truncated
            {
                rows.push(HybridRow::Empty { depth });
                return;
            }
            for entry in &listing.entries {
                let open = entry.is_directory && self.open.contains(&entry.path);
                rows.push(HybridRow::Entry { entry, depth, open });
                if open {
                    self.push_hybrid(rows, &entry.path, depth + 1);
                }
            }
            if self.loading.contains(dir) {
                rows.push(HybridRow::Loading { depth });
            } else {
                if let Some(message) = self.failed.get(dir) {
                    rows.push(HybridRow::Failed { depth, message });
                }
                if listing.truncated {
                    rows.push(HybridRow::Truncated { depth, dir });
                }
            }
        } else if self.loading.contains(dir) {
            rows.push(HybridRow::Loading { depth });
        } else if let Some(message) = self.failed.get(dir) {
            rows.push(HybridRow::Failed { depth, message });
        }
    }

    /// Moves selection up/down across `hybrid_rows`, returning `(path, is_directory, hybrid_row_index)`.
    pub fn hybrid_adjacent(
        &self,
        selected: Option<&str>,
        delta: i32,
    ) -> Option<(String, bool, usize)> {
        let entries: Vec<_> = self
            .hybrid_rows()
            .into_iter()
            .enumerate()
            .filter_map(|(ix, row)| match row {
                HybridRow::Entry { entry, .. } => {
                    Some((entry.path.clone(), entry.is_directory, ix))
                }
                _ => None,
            })
            .collect();
        if entries.is_empty() {
            return None;
        }
        let at =
            selected.and_then(|selected| entries.iter().position(|(path, _, _)| path == selected));
        let index = at
            .map(|at| (at as i64 + i64::from(delta)).clamp(0, entries.len() as i64 - 1) as usize)
            .unwrap_or(0);
        Some(entries[index].clone())
    }

    /// Index of `path` in `hybrid_rows`, for scrolling directly to a selected/revealed entry.
    pub fn hybrid_entry_index(&self, path: &str) -> Option<usize> {
        self.hybrid_rows()
            .into_iter()
            .position(|row| matches!(row, HybridRow::Entry { entry, .. } if entry.path == path))
    }

    /// The lines to draw: the root's entries, each open folder's under it.
    pub fn rows(&self) -> Vec<Row<'_>> {
        let mut rows = Vec::new();
        self.push(&mut rows, "", 0);
        rows
    }

    fn push<'a>(&'a self, rows: &mut Vec<Row<'a>>, dir: &'a str, depth: usize) {
        if let Some(listing) = self.loaded.get(dir) {
            for entry in &listing.entries {
                let open = entry.is_directory && self.open.contains(&entry.path);
                rows.push(Row::Entry { entry, depth, open });
                if open {
                    self.push(rows, &entry.path, depth + 1);
                }
            }
            if self.loading.contains(dir) {
                rows.push(Row::Loading { depth });
            } else {
                if let Some(message) = self.failed.get(dir) {
                    rows.push(Row::Failed { depth, message });
                }
                if listing.truncated {
                    rows.push(Row::Truncated { depth, dir });
                }
            }
        } else if self.loading.contains(dir) {
            rows.push(Row::Loading { depth });
        } else if let Some(message) = self.failed.get(dir) {
            rows.push(Row::Failed { depth, message });
        }
    }
}

#[cfg(test)]
#[path = "file_tree_tests.rs"]
mod tests;
