import type { ProjectDto } from '@/shared/api';

export type ProjectRecord = ProjectDto;

export function projectLabel(labelOrUrl: string): string {
  if (!labelOrUrl) return 'No project';
  if (labelOrUrl.startsWith('https://github.com/')) {
    return labelOrUrl.slice('https://github.com/'.length).replace(/\/+$/, '');
  }
  const trimmed = labelOrUrl.replace(/\/+$/, '');
  const parts = trimmed.split('/');
  return parts[parts.length - 1] || labelOrUrl;
}

export function projectInitials(label: string): string {
  const clean = projectLabel(label).trim();
  if (!clean || clean.toLowerCase() === 'no project') return '';
  const words = clean.split(/[-_/\s]+/).filter(Boolean);
  if (words.length >= 2) {
    return `${words[0][0] ?? ''}${words[1][0] ?? ''}`.toUpperCase();
  }
  const caps = clean.match(/[A-Z]/g);
  if (caps && caps.length >= 2) {
    return `${caps[0]}${caps[caps.length - 1]}`.toUpperCase();
  }
  return clean.slice(0, 2).toUpperCase();
}
