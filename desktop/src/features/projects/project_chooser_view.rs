//! Popover layout and row rendering for `ProjectChooser`: top filter bar, scrollable project rows
//! (`22x18` monospace initials badge, custom title, local/remote/offline machine chip, checkmark),
//! hairline divider, `No project`, and `+ New project…`.

use super::{
    LOCAL_MACHINE_LABEL, ProjectChoice, ProjectChooser, ProjectRecord, offline, project_initials,
    visible,
};
use crate::core::theme::look::Look;
use crate::core::theme::metrics::{
    CORNER_KEY, CORNER_PILL, CORNER_TAG, DISABLED_OPACITY, SPACE, TINT,
};
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::access::control_ids::{self, composer as ids};
use crate::core::ui::access::{Control as _, ExposedElement as _};
use gpui_kit::assets::IconName;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::input::Input;
use gpui_kit::component::tooltip::Tooltip;
use gpui_kit::component::{ActiveTheme as _, Icon, Sizable as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

/// Right-aligned machine chip on each project row: local (`This Mac`/`This machine`), online remote
/// accent chip, or muted `Offline` warning chip.
fn machine_chip(project: &ProjectRecord, unavailable: bool, look: &Look) -> Div {
    let (label, bg, border, fg) = if unavailable {
        (
            "Offline".to_string(),
            look.needs_you.opacity(TINT),
            look.needs_you.opacity(0.28),
            look.needs_you,
        )
    } else if project.machine == "local" {
        (
            LOCAL_MACHINE_LABEL.to_string(),
            look.popover_inset,
            look.popover_inset_border,
            look.text_2,
        )
    } else {
        (
            project.machine.clone(),
            look.link.opacity(TINT),
            look.link.opacity(0.32),
            look.link,
        )
    };
    div()
        .flex_none()
        .px(px(6.))
        .py(px(1.))
        .rounded(CORNER_PILL)
        .bg(bg)
        .border_1()
        .border_color(border)
        .text_size(px(11.))
        .font_weight(FontWeight::MEDIUM)
        .text_color(fg)
        .child(label)
}

/// Renders one project row: `22x18` monospace initials badge, custom project title, machine chip,
/// and a checkmark when currently selected.
fn project_row(
    project: ProjectRecord,
    selected: bool,
    highlighted: bool,
    unavailable: bool,
    locked: bool,
    look: &Look,
    cx: &mut Context<ProjectChooser>,
) -> Stateful<Div> {
    let disabled = unavailable || locked;
    let initials = project_initials(&project.title);
    let root_path: SharedString = project.root_path.clone().into();
    let accessible_label = if unavailable {
        format!("{} · Offline", project.title)
    } else if project.machine == "local" {
        format!("{} · {LOCAL_MACHINE_LABEL}", project.title)
    } else {
        format!("{} · {}", project.title, project.machine)
    };
    let hover_bg = look.fill_hover;
    let badge = div()
        .flex_none()
        .w(px(22.))
        .h(px(18.))
        .rounded(CORNER_KEY)
        .bg(look.popover_inset)
        .border_1()
        .border_color(look.popover_inset_border)
        .flex()
        .items_center()
        .justify_center()
        .font_family(cx.theme().mono_font_family.clone())
        .text_size(px(10.))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(if unavailable {
            look.text_3
        } else {
            look.text_2
        })
        .child(initials);
    let title = div()
        .flex_1()
        .min_w_0()
        .truncate()
        .text_role(TextRole::Body, cx)
        .font_weight(if selected {
            FontWeight::MEDIUM
        } else {
            FontWeight::NORMAL
        })
        .text_color(if unavailable {
            look.text_3
        } else {
            look.text_1
        })
        .child(project.title.clone());
    let chip = machine_chip(&project, unavailable, look);
    let picked = project.clone();
    h_flex()
        .id(SharedString::from(format!("project-choice:{}", project.id)))
        .selected_in_tree(
            Role::Button,
            control_ids::row(&format!("project:{}", project.id)),
            accessible_label,
            selected,
        )
        .w_full()
        .items_center()
        .gap(SPACE[3])
        .px(SPACE[3])
        .py(SPACE[2])
        .rounded(CORNER_TAG)
        .when(selected || highlighted, |row| row.bg(look.fill_selected))
        .when(disabled, |row| row.opacity(DISABLED_OPACITY))
        .when(!disabled, |row| {
            row.cursor_pointer()
                .hover(move |style| style.bg(hover_bg))
                .on_click(cx.listener(move |chooser, _, _, cx| {
                    chooser.pick(Some(picked.clone()), cx);
                }))
        })
        .tooltip(move |window, cx| Tooltip::new(root_path.clone()).build(window, cx))
        .child(badge)
        .child(title)
        .child(chip)
        .when(selected, |row| {
            row.child(
                Icon::new(IconName::Check)
                    .size(px(14.))
                    .text_color(look.ready),
            )
        })
}

impl Render for ProjectChooser {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let look = Look::of(cx);
        let rows: Vec<_> = self
            .rows
            .iter()
            .filter(|p| visible(p, cx))
            .cloned()
            .collect();
        let no_project_index = rows.len();
        let new_project_index = rows.len() + 1;
        let no_project_selected = self.choice == ProjectChoice::NoProject;
        let no_project_disabled = self.loading || self.locked;
        let hover_bg = look.fill_hover;

        // Top search bar separated from the scrollable project list by a hairline divider.
        let search_bar = h_flex()
            .w_full()
            .items_center()
            .gap(SPACE[2])
            .px(SPACE[4])
            .py(SPACE[2])
            .border_b_1()
            .border_color(look.hairline)
            .child(
                Icon::new(IconName::Search)
                    .size(px(14.))
                    .text_color(look.text_3),
            )
            .child(
                div().flex_1().min_w_0().child(
                    Input::new(&self.filter)
                        .control(ids::PROJECT_FILTER, "Filter projects")
                        .appearance(false)
                        .cleanable(true),
                ),
            );

        // Middle scrollable list, error/retry notice, loading status, or empty-state hint.
        let list_section: AnyElement = if let Some(error) = &self.failure {
            v_flex()
                .p(SPACE[4])
                .gap(SPACE[2])
                .child(
                    div()
                        .text_role(TextRole::Meta, cx)
                        .text_color(look.problem)
                        .child(error.clone()),
                )
                .child(
                    Button::new("project-choice-retry")
                        .ghost()
                        .small()
                        .label("Retry")
                        .on_click(cx.listener(|chooser, _, _, cx| {
                            chooser.search(chooser.query.clone(), cx);
                        })),
                )
                .into_any_element()
        } else if self.loading {
            div()
                .px(SPACE[4])
                .py(SPACE[4])
                .text_role(TextRole::Meta, cx)
                .text_color(look.text_3)
                .child("Loading projects…")
                .into_any_element()
        } else if rows.is_empty() {
            div()
                .px(SPACE[4])
                .py(SPACE[4])
                .text_role(TextRole::Meta, cx)
                .text_color(look.text_3)
                .child(if self.query.trim().is_empty() {
                    "No projects yet.".to_string()
                } else {
                    format!("Nothing matches “{}”.", self.query)
                })
                .into_any_element()
        } else {
            let mut list = v_flex()
                .id("project-choice-rows")
                .w_full()
                .max_h(px(240.))
                .overflow_y_scroll()
                .p(SPACE[1])
                .gap(px(2.));
            for (index, project) in rows.into_iter().enumerate() {
                let selected =
                    matches!(&self.choice, ProjectChoice::Project(id) if id == &project.id);
                let unavailable = offline(&project, cx);
                list = list.child(project_row(
                    project,
                    selected,
                    self.highlighted == index,
                    unavailable,
                    self.locked,
                    &look,
                    cx,
                ));
            }
            list.into_any_element()
        };

        // Footer below a hairline divider: `No project` and `+ New project…`.
        let footer = v_flex()
            .w_full()
            .border_t_1()
            .border_color(look.hairline)
            .p(SPACE[1])
            .gap(px(2.))
            .child(
                h_flex()
                    .id("project-choice-none")
                    .selected_in_tree(
                        Role::Button,
                        ids::NO_PROJECT,
                        "No project",
                        no_project_selected,
                    )
                    .w_full()
                    .items_center()
                    .gap(SPACE[3])
                    .px(SPACE[3])
                    .py(SPACE[2])
                    .rounded(CORNER_TAG)
                    .when(
                        no_project_selected || self.highlighted == no_project_index,
                        |row| row.bg(look.fill_selected),
                    )
                    .when(no_project_disabled, |row| row.opacity(DISABLED_OPACITY))
                    .when(!no_project_disabled, |row| {
                        row.cursor_pointer()
                            .hover(move |style| style.bg(hover_bg))
                            .on_click(cx.listener(|chooser, _, _, cx| chooser.pick(None, cx)))
                    })
                    .child(
                        Icon::new(IconName::Circle)
                            .size(px(14.))
                            .text_color(look.text_3),
                    )
                    .child(
                        div()
                            .flex_1()
                            .text_role(TextRole::Body, cx)
                            .text_color(look.text_1)
                            .child("No project"),
                    )
                    .when(no_project_selected, |row| {
                        row.child(
                            Icon::new(IconName::Check)
                                .size(px(14.))
                                .text_color(look.ready),
                        )
                    }),
            )
            .child(
                h_flex()
                    .id("project-choice-new")
                    .exposed(Role::Button, ids::NEW_PROJECT, "New project…")
                    .w_full()
                    .items_center()
                    .gap(SPACE[3])
                    .px(SPACE[3])
                    .py(SPACE[2])
                    .rounded(CORNER_TAG)
                    .when(self.highlighted == new_project_index, |row| {
                        row.bg(look.fill_hover)
                    })
                    .when(self.locked, |row| row.opacity(DISABLED_OPACITY))
                    .when(!self.locked, |row| {
                        row.cursor_pointer()
                            .hover(move |style| style.bg(hover_bg))
                            .on_click(cx.listener(|chooser, _, _, cx| {
                                chooser.request_new_project(cx);
                            }))
                    })
                    .child(
                        Icon::new(IconName::Plus)
                            .size(px(14.))
                            .text_color(look.ready),
                    )
                    .child(
                        div()
                            .flex_1()
                            .text_role(TextRole::Body, cx)
                            .font_weight(FontWeight::MEDIUM)
                            .text_color(look.ready)
                            .child("New project…"),
                    ),
            );

        v_flex()
            .w_full()
            .capture_key_down(cx.listener(Self::key_down))
            .child(search_bar)
            .child(list_section)
            .child(footer)
    }
}
