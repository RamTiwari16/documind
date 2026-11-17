import { Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  Observable,
  catchError,
  defer,
  finalize,
  map,
  of,
  retry,
  shareReplay,
  tap,
  throwError,
  timer,
} from 'rxjs';
import type { AuthResponse, UserProfile } from '../../shared/api/models';
import { AuthService as AuthApi } from '../api/generated/auth/auth.service';
import { statusOf } from '../http/api-error';
import { safeReturnUrl } from './return-url';
import { TokenStore } from './token-store';

/** How long to wait before retrying a refresh that lost a race with another tab (ADR-002: the winner's cookie is already in the jar). */
export const REFRESH_CONFLICT_DELAY_MS = new InjectionToken<number>('REFRESH_CONFLICT_DELAY_MS', {
  providedIn: 'root',
  factory: () => 400,
});

/** A refresh answered like this means the session is over; a network failure or a 5xx might pass, so those keep the session. */
const SESSION_ENDING_STATUSES: readonly number[] = [400, 401, 403, 409];

/**
 * Who is signed in, and the only place a session starts or ends (ADR-013). The access token is in memory (`TokenStore`); a reload
 * restores the session from the HttpOnly refresh cookie. Everything here is usability: the server decides what a caller may do.
 */
@Injectable({ providedIn: 'root' })
export class AuthSession {
  private readonly api = inject(AuthApi);
  private readonly tokens = inject(TokenStore);
  private readonly router = inject(Router);
  private readonly conflictDelayMs = inject(REFRESH_CONFLICT_DELAY_MS);

  private readonly profile = signal<UserProfile | null>(null);
  private inflight: Observable<string> | null = null;

  readonly user = this.profile.asReadonly();
  readonly isAuthenticated = computed(
    () => this.tokens.token() !== null && this.profile() !== null,
  );
  readonly role = computed(() => this.profile()?.role ?? null);

  login(email: string, password: string): Observable<UserProfile> {
    return this.api.login({ email, password }).pipe(
      tap((response) => this.accept(response)),
      map((response) => response.user),
    );
  }

  /**
   * A new access token. Any number of callers share ONE request (single flight), because the server rotates the refresh token on
   * every call and a second parallel refresh would look like token reuse and revoke the whole family (ADR-002).
   * A 409 means another tab won the rotation: retry once, then give up. A refresh the server refuses ends the session here.
   */
  refresh(): Observable<string> {
    this.inflight ??= defer(() => this.api.refreshToken()).pipe(
      retry({
        count: 1,
        delay: (error) =>
          statusOf(error) === 409 ? timer(this.conflictDelayMs) : throwError(() => error),
      }),
      tap({
        next: (response) => this.accept(response),
        error: (error: unknown) => {
          const status = statusOf(error);
          if (status !== null && SESSION_ENDING_STATUSES.includes(status)) {
            this.endSession();
          }
        },
      }),
      map((response) => response.accessToken),
      finalize(() => {
        this.inflight = null;
      }),
      shareReplay({ bufferSize: 1, refCount: false }),
    );

    return this.inflight;
  }

  /** Start-up: try the refresh cookie. Failing is not an error, it just means nobody is signed in. */
  async restore(): Promise<void> {
    await new Promise<void>((resolve) => {
      this.refresh()
        .pipe(catchError(() => of(null)))
        .subscribe({ complete: resolve });
    });
  }

  /** Ends the session on the server and here. A dead network must not leave the user looking signed in, so local state is cleared either way. */
  logout(): Observable<void> {
    return this.api.logout().pipe(
      catchError(() => of(undefined)),
      map(() => undefined),
      finalize(() => this.endSession()),
    );
  }

  /** Forgets the session locally. */
  endSession(): void {
    this.tokens.clear();
    this.profile.set(null);
  }

  /** The session is over and the user must sign in again: forget it and go to the login page, remembering where they were. */
  expire(): void {
    this.endSession();
    this.redirectToLogin();
  }

  redirectToLogin(): void {
    const current = this.router.url;
    if (current === '/login' || current.startsWith('/login?')) {
      return;
    }

    const returnUrl = safeReturnUrl(current, '/');
    void this.router.navigate(['/login'], { queryParams: returnUrl === '/' ? {} : { returnUrl } });
  }

  private accept(response: AuthResponse): void {
    this.tokens.set(response.accessToken);
    this.profile.set(response.user);
  }
}
