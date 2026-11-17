import { HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, of, switchMap, throwError } from 'rxjs';
import { AuthSession } from '../auth/auth-session';
import { TokenStore } from '../auth/token-store';
import { isAuthEndpoint, isSameOriginApiUrl } from './api-url';
import { statusOf } from './api-error';

/**
 * Adds the bearer token to this app's own `/api/` requests and nowhere else (A5), and recovers from an expired token (ADR-013):
 * a 401 triggers ONE refresh (shared by every request that failed at the same time) and the request is replayed ONCE. A request that
 * failed because it carried a token that has since been replaced is simply replayed with the new one: it must not cause a second
 * refresh, which the server would take for token reuse. A second 401, or a refresh the server refuses, ends the session.
 * Login, refresh and logout are never touched.
 */
export const authInterceptor: HttpInterceptorFn = (request, next) => {
  if (!isSameOriginApiUrl(request.url) || isAuthEndpoint(request.url)) {
    return next(request);
  }

  const tokens = inject(TokenStore);
  const session = inject(AuthSession);
  const send = (token: string | null) =>
    next(
      token === null
        ? request
        : request.clone({ setHeaders: { Authorization: `Bearer ${token}` } }),
    );
  const usedToken = tokens.token();

  return send(usedToken).pipe(
    catchError((error: unknown) => {
      if (statusOf(error) !== 401) {
        return throwError(() => error);
      }

      const current = tokens.token();
      const newToken$ =
        current !== null && current !== usedToken
          ? of(current)
          : session.refresh().pipe(
              catchError(() => {
                if (!session.isAuthenticated()) {
                  session.redirectToLogin();
                }

                return throwError(() => error);
              }),
            );

      return newToken$.pipe(
        switchMap((token) =>
          send(token).pipe(
            catchError((second: unknown) => {
              if (statusOf(second) === 401) {
                session.expire();
              }

              return throwError(() => second);
            }),
          ),
        ),
      );
    }),
  );
};
