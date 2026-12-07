//! `Composer` owns the draft (a multi-line kit input: Enter sends, Shift-Enter adds a line) and each session's unsent
//! draft while the window runs. Send is `send/send` with the draft and a clientId, which a retry of the same text
//! reuses. While a turn runs, a send steers it and one Stop in Send's place stops it (`send/stop` with the run id). The
//! gauge shows how full the agent's context window is (capsule/context_gauge.rs), and the agent's settings pills and
//! "/" commands come from its config (composer_config.rs). Images attach by drop, paste or the picker
//! and upload at once (composer_attach.rs); a send waits until each has uploaded. A prompt stays pending until its
//! own pushed user row arrives. Drawn in composer_render.rs. Replaces Composer.svelte.

use std::collections::HashMap;
use std::rc::Rc;

use gpui_kit::component::input::{InputEvent, TextareaState};
use gpui_kit::*;
use serde_json::json;

use super::agent_config::{AgentConfig, ConfigOption};
use super::answer_panel::AnswerPanel;
use super::attachment::{Attachment, AttachmentState};
use super::config_labels::{approval_label, effort_label, model_label};
use super::config_pills::{Grouped, shown};
use super::context_meter::ContextMeter;
use super::shape::{Lock, hint};
use crate::core::engine::EngineFeed;
use crate::features::session::client::session_client::{CallError, SessionClient};
use crate::features::session::context::live_facts::DraftImage;
use crate::features::session::model::session_view::ContextReport;

pub struct Composer {
    client: Rc<dyn SessionClient>,
    start_draft: Option<start::StartDraft>,
    initial_upload: Option<std::rc::Weak<()>>,
    session: Option<String>,
    session_key: Option<crate::core::engine::SessionKey>,
    expected_source: Option<crate::core::socket::row_source::ExpectedRowSource>,
    source_valid: bool,
    source_serial: u64,
    /// Identifies this visit, including leaving and returning to the same session.
    target_generation: u64,
    owner: Option<(String, Option<String>, String)>,
    advertised_target: Option<String>,
    backend_connected: bool,
    _target: Option<Task<()>>,
    _warm: Option<Task<()>>,
    _connection: Option<Subscription>,
    draft: Entity<TextareaState>,
    /// The other sessions' unsent drafts, by session id.
    drafts: HashMap<crate::core::engine::SessionKey, (String, Vec<Attachment>)>,
    attachments: Vec<Attachment>,
    /// Each attachment's upload while it goes, by its id; a chip removed drops its upload.
    uploads: HashMap<u64, Task<()>>,
    /// How many attachments this composer has named, for the next id.
    attached: u64,
    /// The "/" menu's highlighted row, or `None` while it's closed or Esc hid it.
    slash_selected: Option<usize>,
    /// Keeps the highlighted row in sight as the keys move it.
    slash_scroll: ScrollHandle,
    /// The agent's menus and commands for this session, once read.
    config: Option<AgentConfig>,
    /// Why the last pick failed, above the box until the next works or the session changes.
    error: Option<SharedString>,
    /// The run going now, which Stop stops.
    running: Option<String>,
    /// The open session's machine while it isn't answering: Send and Stop wait for it.
    offline: Option<String>,
    /// Connect's `machines/connect` while it goes.
    connecting: Option<Task<()>>,
    /// Connect answered and the machine still didn't, until it answers or the session's machine changes.
    still_offline: bool,
    /// How full the agent's context window is, from the session's newest report.
    meter: Option<ContextMeter>,
    /// The branch the session's newest turn started on, shown under the box; `None` before its first turn.
    branch: Option<String>,
    /// The draft's hint as last set.
    hint: SharedString,
    /// Content opened the box, and nothing has been sent since (capsule/shape.rs).
    has_opened: bool,
    /// The turn has run five seconds, so an empty box goes back to its line.
    turn_settled: bool,
    _settle: Option<Task<()>>,
    /// The pane's width, which decides the box's shape; zero until measured.
    width: Pixels,
    /// The add menu is open: its button shows a cross.
    add_open: bool,
    /// Files are being dragged over the box.
    dragging: bool,
    /// The bound Engine session says its agent reported it can take a steer; unknown reads as no.
    can_steer: bool,
    _engine: Subscription,
    /// The owning agent's name, for the draft's hint and the settings menus.
    agent_name: Option<SharedString>,
    /// The agent is waiting on an answer elsewhere, so the draft holds; Stop and the settings stay.
    locked: Option<Lock>,
    /// What the agent is waiting on, answered inside the box. The session pane sets it as it draws.
    answer: Option<AnswerPanel>,
    /// Settings picks still being written.
    picking: u32,
    /// A new session's own controls (composer_start.rs).
    start_slots: Option<start::StartSlots>,
    /// Each attached file's picture being read, by its id.
    previews: HashMap<u64, Task<()>>,
    /// A saved image being read to open it full size.
    _opening: Option<Task<()>>,
    /// A failed send's immutable request: a retry reuses its original receipt identity.
    retry_ids: HashMap<crate::core::engine::SessionKey, PromptRequest>,
    pending: HashMap<crate::core::engine::SessionKey, Vec<PendingPrompt>>,
    _pending_read: Option<Task<()>>,
    message_subscriptions: HashMap<String, Subscription>,
    machine: Option<String>,
    failed_drafts: HashMap<crate::core::engine::SessionKey, (String, Vec<Attachment>)>,
    /// The sessions whose saved draft is in `drafts` or the box, with the source each saves through; only they save
    /// (composer_draft_saves.rs).
    saved_drafts: HashMap<
        crate::core::engine::SessionKey,
        crate::core::socket::row_source::ExpectedRowSource,
    >,
    draft_saves: HashMap<crate::core::engine::SessionKey, draft_saves::DraftSave>,
    saves_done: Vec<futures_channel::oneshot::Sender<()>>,
    /// The session picked while its open is still on the way: the draft on screen is its, and nothing sends.
    parked: Option<selection::Parked>,
    delivered: HashMap<crate::core::engine::SessionKey, std::collections::HashSet<String>>,
    /// How many sends this composer has named, for the next clientId.
    named: u64,
    /// Counts each pick's start and answer; a config read that saw it change answers what came before.
    picks: u64,
    _enter: Subscription,
    /// The config read going now.
    _config: Option<Task<()>>,
    /// Sends and Stops still going; finished ones are let go at the next.
    _tasks: Vec<Task<()>>,
}

