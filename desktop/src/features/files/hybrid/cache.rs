//! Bounded in-memory LRU cache of loaded file trees so switching back to a recently visited session paints its
//! expanded tree, selection, and scroll offset on frame 1 while background revalidation refreshes changed folders.
//!
//! Owned by `HybridFilesPane`. Never exceeds `MAX_WORKSPACES` entries or `MAX_TOTAL_ENTRIES` total `FileEntry`
//! items across all cached workspaces (~250 KB ceiling).

use std::collections::{HashMap, VecDeque};

use crate::features::files::entry::{FileListing, FileOwnership};

/// Maximum number of workspaces retained in memory at once.
pub const MAX_WORKSPACES: usize = 6;
/// Maximum cumulative `FileEntry` count retained across every cached workspace combined.
pub const MAX_TOTAL_ENTRIES: usize = 2_000;

/// Snapshot of one workspace's loaded tree and view preferences stored in `FilesTreeCache`.
#[derive(Clone, Debug)]
pub struct CachedWorkspace {
    pub listings: HashMap<String, FileListing>,
    pub expanded_paths: Vec<String>,
    pub selected_path: Option<String>,
    pub scroll_y: f32,
    pub include_excluded: bool,
    pub descending: bool,
    /// Cached `FileOwnership` so warm switches to mirrored remote sessions immediately keep `checkout_root`.
    pub owner: Option<FileOwnership>,
    /// Cached sum of `entries.len()` across `listings` so eviction stays O(1).
    pub entry_count: usize,
}

impl CachedWorkspace {
    /// Builds a cache entry and computes its total `FileEntry` count from `listings`.
    pub fn new(
        listings: HashMap<String, FileListing>,
        expanded_paths: Vec<String>,
        selected_path: Option<String>,
        scroll_y: f32,
        include_excluded: bool,
        descending: bool,
    ) -> Self {
        let entry_count = listings.values().map(|listing| listing.entries.len()).sum();
        Self {
            listings,
            expanded_paths,
            selected_path,
            scroll_y,
            include_excluded,
            descending,
            owner: None,
            entry_count,
        }
    }

    /// Attaches resolved `FileOwnership` to this cached workspace snapshot.
    pub fn with_owner(mut self, owner: Option<FileOwnership>) -> Self {
        self.owner = owner;
        self
    }
}

/// Bounded LRU cache keyed by workspace/view identity (`session:...` or `view:...`).
#[derive(Default)]
pub struct FilesTreeCache {
    /// Least-recently-used at the front, most-recently-used at the back.
    entries: VecDeque<(String, CachedWorkspace)>,
    total_entries: usize,
}

impl FilesTreeCache {
    /// Returns a cloned snapshot for `key` and marks it most-recently-used.
    pub fn get(&mut self, key: &str) -> Option<CachedWorkspace> {
        let pos = self.entries.iter().position(|(k, _)| k == key)?;
        let item = self.entries.remove(pos)?;
        let value = item.1.clone();
        self.entries.push_back(item);
        Some(value)
    }

    /// Inserts or updates `key` as most-recently-used, evicting oldest entries until both workspace and entry caps hold.
    /// A single workspace larger than `MAX_TOTAL_ENTRIES` is not cached so the memory ceiling is never breached.
    pub fn put(&mut self, key: String, mut entry: CachedWorkspace) {
        entry.entry_count = entry
            .listings
            .values()
            .map(|listing| listing.entries.len())
            .sum();
        self.remove(&key);
        if entry.entry_count > MAX_TOTAL_ENTRIES {
            return;
        }
        self.total_entries += entry.entry_count;
        self.entries.push_back((key, entry));
        self.evict_to_budget();
    }

    /// Drops `key` from the cache if present.
    pub fn remove(&mut self, key: &str) {
        if let Some(pos) = self.entries.iter().position(|(k, _)| k == key)
            && let Some((_, removed)) = self.entries.remove(pos)
        {
            self.total_entries = self.total_entries.saturating_sub(removed.entry_count);
        }
    }

    /// Number of workspaces currently held in cache.
    #[cfg(test)]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    /// Cumulative `FileEntry` count across every cached workspace.
    #[cfg(test)]
    pub fn total_entries(&self) -> usize {
        self.total_entries
    }

    /// Workspace keys in LRU-to-MRU order, for tests.
    #[cfg(test)]
    pub fn keys(&self) -> Vec<&str> {
        self.entries.iter().map(|(k, _)| k.as_str()).collect()
    }

    fn evict_to_budget(&mut self) {
        while self.entries.len() > MAX_WORKSPACES || self.total_entries > MAX_TOTAL_ENTRIES {
            let Some((_, evicted)) = self.entries.pop_front() else {
                self.total_entries = 0;
                break;
            };
            self.total_entries = self.total_entries.saturating_sub(evicted.entry_count);
        }
    }
}
