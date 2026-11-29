export class SocketCallError extends Error {
  readonly code: string;
  readonly machine?: string;
  readonly connectionLost: boolean;

  constructor(code: string, message: string, machine?: string, connectionLost = false) {
    super(message);
    this.name = 'SocketCallError';
    this.code = code;
    this.machine = machine;
    this.connectionLost = connectionLost;
  }
}

export function isSocketAbort(err: unknown): boolean {
  return (
    err instanceof SocketCallError &&
    !err.connectionLost &&
    (err.code === 'aborted' || err.code === 'cancelled')
  );
}

export function isSocketConnectionLost(err: unknown): boolean {
  return err instanceof SocketCallError && err.connectionLost;
}
