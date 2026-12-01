//! `MarkdownView` draws a reply's blocks as selectable, smoothly stream-faded GPUIKit `TextView` markdown, with
//! external URLs and session file links routed through `OpenUrl` and `OpenFile`.
//! Replaces chat/Text.svelte, chat/markdown/CodeBlock.svelte and the spike's session/markdown.rs.

use std::ops::Range;

use gpui_kit::component::text::TextView;
use gpui_kit::*;

use crate::core::intents::open_file::OpenFile;
use crate::core::intents::open_url::OpenUrl;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::ui::markdown::payload::{Block, Inline};

/// Internal URI prefix distinguishing session file links from external URLs inside `TextView::on_link_click`.
const FILE_LINK_SCHEME: &str = "assembly-file:";
/// Internal URI prefix routing bare `TSK-XXXX` references to the Notion Tasks tab via `OpenUrl`.
const NOTION_TASK_SCHEME: &str = "assembly-notion-task:";

#[derive(IntoElement)]
pub struct MarkdownView {
    /// The item's key: identifies the underlying `TextViewState` so selection and stream-fade state persist across frames.
    pub id: SharedString,
    pub blocks: Vec<Block>,
    /// The session its file links open in, empty with none selected; absent for content from outside any session, which
    /// has no file links.
    pub session: Option<SharedString>,
    /// Source captured with this content; never refreshed from the current selection at click time.
    pub expected_source: Option<ExpectedRowSource>,
}

impl MarkdownView {
    /// Serializes parsed markdown `blocks` once for a session so callers can cache the resulting string across redraws.
    pub fn render_blocks(blocks: &[Block], session: Option<&str>) -> SharedString {
        render_markdown(blocks, session).into()
    }

    /// Builds the `TextView` element directly from pre-rendered markdown without re-walking `blocks`.
    pub fn rendered_view(
        id: SharedString,
        markdown: SharedString,
        session: Option<SharedString>,
        expected_source: Option<ExpectedRowSource>,
    ) -> AnyElement {
        if markdown.is_empty() {
            return div().into_any_element();
        }
        let session = session.map(|s| s.to_string());
        // `stream_fade(true)` fades only text appended after the initial frame (280 ms word-by-word ease-out) and
        // paints settled historical messages immediately with zero idle animation frames.
        TextView::markdown(id, markdown)
            .selectable(true)
            .stream_fade(true)
            .on_link_click(move |url, _, window, cx| {
                let target = match url.strip_prefix(FILE_LINK_SCHEME) {
                    Some(path) => LinkTarget::File(path.to_string()),
                    None => LinkTarget::Url(url.to_string()),
                };
                if let Some(action) = target.action(session.as_deref(), expected_source.as_ref()) {
                    window.dispatch_action(action, cx);
                }
            })
            .into_any_element()
    }
}

impl RenderOnce for MarkdownView {
    fn render(self, _window: &mut Window, _cx: &mut App) -> impl IntoElement {
        if self.blocks.is_empty() {
            return div().into_any_element();
        }
        let markdown = Self::render_blocks(&self.blocks, self.session.as_deref());
        Self::rendered_view(self.id, markdown, self.session, self.expected_source)
    }
}

/// How a run of text is marked; nested parts add to their parent's marks.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Marks {
    pub bold: bool,
    pub italic: bool,
    pub strike: bool,
    pub code: bool,
    pub link: bool,
}

/// Where a clicked link goes.
#[derive(Clone, Debug, PartialEq)]
pub enum LinkTarget {
    Url(String),
    File(String),
}

impl LinkTarget {
    /// Whether it can open from content shown in `session`; see `action`.
    pub fn opens(&self, session: Option<&str>) -> bool {
        match self {
            Self::Url(_) => true,
            Self::File(path) => {
                session.is_some_and(|session| OpenFile::link(session, path, None).is_some())
            }
        }
    }

