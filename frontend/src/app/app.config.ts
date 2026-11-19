import { provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  ApplicationConfig,
  inject,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { AuthSession } from './core/auth/auth-session';
import { authInterceptor } from './core/http/auth.interceptor';
import { correlationInterceptor } from './core/http/correlation.interceptor';
import { errorInterceptor } from './core/http/error.interceptor';
import { Theme } from './core/theme/theme';
import { CURRENT_ROLE } from './shared/auth/current-role';
import { routes } from './app.routes';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes, withComponentInputBinding()),
    // Outermost first: the id is set once, errors become ApiError on the way out, and the auth interceptor (innermost) sees the raw
    // HttpErrorResponse it needs for 401 recovery (ADR-013).
    provideHttpClient(
      withInterceptors([correlationInterceptor, errorInterceptor, authInterceptor]),
    ),
    // Before the first navigation: try the refresh cookie, so a reload keeps the user signed in and the guards see the truth.
    provideAppInitializer(() => inject(AuthSession).restore()),
    // The chosen palette is put on the page before anything is drawn, the sign-in page included.
    provideAppInitializer(() => void inject(Theme)),
    // shared/ may not import core/, so the has-role directive reads the role through a token provided here (spec 4.4).
    { provide: CURRENT_ROLE, useFactory: () => inject(AuthSession).role },
  ],
};
