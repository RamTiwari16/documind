/**
 * True for a control character (a browser strips tabs and newlines out of a URL, so `/<TAB>/evil.test` would become `//evil.test`) or
 * a backslash (browsers read `\` as `/`). A loop, not a regex: the lint rule against control characters in a regex is right in general.
 */
function hasControlOrBackslash(value: string): boolean {
  for (const char of value) {
    const code = char.codePointAt(0) ?? 0;
    if (code <= 0x1f || code === 0x7f || char === '\\') {
      return true;
    }
  }

  return false;
}

/**
 * Where to go after signing in (ADR-013). Only an in-app path is accepted: it must start with exactly one `/`. Anything a browser could
 * read as another site (`//host`, `/\host`, a scheme, tabs or newlines that a browser strips out of a URL) falls back to `fallback`.
 * `/login` itself is refused so a signed-out user cannot be sent round in a circle.
 */
export function safeReturnUrl(candidate: unknown, fallback = '/'): string {
  if (typeof candidate !== 'string' || candidate.length === 0 || candidate.length > 2048) {
    return fallback;
  }

  if (
    !candidate.startsWith('/') ||
    candidate.startsWith('//') ||
    hasControlOrBackslash(candidate)
  ) {
    return fallback;
  }

  const path = candidate.split(/[?#]/, 1)[0];
  if (path === '/login' || path.startsWith('/login/')) {
    return fallback;
  }

  try {
    return new URL(candidate, 'https://app.invalid').origin === 'https://app.invalid'
      ? candidate
      : fallback;
  } catch {
    return fallback;
  }
}
