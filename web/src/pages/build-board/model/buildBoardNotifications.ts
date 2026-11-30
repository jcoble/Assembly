// Desktop notifications for the Build Board: one for each card that enters Needs you and each new or re-asked question.

import type { BuildBoardMachineSnapshot, BuildBoardNotification } from './buildBoardRecords';

const makeNotification = (title: string, body: string): BuildBoardNotification => ({
  title: `Build Board · ${title}`,
  body: [...body].slice(0, 120).join('')
});

/** What changed from `previous` to `next` that the owner should hear about. */
export function buildBoardNotifications(
  previous: BuildBoardMachineSnapshot[] | null,
  next: BuildBoardMachineSnapshot[]
): BuildBoardNotification[] {
  const sent: BuildBoardNotification[] = [];
  for (const { machine, value } of next) {
    const before = previous?.find((board) => board.machine === machine)?.value;
    if (!before) continue;
    for (const card of value.cards) {
      if (card.state !== 'needs_you') continue;
      if (before.cards.some((old) => old.key === card.key && old.state === 'needs_you')) continue;
      sent.push(makeNotification(card.title, card.steps[0] || card.summary || (card.note ?? '')));
    }
    for (const question of value.questions ?? []) {
      if (question.answered_at_ms !== null) continue;
      if ((before.questions ?? []).some((old) => old.key === question.key && old.asked_at_ms === question.asked_at_ms)) {
        continue;
      }
      sent.push(makeNotification(question.title, question.body));
    }
  }
  return sent;
}
