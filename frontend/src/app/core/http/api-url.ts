const AUTH_PATHS = new Set(['/api/auth/login', '/api/auth/refresh', '/api/auth/logout']);

function parse(url: string, base: string): URL | null {
  try {
    return new URL(url, base);
  } catch {
    return null;
  }
}

/**
 * True only for a request to this app's own origin whose path is under `/api/`. The bearer token must never be attached to anything
 * else (ADR-013): the check parses the URL the way the browser will, so `//evil.test/api/x`, `\\evil.test/api/x`,
 * `https://evil.test/api/x`, `/apix` and `/api/../x` are all refused.
 */
export function isSameOriginApiUrl(url: string, base: string = location.origin): boolean {
  const parsed = parse(url, base);
  const origin = parse(base, base)?.origin;
  return (
    parsed !== null &&
    origin !== undefined &&
    parsed.origin === origin &&
    parsed.pathname.startsWith('/api/')
  );
}

/** Login, refresh and logout carry no bearer token, and a 401 from them is an answer, not a reason to refresh. */
export function isAuthEndpoint(url: string, base: string = location.origin): boolean {
  const parsed = parse(url, base);
  return (
    parsed !== null &&
    parsed.origin === parse(base, base)?.origin &&
    AUTH_PATHS.has(parsed.pathname)
  );
}