/// What the composer tells the session pane.
pub enum ComposerEvent {
    /// Local draft intent; the form owns creation and checkout, and the draft remains intact.
    StartRequested {
        text: String,
        images: Vec<StagedAttachment>,
    },
    /// A local pending prompt was captured before the call.
    Sending,
    /// The owner committed the prompt. Its provider turn arrives later through rows.
    Accepted {
        key: crate::core::engine::SessionKey,
        receipt: OwnerPromptAccepted,
    },
    PendingChanged,
    /// That session's source moved under a read; the pane owns reopening it, if it still shows that session.
    SourceLost(crate::core::engine::SessionKey),
}
#[path = "owner_prompt.rs"]
mod owner_prompt;
pub use owner_prompt::OwnerPromptAccepted;
use owner_prompt::{PendingPrompt, PromptRequest};

impl Composer {
    pub fn new(client: Rc<dyn SessionClient>, window: &mut Window, cx: &mut Context<Self>) -> Self {
        let draft = cx.new(|cx| {
            TextareaState::new(window, cx)
                .auto_grow(1, DRAFT_ROWS)
                .submit_on_enter(true)
                .placeholder(hint(None, None))
        });
        let enter = cx.subscribe_in(
            &draft,
            window,
            |composer, _, event, window, cx| match event {
                InputEvent::PressEnter { shift: false, .. } => composer.send(window, cx),
                InputEvent::Change => composer.draft_changed(cx),
                // The box's edge shows only while the draft has focus.
                InputEvent::Focus | InputEvent::Blur => cx.notify(),
                _ => {}
            },
        );
        let backend_connected = crate::core::socket::client::SocketClient::try_global(cx)
            .map(|socket| {
                matches!(
                    socket.read(cx).state(),
                    crate::core::socket::connection_state::ConnectionState::Connected { .. }
                )
            })
            .unwrap_or(true);
        let connection = crate::core::socket::client::SocketClient::try_global(cx).map(|socket| {
            cx.observe(&socket, |composer: &mut Self, socket, cx| {
                let connected = matches!(
                    socket.read(cx).state(),
                    crate::core::socket::connection_state::ConnectionState::Connected { .. }
                );
                composer.connection_changed(connected, cx);
            })
        });
        let feed = EngineFeed::global(cx);
        let engine = cx.observe(&feed, |composer: &mut Self, _, cx| {
            composer.read_can_steer(cx)
        });
        Composer {
            client,
            start_draft: None,
            initial_upload: None,
            session: None,
            session_key: None,
            expected_source: None,
            source_valid: false,
            source_serial: 0,
            target_generation: 0,
            owner: None,
            advertised_target: None,
            backend_connected,
            _target: None,
            _warm: None,
            _connection: connection,
            draft,
            drafts: HashMap::new(),
            attachments: Vec::new(),
            uploads: HashMap::new(),
            attached: 0,
            slash_selected: None,
            slash_scroll: ScrollHandle::new(),
            config: None,
            error: None,
            running: None,
            offline: None,
            connecting: None,
            still_offline: false,
            meter: None,
            branch: None,
            hint: hint(None, None).into(),
            has_opened: false,
            turn_settled: false,
            _settle: None,
            width: px(0.),
            add_open: false,
            dragging: false,
            can_steer: false,
            _engine: engine,
            agent_name: None,
            locked: None,
            answer: None,
            picking: 0,
            start_slots: None,
            previews: HashMap::new(),
            _opening: None,
            retry_ids: HashMap::new(),
            pending: HashMap::new(),
            _pending_read: None,
            message_subscriptions: HashMap::new(),
            machine: None,
            failed_drafts: HashMap::new(),
            saved_drafts: HashMap::new(),
            draft_saves: HashMap::new(),
            saves_done: Vec::new(),
            parked: None,
            delivered: HashMap::new(),
            named: 0,
            picks: 0,
            _enter: enter,
            _config: None,
            _tasks: Vec::new(),
        }
    }

