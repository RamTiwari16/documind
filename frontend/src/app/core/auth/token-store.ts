import { Injectable, signal } from '@angular/core';

/**
 * Holds the access token **in memory only** (ADR-013): never localStorage, sessionStorage, a cookie or the URL. A page reload loses it
 * on purpose and the session is restored from the HttpOnly refresh cookie. Nothing outside `core/auth` should read it; the bearer
 * interceptor and the chat stream (fetch) are the two consumers.
 */
@Injectable({ providedIn: 'root' })
export class TokenStore {
  private readonly current = signal<string | null>(null);

  readonly token = this.current.asReadonly();

  set(token: string): void {
    this.current.set(token);
  }

  clear(): void {
    this.current.set(null);
  }
}
