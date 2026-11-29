import {
  SocketCallError,
  closeTerminal,
  decodeTerminalBytes,
  encodeTerminalInput,
  fetchTerminals,
  isSocketAbort,
  isSocketConnectionLost,
  readTerminal,
  resizeTerminal,
  startTerminal,
  subscribeTerminalOutput,
  writeTerminal
} from '@/shared/api';
import type { TerminalSessionTransport } from '../model/terminalSessionClient';

export function createSocketTerminalTransport(): TerminalSessionTransport {
  return {
    start: (args, options) => startTerminal(args, options),
    list: (owner, options) => fetchTerminals(owner, options),
    read: (terminal, offset, options) => readTerminal(terminal, offset, options),
    write: (terminal, base64Data) => writeTerminal(terminal, base64Data),
    resize: (terminal, cols, rows) => resizeTerminal(terminal, cols, rows),
    close: (terminal) => closeTerminal(terminal),
    subscribe: (terminal, listener) => subscribeTerminalOutput(terminal, listener),
    encodeInput: encodeTerminalInput,
    decodeBytes: decodeTerminalBytes,
    errorCode: (error) => (error instanceof SocketCallError ? error.code : null),
    isAbortError: isSocketAbort,
    isConnectionLostError: isSocketConnectionLost
  };
}