    /// The run going now; when one ends, the agent's menus are read again.
    pub fn set_running(&mut self, run: Option<String>, cx: &mut Context<Self>) {
        if self.running != run {
            let started = self.running.is_none();
            let ended = run.is_none();
            self.running = run;
            if ended {
                (self.turn_settled, self._settle) = (false, None);
                self.read_config(cx);
            } else if started {
                self.turn_started(cx);
            }
            cx.notify();
        }
    }

    /// The turn now holds the box open, so the sent message's latch lets go; five seconds in, an empty box goes back to
    /// its line so the reply has the room. Streamed output and steers never restart the count.
    fn turn_started(&mut self, cx: &mut Context<Self>) {
        (self.has_opened, self.turn_settled) = (false, false);
        self._settle = Some(cx.spawn(async move |composer, cx| {
            cx.background_executor().timer(TURN_SETTLES).await;
            _ = composer.update(cx, |composer, cx| {
                composer.turn_settled = true;
                cx.notify();
            });
        }));
    }

    /// The agent is waiting on an answer elsewhere; the draft and its controls hold until it has one.
    /// Drawn with the pane that owns the box, so it needs no notify of its own.
    pub fn set_answer(&mut self, answer: Option<AnswerPanel>) {
        self.answer = answer;
    }

    #[cfg(test)]
    pub fn locked(&self) -> Option<Lock> {
        self.locked
    }

    pub fn set_locked(&mut self, lock: Option<Lock>, cx: &mut Context<Self>) {
        if self.locked != lock {
            self.locked = lock;
            cx.notify();
        }
    }