    /// What a click does. Content from outside any session (`None`: pull request text, whose site-relative links aren't
    /// files) has no file links; a session's content has them as `OpenFile::link` allows.
    fn action(
        &self,
        session: Option<&str>,
        expected_source: Option<&ExpectedRowSource>,
    ) -> Option<Box<dyn Action>> {
        match self {
            Self::Url(url) => Some(Box::new(OpenUrl { url: url.clone() })),
            Self::File(path) => {
                let open = OpenFile::link(session?, path, expected_source.cloned())?;
                Some(Box::new(open))
            }
        }
    }
}

/// One paragraph's parts as one string, the marked ranges in it, and each link's range and target.
#[derive(Debug, Default, PartialEq)]
pub struct Runs {
    pub text: String,
    pub marked: Vec<(Range<usize>, Marks)>,
    pub links: Vec<(Range<usize>, LinkTarget)>,
}

impl Runs {
    pub fn of(parts: &[Inline]) -> Runs {
        let mut runs = Runs::default();
        runs.add(parts, Marks::default());
        runs
    }

    fn add(&mut self, parts: &[Inline], marks: Marks) {
        for part in parts {
            match part {
                Inline::Text { value } => self.push(value, marks),
                Inline::Code { value } => self.push(
                    value,
                    Marks {
                        code: true,
                        ..marks
                    },
                ),
                Inline::Strong { parts } => self.add(
                    parts,
                    Marks {
                        bold: true,
                        ..marks
                    },
                ),
                Inline::Emphasis { parts } => self.add(
                    parts,
                    Marks {
                        italic: true,
                        ..marks
                    },
                ),
                Inline::Strike { parts } => self.add(
                    parts,
                    Marks {
                        strike: true,
                        ..marks
                    },
                ),
                Inline::Link { href, parts } => {
                    self.link(parts, marks, LinkTarget::Url(href.clone()))
                }
                Inline::FileLink { path, parts } => {
                    self.link(parts, marks, LinkTarget::File(path.clone()))
                }
            }
        }
    }

    fn link(&mut self, parts: &[Inline], marks: Marks, target: LinkTarget) {
        let start = self.text.len();
        self.add(
            parts,
            Marks {
                link: true,
                ..marks
            },
        );
        if self.text.len() > start {
            self.links.push((start..self.text.len(), target));
        }
    }

    fn push(&mut self, value: &str, marks: Marks) {
        let start = self.text.len();
        self.text.push_str(value);
        if marks != Marks::default() && !value.is_empty() {
            self.marked.push((start..self.text.len(), marks));
        }
    }
}

/// Serializes backend-parsed blocks into CommonMark/GFM for `TextView::markdown`, encoding clickable session file
/// links with `FILE_LINK_SCHEME` and omitting the closing fence on an open streaming code block so `TextView`'s
/// incremental `stream_fade` sees appended characters instead of a full replacement.
fn render_markdown(blocks: &[Block], session: Option<&str>) -> String {
    blocks
        .iter()
        .map(|block| render_block(block, "", session))
        .collect::<Vec<_>>()
        .join("\n\n")
}

