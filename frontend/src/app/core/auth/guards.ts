import { inject } from '@angular/core';
import { CanMatchFn, Router } from '@angular/router';
import type { Role } from '../../shared/api/models';
import { AuthSession } from './auth-session';
import { safeReturnUrl } from './return-url';

/**
 * Route guards are USABILITY only (spec 14, ADR-013): they spare the user a screen that would only show errors, and `canMatch` keeps a
 * lazy chunk (the admin pages) from being downloaded by someone who may not use it. Every API call is still checked by the server,
 * which is the only thing that stops anybody.
 */

/** Signed in, or off to the login page, remembering where the user wanted to go. */
export const authGuard: CanMatchFn = () => {
  const session = inject(AuthSession);
  const router = inject(Router);

  return session.isAuthenticated() ? true : toLogin(router);
};

/** Signed in AND one of these roles. A signed-in user with the wrong role sees the "not allowed" page. */
export function roleGuard(...roles: readonly Role[]): CanMatchFn {
  return () => {
    const session = inject(AuthSession);
    const router = inject(Router);

    if (!session.isAuthenticated()) {
      return toLogin(router);
    }

    const role = session.role();
    return role !== null && roles.includes(role) ? true : router.createUrlTree(['/forbidden']);
  };
}

/** The login page itself: somebody who is already signed in has no business there. */
export const guestGuard: CanMatchFn = () => {
  const session = inject(AuthSession);
  const router = inject(Router);

  return session.isAuthenticated() ? router.createUrlTree(['/']) : true;
};

function toLogin(router: Router) {
  const wanted = router.getCurrentNavigation()?.extractedUrl.toString();
  const returnUrl = safeReturnUrl(wanted, '/');
  return router.createUrlTree(['/login'], { queryParams: returnUrl === '/' ? {} : { returnUrl } });
}