    /// What the bound Engine session says now. A session the feed doesn't hold, or an older one that never said, is no.
    fn read_can_steer(&mut self, cx: &mut Context<Self>) {
        let can = self.session_key.as_ref().is_some_and(|key| {
            let feed = EngineFeed::global(cx);
            feed.read(cx)
                .session(key)
                .is_some_and(|session| session.can_steer)
        });
        if self.can_steer != can {
            self.can_steer = can;
            cx.notify();
        }
    }

    /// The newest context report, or `None` before the agent sends one.
    pub fn set_context(&mut self, context: Option<ContextReport>, cx: &mut Context<Self>) {
        let meter = context.and_then(|report| {
            ContextMeter::of(report.used, report.size)
                .map(|meter| meter.with_tokens(report.input_tokens, report.output_tokens))
        });
        if self.meter != meter {
            self.meter = meter;
            cx.notify();
        }
    }

    /// The branch the newest turn started on (model/turn_line.rs `latest_branch`).
    pub fn set_branch(&mut self, branch: Option<String>, cx: &mut Context<Self>) {
        if self.branch != branch {
            self.branch = branch;
            cx.notify();
        }
    }

    #[cfg(test)]
    pub fn meter(&self) -> Option<&ContextMeter> {
        self.meter.as_ref()
    }

    /// Every attached image has uploaded.
    fn all_saved(&self) -> bool {
        (self.attachments.iter())
            .all(|attachment| matches!(attachment.state, AttachmentState::Saved { .. }))
    }

    /// The open session's machine while it isn't answering, from the machines list; `None` once it answers.
    pub fn set_offline(&mut self, machine: Option<String>, cx: &mut Context<Self>) {
        if self.offline != machine {
            self.offline = machine;
            (self.connecting, self.still_offline) = (None, false);
            self.refresh_config_target(cx);
            cx.notify();
        }
    }

    /// Connect: asks the backend to reach the offline machine now (`machines/connect`, up to 10 seconds). One that
    /// answers comes back through the machines list; one that doesn't says so.
    fn connect(&mut self, cx: &mut Context<Self>) {
        let Some(machine) = self.offline.clone().filter(|_| self.connecting.is_none()) else {
            return;
        };
        let call = (self.client).call(
            "machines",
            "connect",
            json!({ "machine": machine }),
            None,
            cx,
        );
        self.connecting = Some(cx.spawn(async move |composer, cx| {
            _ = call.await;
            _ = composer.update(cx, |composer, cx| {
                composer.connecting = None;
                composer.still_offline = composer.offline.is_some();
                cx.notify();
            });
        }));
        cx.notify();
    }

    /// Stops the run going now. It goes on if the call fails, so Stop stays to be pressed again.
    fn stop(&mut self, cx: &mut Context<Self>) {
        if !self.operational() {
            return;
        }
        let Some(run) = self.running.clone().filter(|_| self.offline.is_none()) else {
            return;
        };
        let Some(session) = self.session.clone() else {
            return;
        };
        let source_serial = self.source_serial;
        let args = self.source_args(json!({"runId":run,"session":session}));
        let call = self.client.call("send", "stop", args, None, cx);
        self._tasks.retain(|task| !task.is_ready());
        self._tasks.push(cx.spawn(async move |composer, cx| {
            if let Err(error) = call.await {
                let _ = composer.update(cx, |composer, cx| {
                    if composer.source_serial == source_serial {
                        composer.source_refused(&error, cx);
                        composer.error = Some(error.reason().into());
                        cx.notify();
                    }
                });
            }
        }));
    }
}

/// What the Context tab shows of the composer (context/live_facts.rs).
impl Composer {
    /// The model, effort and access mode in the pills' words, grouped as the pills group them; one the agent doesn't
    /// offer, or has no value for, is `None`.
    pub fn live_config(&self) -> (Option<String>, Option<String>, Option<String>) {
        let menus = self.menus().into_iter();
        let grouped = Grouped::of(
            menus
                .map(|(option, current)| (option.clone(), current.to_string()))
                .collect(),
        );
        let word = |slot: Option<(ConfigOption, String)>,
                    label: fn(&ConfigOption, &str) -> String| {
            let (option, current) = slot?;
            let value = shown(&option, &current);
            (!value.is_empty()).then(|| label(&option, value))
        };
        (
            word(grouped.model, model_label),
            word(grouped.effort, effort_label),
            word(grouped.approval, |option, value| {
                approval_label(Some(option), value)
            }),
        )
    }

