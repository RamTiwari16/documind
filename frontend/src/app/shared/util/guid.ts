const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * True only for a canonical GUID. An id that comes from the address bar (`/chat/:id`, `/folders/:id`) is checked with this before it is put
 * into an API path: the generated client interpolates it as it is, so `..%2F..%2Fadmin` must never get that far.
 */
export function isGuid(value: string | null | undefined): value is string {
  return typeof value === 'string' && GUID.test(value);
}
