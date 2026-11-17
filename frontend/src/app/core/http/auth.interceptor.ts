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
 * A request belongs to the sign-in it was made under (the session's epoch): if the user signed out, or somebody else signed in, while it was
 * on its way, its 401 is just an error. It is neither refreshed nor replayed: replaying it would run it with the NEXT user's token, and
 * refreshing for it would sign the client back in with a cookie that may still be live. The same goes for a request that carried no token
 * at all (made after sign-out, while the page was still on screen): there is nothing to renew, and a refresh would revive the session.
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
  const epoch = session.epoch();

  return send(usedToken).pipe(
    catchError((error: unknown) => {
      // No token was sent: nobody was signed in (or the user had just signed out), so there is no session to renew. Only start-up
      // may begin a session from the cookie; refreshing here would sign a signed-out client back in.
      if (usedToken === null || statusOf(error) !== 401 || session.epoch() !== epoch) {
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
              // Only for the sign-in this request was made under: a slow replay of an earlier user's request must not end the next one's.
              if (statusOf(second) === 401 && session.epoch() === epoch) {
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
