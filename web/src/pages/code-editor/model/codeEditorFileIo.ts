/**
 * Live `.NET` socket wiring for `createCodeEditorFileIoCoordinator`.
 */

import { isSocketAbort } from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  defaultEditorFileIoTransport,
  readEditorFileOverSocket,
  saveEditorFileOverSocket,
  type EditorFileIoTransport
} from '../api/codeEditorSocket';
import {
  createCodeEditorFileIoCoordinator,
  type CodeEditorFileIo,
  type CoordinatedReadOutcome,
  type CoordinatedSaveOutcome
} from './codeEditorFileIoCoordinator';

export type { CodeEditorFileIo, CoordinatedReadOutcome, CoordinatedSaveOutcome };

export function createCodeEditorFileIo(
  transport: EditorFileIoTransport = defaultEditorFileIoTransport
): CodeEditorFileIo {
  return createCodeEditorFileIoCoordinator({
    createScope: createAbortScope,
    isAbort: isSocketAbort,
    readOverSocket: (args) => readEditorFileOverSocket(args, transport),
    saveOverSocket: (args) => saveEditorFileOverSocket(args, transport)
  });
}