    pub fn agent_name(&self) -> Option<SharedString> {
        self.agent_name.clone()
    }

    /// The draft's images: the type the file was read as, else its name's; the saved path once uploaded.
    pub fn draft_images(&self) -> Vec<DraftImage> {
        (self.attachments.iter())
            .map(|attachment| DraftImage {
                id: attachment.id,
                name: attachment.name.clone(),
                mime: match &attachment.state {
                    AttachmentState::Staged { mime, .. } => Some(*mime),
                    _ => Attachment::mime_of(&attachment.name),
                },
                saved_path: match &attachment.state {
                    AttachmentState::Saved { path } => Some(path.clone()),
                    _ => None,
                },
                preview: attachment.shown_image(),
            })
            .collect()
    }

    /// The composer's current error banner text, for other features' tests.
    #[cfg(test)]
    pub fn error_text(&self) -> Option<&SharedString> {
        self.error.as_ref()
    }

    /// Triggers Enter/Send handling, for other features' tests.
    #[cfg(test)]
    pub fn send_for_test(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.send(window, cx);
    }

    /// The draft's text and whether it has the keys, for other features' tests.
    #[cfg(test)]
    pub fn draft_state(&self, window: &Window, cx: &App) -> (String, bool) {
        let draft = self.draft.read(cx);
        (
            draft.value().to_string(),
            draft.focus_handle(cx).is_focused(window),
        )
    }

    /// Types into the draft as a key press would, for other features' tests.
    #[cfg(test)]
    pub fn type_text(&mut self, text: &str, window: &mut Window, cx: &mut Context<Self>) {
        self.draft.update(cx, |draft, cx| {
            draft.set_value(text.to_string(), window, cx)
        });
        self.draft_changed(cx);
    }

    /// An image already saved at `path`, attached to the draft, for other features' tests.
    #[cfg(test)]
    pub fn attach_saved(&mut self, name: &str, path: &str, cx: &mut Context<Self>) {
        self.attached += 1;
        self.attachments.push(Attachment {
            id: self.attached,
            name: name.to_string().into(),
            size: 1,
            state: AttachmentState::Saved { path: path.into() },
            preview: None,
        });
        cx.notify();
    }
}

/// The most lines the draft grows to before it scrolls.
const DRAFT_ROWS: usize = 10;
/// How long a new turn holds an empty box open.
const TURN_SETTLES: std::time::Duration = std::time::Duration::from_secs(5);

impl EventEmitter<ComposerEvent> for Composer {}

#[path = "composer_attach.rs"]
mod attach;
#[path = "composer_config.rs"]
mod config;
#[path = "capsule/footer.rs"]
mod footer;
#[path = "composer_render.rs"]
mod render;
#[path = "composer_target.rs"]
mod target;

#[cfg(test)]
#[path = "composer_view_tests.rs"]
mod tests;

#[cfg(test)]
#[path = "composer_park_tests.rs"]
mod park_tests;

#[cfg(test)]
#[path = "live_config_tests.rs"]
mod live_config_tests;

#[path = "composer_draft_saves.rs"]
mod draft_saves;
#[cfg(test)]
#[path = "qualified_tests.rs"]
mod qualified_tests;
#[path = "composer_selection.rs"]
mod selection;
pub use draft_saves::SavedDraft;
#[cfg(test)]
#[path = "tests/draft_saves_tests.rs"]
mod draft_saves_tests;
#[path = "composer_send.rs"]
mod send;

#[path = "composer_start.rs"]
mod start;
pub use start::{StagedAttachment, StartSlots};
#[cfg(test)]
#[path = "tests/start_tests.rs"]
mod start_tests;

#[path = "composer_initial.rs"]
mod initial;