fn render_block(block: &Block, indent: &str, session: Option<&str>) -> String {
    match block {
        Block::Paragraph { parts } => format!("{indent}{}", render_inlines(parts, session)),
        Block::Heading { level, parts } => {
            let hashes = "#".repeat((*level as usize).clamp(1, 6));
            format!("{indent}{hashes} {}", render_inlines(parts, session))
        }
        Block::Code {
            language,
            value,
            complete,
        } => {
            let body = value.strip_suffix('\n').unwrap_or(value);
            let fence = "`".repeat(longest_backtick_run(body).max(2) + 1);
            if *complete {
                format!("{indent}{fence}{language}\n{body}\n{indent}{fence}")
            } else {
                format!("{indent}{fence}{language}\n{body}")
            }
        }
        Block::Quote { blocks } => render_markdown(blocks, session)
            .split('\n')
            .map(|line| format!("{indent}> {line}"))
            .collect::<Vec<_>>()
            .join("\n"),
        Block::List { ordered, items } => items
            .iter()
            .enumerate()
            .map(|(i, item)| {
                let mark = if *ordered {
                    format!("{}.", i + 1)
                } else {
                    "-".to_string()
                };
                let task = match (item.task, item.checked) {
                    (false, _) => "",
                    (true, true) => "[x] ",
                    (true, false) => "[ ] ",
                };
                let nested = format!("{indent}  ");
                let rest: String = item
                    .blocks
                    .iter()
                    .map(|child| format!("\n{}", render_block(child, &nested, session)))
                    .collect();
                format!(
                    "{indent}{mark} {task}{}{rest}",
                    render_inlines(&item.parts, session)
                )
            })
            .collect::<Vec<_>>()
            .join("\n"),
        Block::Table { headers, rows } => {
            let row = |cells: &[Vec<Inline>]| {
                format!(
                    "| {} |",
                    cells
                        .iter()
                        .map(|cell| render_inlines_inner(cell, session, false, true)
                            .replace('\n', " "))
                        .collect::<Vec<_>>()
                        .join(" | ")
                )
            };
            let cols = rows
                .iter()
                .map(Vec::len)
                .chain([headers.len()])
                .max()
                .unwrap_or(0);
            if cols == 0 {
                return String::new();
            }
            let rule = format!("|{}", " --- |".repeat(cols));
            std::iter::once(row(headers))
                .chain(std::iter::once(rule))
                .chain(rows.iter().map(|cells| row(cells)))
                .map(|line| format!("{indent}{line}"))
                .collect::<Vec<_>>()
                .join("\n")
        }
        Block::Rule => format!("{indent}---"),
    }
}

fn render_inlines(parts: &[Inline], session: Option<&str>) -> String {
    render_inlines_inner(parts, session, false, false)
}

fn render_inlines_inner(
    parts: &[Inline],
    session: Option<&str>,
    in_link: bool,
    in_table: bool,
) -> String {
    parts
        .iter()
        .map(|part| match part {
            Inline::Text { value } => {
                if in_link {
                    escape_markdown_text(value)
                } else {
                    link_notion_tasks(value)
                }
            }
            Inline::Code { value } => {
                if !in_link && is_notion_task_id(value.trim()) {
                    let id = value.trim();
                    format!("[`{id}`](<{NOTION_TASK_SCHEME}{id}>)")
                } else if in_table {
                    render_code_span(&value.replace('|', "\\|"))
                } else {
                    render_code_span(value)
                }
            }
            Inline::Strong { parts } => {
                format!(
                    "**{}**",
                    render_inlines_inner(parts, session, in_link, in_table)
                )
            }
            Inline::Emphasis { parts } => {
                format!(
                    "*{}*",
                    render_inlines_inner(parts, session, in_link, in_table)
                )
            }
            Inline::Strike { parts } => {
                format!(
                    "~~{}~~",
                    render_inlines_inner(parts, session, in_link, in_table)
                )
            }
            Inline::Link { href, parts } => {
                let label = render_inlines_inner(parts, session, true, in_table);
                if label.is_empty() {
                    String::new()
                } else {
                    let dest = escape_link_destination(href, in_table);
                    format!("[{label}](<{dest}>)")
                }
            }
            Inline::FileLink { path, parts } => {
                let label = render_inlines_inner(parts, session, true, in_table);
                if label.is_empty() {
                    String::new()
                } else if LinkTarget::File(path.clone()).opens(session) {
                    let dest =
                        escape_link_destination(&format!("{FILE_LINK_SCHEME}{path}"), in_table);
                    format!("[{label}](<{dest}>)")
                } else {
                    label
                }
            }
        })
        .collect()
}

