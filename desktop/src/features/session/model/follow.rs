//! `Follow` decides the one scroll the kit's list doesn't: a sent prompt scrolls to the end and re-engages
//! `FollowMode::Tail` unless the reader scrolled away first. Following the end while a turn writes, stopping when
//! the reader scrolls, and "Jump to latest" are the kit's MessageScroller.

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Follow {
    /// True between `Send` and its confirmed `UserItem` (cleared if the reader scrolls away first).
    pending_send: bool,
}

/// What happened to the timeline.
#[derive(Clone, Debug, PartialEq)]
pub enum FollowEvent {
    Send,
    /// A user item arrived, with its key.
    UserItem(String),
    /// The reader scrolled away from the tail before the prompt arrived: leave the view where they put it.
    ReaderInput,
}

/// What the timeline does about it.
#[derive(Clone, Debug, PartialEq)]
pub enum FollowStep {
    None,
    /// Scroll to the bottom of the transcript and engage tail-following.
    ScrollToEnd,
}

impl Follow {
    /// Returns the scroll action to take in response to a send, incoming user item, or reader scroll.
    pub fn on(&mut self, event: FollowEvent) -> FollowStep {
        match event {
            FollowEvent::Send => {
                self.pending_send = true;
                return FollowStep::ScrollToEnd;
            }
            FollowEvent::UserItem(_) if self.pending_send => {
                self.pending_send = false;
                return FollowStep::ScrollToEnd;
            }
            FollowEvent::UserItem(_) => {}
            FollowEvent::ReaderInput => self.pending_send = false,
        }
        FollowStep::None
    }
}
