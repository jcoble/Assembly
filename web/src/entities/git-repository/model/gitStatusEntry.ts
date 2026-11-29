import type { GitChangedFileDto, GitStatusDto } from '@/shared/api';

export type GitStatusEntry = GitChangedFileDto;
export type GitWorkingCopyStatus = GitStatusDto;
