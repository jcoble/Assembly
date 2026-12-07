/**
 * Pure SemVer 2.0.0 comparison utilities for CLI and ACP adapter version checks.
 * Handles optional `v` prefixes, prerelease identifiers, and ignored `+build` metadata.
 */

export interface ParsedSemver {
  readonly core: readonly number[];
  readonly prerelease: readonly string[];
}

const NUMERIC_RE = /^\d+$/;

/**
 * Parses a SemVer string (with optional leading `v`/`V` and ignored `+build` suffix).
 * Returns `null` when the string is empty or cannot be parsed as numeric version parts.
 */
export function parseSemver(raw: string | null | undefined): ParsedSemver | null {
  if (typeof raw !== 'string') return null;
  let value = raw.trim();
  if (!value) return null;
  if (value.startsWith('v') || value.startsWith('V')) {
    value = value.slice(1).trim();
  }
  if (!value) return null;

  const plusIdx = value.indexOf('+');
  if (plusIdx >= 0) {
    value = value.slice(0, plusIdx);
  }
  if (!value) return null;

  const dashIdx = value.indexOf('-');
  const corePart = dashIdx >= 0 ? value.slice(0, dashIdx) : value;
  const prePart = dashIdx >= 0 ? value.slice(dashIdx + 1) : '';
  if (!corePart || (dashIdx >= 0 && !prePart)) return null;

  const rawCoreSegments = corePart.split('.');
  if (rawCoreSegments.length < 2 || rawCoreSegments.length > 4) return null;

  const core: number[] = [];
  for (const seg of rawCoreSegments) {
    if (!NUMERIC_RE.test(seg)) return null;
    const parsed = Number(seg);
    if (!Number.isSafeInteger(parsed)) return null;
    core.push(parsed);
  }
  while (core.length < 3) {
    core.push(0);
  }

  let prerelease: string[] = [];
  if (dashIdx >= 0) {
    prerelease = prePart.split('.');
    if (prerelease.some((part) => part.length === 0)) return null;
  }

  return { core, prerelease };
}

function comparePrereleaseIdentifier(a: string, b: string): -1 | 0 | 1 {
  const aNum = NUMERIC_RE.test(a);
  const bNum = NUMERIC_RE.test(b);
  if (aNum && bNum) {
    const ai = BigInt(a);
    const bi = BigInt(b);
    return ai < bi ? -1 : ai > bi ? 1 : 0;
  }
  if (aNum !== bNum) {
    // Per SemVer 2.0.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
    return aNum ? -1 : 1;
  }
  return a < b ? -1 : a > b ? 1 : 0;
}

/**
 * Compares two SemVer strings according to SemVer 2.0.0 precedence.
 * Returns `1` if `a > b`, `-1` if `a < b`, `0` if equal, or `null` if either is unparseable.
 */
export function compareSemver(
  a: string | null | undefined,
  b: string | null | undefined
): -1 | 0 | 1 | null {
  const parsedA = parseSemver(a);
  const parsedB = parseSemver(b);
  if (!parsedA || !parsedB) return null;

  const maxLen = Math.max(parsedA.core.length, parsedB.core.length);
  for (let i = 0; i < maxLen; i += 1) {
    const av = parsedA.core[i] ?? 0;
    const bv = parsedB.core[i] ?? 0;
    if (av !== bv) return av > bv ? 1 : -1;
  }

  const aPre = parsedA.prerelease;
  const bPre = parsedB.prerelease;
  if (aPre.length === 0 && bPre.length === 0) return 0;
  if (aPre.length === 0) return 1;
  if (bPre.length === 0) return -1;

  const minPre = Math.min(aPre.length, bPre.length);
  for (let i = 0; i < minPre; i += 1) {
    const cmp = comparePrereleaseIdentifier(aPre[i], bPre[i]);
    if (cmp !== 0) return cmp;
  }
  if (aPre.length === bPre.length) return 0;
  return aPre.length > bPre.length ? 1 : -1;
}

/** Returns `true` strictly when `candidate` is a newer SemVer release than `installed` (`>`). */
export function isVersionNewer(
  candidate: string | null | undefined,
  installed: string | null | undefined
): boolean {
  return compareSemver(candidate, installed) === 1;
}
