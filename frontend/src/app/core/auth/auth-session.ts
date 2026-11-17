import { Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  Observable,
  Subscription,
  catchError,
  defer,
  finalize,
  map,
  mergeMap,
  of,
  retry,
  shareReplay,
  tap,
  throwError,
  timeout,
  timer,
} from 'rxjs';
import type { AuthResponse, UserProfile } from '../../shared/api/models';
import { AuthService as AuthApi } from '../api/generated/auth/auth.service';
import { ApiError, statusOf } from '../http/api-error';
import { safeReturnUrl } from './return-url';
import { TokenStore } from './token-store';

/** How long to wait before retrying a refresh that lost a race with another tab (ADR-002: the winner's cookie is already in the jar). */
export const REFRESH_CONFLICT_DELAY_MS = new InjectionToken<number>('REFRESH_CONFLICT_DELAY_MS', {
  providedIn: 'root',
  factory: () => 400,
});

/** How long the start-up refresh may take. A server that accepts the connection and never answers would otherwise leave a blank page. */
export const RESTORE_TIMEOUT_MS = new InjectionToken<number>('RESTORE_TIMEOUT_MS', {
  providedIn: 'root',
  factory: () => 10_000,
});

/** The Web Locks name every tab of this app takes around a refresh, so two tabs never present the same refresh token at once. */
export const REFRESH_LOCK = 'documind-refresh';

/** A refresh answered like this means the session is over; a network failure or a 5xx might pass, so those keep the session. */
const SESSION_ENDING_STATUSES: readonly number[] = [400, 401, 403, 409];

/** What a sign-out achieved: `reachedServer` false means the refresh cookie was NOT revoked (the call failed), only this tab forgot. */
export interface LogoutResult {
  readonly reachedServer: boolean;
}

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
  private readonly restoreTimeoutMs = inject(RESTORE_TIMEOUT_MS);

  private readonly profile = signal<UserProfile | null>(null);
  private inflight: Observable<string> | null = null;
  /** Bumped every time a session ends. A refresh that was started before that must not bring the session back when it finishes. */
  private generation = 0;
  private readonly serverSessionMayLive = signal(false);

  readonly user = this.profile.asReadonly();
  readonly isAuthenticated = computed(
    () => this.tokens.token() !== null && this.profile() !== null,
  );
  readonly role = computed(() => this.profile()?.role ?? null);
  /** True after a sign-out that could not reach the server: the login page says so and offers another try (the cookie may still be valid). */
  readonly signOutIncomplete = this.serverSessionMayLive.asReadonly();

  login(email: string, password: string): Observable<UserProfile> {
    return this.api.login({ email, password }).pipe(
      tap((response) => {
        this.serverSessionMayLive.set(false);
        this.accept(response);
      }),
      map((response) => response.user),
    );
  }

  /**
   * A new access token. Any number of callers share ONE request (single flight), because the server rotates the refresh token on
   * every call and a second parallel refresh would look like token reuse and revoke the whole family (ADR-002). Across **tabs** the same
   * is done with a Web Lock: the second tab waits until the first has its new cookie, then refreshes with that (a normal second rotation),
   * instead of presenting the old one. (A 409 from the server still means a race got through, and is retried once.)
   * A 409 means another tab won the rotation: retry once, then give up. A refresh the server refuses ends the session here.
   * A refresh that finishes after the session was ended (the user signed out meanwhile) is discarded, not applied.
   */
  refresh(): Observable<string> {
    if (this.inflight === null) {
      const started = this.generation;
      const flight: Observable<string> = this.exclusively(() =>
        defer(() => this.api.refreshToken()).pipe(
          retry({
            count: 1,
            delay: (error) =>
              statusOf(error) === 409 ? timer(this.conflictDelayMs) : throwError(() => error),
          }),
        ),
      ).pipe(
        mergeMap((response) =>
          this.generation === started
            ? of(response)
            : throwError(() => new ApiError(401, null, 'You were signed out.', null, null, null)),
        ),
        tap({
          next: (response) => this.accept(response),
          error: (error: unknown) => {
            const status = statusOf(error);
            if (
              this.generation === started &&
              status !== null &&
              SESSION_ENDING_STATUSES.includes(status)
            ) {
              this.endSession();
            }
          },
        }),
        map((response) => response.accessToken),
        finalize(() => {
          if (this.inflight === flight) {
            this.inflight = null;
          }
        }),
        shareReplay({ bufferSize: 1, refCount: false }),
      );
      this.inflight = flight;
    }

    return this.inflight;
  }

  /** Start-up: try the refresh cookie. Failing (or taking too long) is not an error, it just means nobody is signed in. */
  async restore(): Promise<void> {
    await new Promise<void>((resolve) => {
      this.refresh()
        .pipe(
          timeout(this.restoreTimeoutMs),
          catchError(() => of(null)),
        )
        .subscribe({ complete: resolve });
    });
  }

  /**
   * Ends the session on the server and here. The local state is always cleared (a dead network must not leave the user looking signed in),
   * but the result says whether the server was reached: if not, the HttpOnly refresh cookie is still valid for up to 7 days, and on a shared
   * computer the next visitor's page load would restore this user. The login page tells the user and offers another try.
   */
  logout(): Observable<LogoutResult> {
    return this.api.logout().pipe(
      map((): LogoutResult => ({ reachedServer: true })),
      catchError(() => of<LogoutResult>({ reachedServer: false })),
      tap((result) => {
        this.endSession();
        this.serverSessionMayLive.set(!result.reachedServer);
      }),
      finalize(() => this.endSession()),
    );
  }

  /** Another try at the sign-out that did not reach the server (the access token is already gone; the cookie is what is revoked). */
  retrySignOut(): Observable<LogoutResult> {
    return this.logout();
  }

  /** Forgets the session locally, and with it any refresh that is still on its way. */
  endSession(): void {
    this.generation++;
    this.inflight = null;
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

  /**
   * Runs `work` while holding the app-wide refresh lock, so only one tab at a time has a refresh request in flight. Where the browser has no
   * Web Locks (or a test environment has none) it just runs. Unsubscribing before the lock was granted gives up waiting; after, it releases it.
   */
  private exclusively<T>(work: () => Observable<T>): Observable<T> {
    const locks = typeof navigator === 'undefined' ? undefined : navigator.locks;
    if (locks === undefined) {
      return defer(work);
    }

    return new Observable<T>((subscriber) => {
      const abort = new AbortController();
      let release: (() => void) | undefined;
      let inner: Subscription | undefined;

      locks
        .request(
          REFRESH_LOCK,
          { signal: abort.signal },
          () =>
            new Promise<void>((resolve) => {
              release = resolve;
              inner = work().subscribe({
                next: (value) => subscriber.next(value),
                error: (error: unknown) => {
                  subscriber.error(error);
                  resolve();
                },
                complete: () => {
                  subscriber.complete();
                  resolve();
                },
              });
            }),
        )
        .catch(() => undefined); // an AbortError: nobody wants the lock any more

      return () => {
        abort.abort();
        inner?.unsubscribe();
        release?.();
      };
    });
  }
}