/// Escapes CommonMark, GFM, and math syntax characters in literal text so `TextView::markdown`
/// does not re-parse content the backend's `SafeMarkdown` parser already decoded as plain text.
fn escape_markdown_text(text: &str) -> String {
    let mut out = String::with_capacity(text.len() + 16);
    push_escaped_markdown_text(text, &mut out);
    out
}

fn push_escaped_markdown_text(text: &str, out: &mut String) {
    for ch in text.chars() {
        match ch {
            '\\' | '`' | '*' | '_' | '{' | '}' | '[' | ']' | '(' | ')' | '#' | '+' | '-' | '.'
            | '!' | '|' | '<' | '>' | '~' | '=' | '$' | '&' | ':' | '@' | '^' => {
                out.push('\\');
                out.push(ch);
            }
            _ => out.push(ch),
        }
    }
}

/// Escapes characters that would break an angle-bracketed Markdown link destination (`<...>`).
fn escape_link_destination(dest: &str, in_table: bool) -> String {
    let mut out = String::with_capacity(dest.len() + 8);
    for ch in dest.chars() {
        match ch {
            '\\' | '<' | '>' => {
                out.push('\\');
                out.push(ch);
            }
            '|' if in_table => {
                out.push('\\');
                out.push('|');
            }
            '\n' | '\r' => {}
            _ => out.push(ch),
        }
    }
    out
}

/// Wraps literal inline code in a backtick fence wider than any backtick run it contains.
fn render_code_span(value: &str) -> String {
    let fence = "`".repeat(longest_backtick_run(value) + 1);
    let pad = value.starts_with('`')
        || value.ends_with('`')
        || (value.starts_with(' ') && value.ends_with(' ') && value.chars().any(|c| c != ' '));
    if pad {
        format!("{fence} {value} {fence}")
    } else {
        format!("{fence}{value}{fence}")
    }
}

/// Returns the length of the longest consecutive run of backticks in `text`.
fn longest_backtick_run(text: &str) -> usize {
    let mut max_run = 0;
    let mut run = 0;
    for byte in text.bytes() {
        if byte == b'`' {
            run += 1;
            max_run = max_run.max(run);
        } else {
            run = 0;
        }
    }
    max_run
}

/// True when `token` is a standalone Notion task id like `TSK-1734`.
fn is_notion_task_id(token: &str) -> bool {
    let Some(digits) = token.strip_prefix("TSK-") else {
        return false;
    };
    !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit())
}

/// Converts standalone `TSK-<digits>` tokens in plain text into clickable Notion-task links
/// while escaping all surrounding literal text so it cannot trigger unintended Markdown markup.
fn link_notion_tasks(text: &str) -> String {
    if !text.contains("TSK-") {
        return escape_markdown_text(text);
    }
    let bytes = text.as_bytes();
    let mut out = String::with_capacity(text.len() + 32);
    let mut i = 0;
    let mut literal_start = 0;
    while i < bytes.len() {
        let word_start = i == 0 || !(bytes[i - 1].is_ascii_alphanumeric() || bytes[i - 1] == b'_');
        if word_start && text[i..].starts_with("TSK-") {
            let mut end = i + 4;
            while end < bytes.len() && bytes[end].is_ascii_digit() {
                end += 1;
            }
            let word_end = end == bytes.len()
                || !(bytes[end].is_ascii_alphanumeric()
                    || bytes[end] == b'_'
                    || bytes[end] == b'-');
            if end > i + 4 && word_end {
                push_escaped_markdown_text(&text[literal_start..i], &mut out);
                let id = &text[i..end];
                out.push_str(&format!("[{id}](<{NOTION_TASK_SCHEME}{id}>)"));
                i = end;
                literal_start = end;
                continue;
            }
        }
        let ch = text[i..].chars().next().unwrap();
        i += ch.len_utf8();
    }
    push_escaped_markdown_text(&text[literal_start..], &mut out);
    out
}

#[cfg(test)]
#[path = "view_tests.rs"]
mod tests;
