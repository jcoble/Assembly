/**
 * Pure concurrency & retry coordinator for Build Board question answers.
 * Prevents duplicate concurrent submissions for the same `(machine, questionKey, askedAtMs)`
 * and isolates retry state per question generation/timestamp so re-asked questions never collide.
 */

export interface BuildBoardAnswerTarget {
  key: string;
  asked_at_ms: number;
}

export interface BuildBoardAnswerStatus {
  busy: boolean;
  unrecorded: string | undefined;
}

export class BuildBoardAnswerQueue<TQuestion extends BuildBoardAnswerTarget> {
  readonly #answering: Set<string>;
  readonly #failedRetry: Map<string, string>;
  readonly #submit: (
    machine: string,
    question: TQuestion,
    answerText: string,
    options: { signal?: AbortSignal; dismiss?: boolean }
  ) => Promise<void>;

  constructor(
    submit: (
      machine: string,
      question: TQuestion,
      answerText: string,
      options: { signal?: AbortSignal; dismiss?: boolean }
    ) => Promise<void>,
    backing?: { answering: Set<string>; failedRetry: Map<string, string> }
  ) {
    this.#submit = submit;
    this.#answering = backing?.answering ?? new Set<string>();
    this.#failedRetry = backing?.failedRetry ?? new Map<string, string>();
  }

  stateOf(key: string): BuildBoardAnswerStatus {
    return {
      busy: this.#answering.has(key),
      unrecorded: this.#failedRetry.get(key)
    };
  }

  async answer(
    machine: string,
    question: TQuestion,
    text: string,
    signal: AbortSignal,
    dismiss = false
  ): Promise<boolean> {
    const key = `${machine}:${question.key}:${question.asked_at_ms}`;
    if (this.#answering.has(key)) return false;
    this.#answering.add(key);
    try {
      const payload = this.#failedRetry.get(key) ?? text;
      await this.#submit(machine, question, payload, { signal, dismiss });
      this.#failedRetry.delete(key);
      return true;
    } catch (cause) {
      if (!signal.aborted) {
        this.#failedRetry.set(key, text);
      }
      throw cause;
    } finally {
      this.#answering.delete(key);
    }
  }
}
