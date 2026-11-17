import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { safeReturnUrl } from '../../../core/auth/return-url';
import { ApiError } from '../../../core/http/api-error';
import { LoginCredentials, LoginFormComponent } from '../ui/login-form.component';

@Component({
  selector: 'app-login-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [LoginFormComponent],
  styles: `
    main {
      box-sizing: border-box;
      max-width: 26rem;
      margin: 0 auto;
      padding: 2rem 1rem;
    }
  `,
  template: `
    <main>
      <h1>DocuMind</h1>
      <p class="muted">Sign in to ask questions about your documents.</p>
      <app-login-form [busy]="busy()" [error]="error()" (submitted)="signIn($event)" />
    </main>
  `,
})
export class LoginPage {
  private readonly session = inject(AuthSession);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  protected signIn(credentials: LoginCredentials): void {
    if (this.busy()) {
      return;
    }

    this.busy.set(true);
    this.error.set(null);

    this.session.login(credentials.email, credentials.password).subscribe({
      next: () => {
        // Only an in-app path is followed (ADR-013): a crafted ?returnUrl= cannot send the user to another site.
        const target = safeReturnUrl(this.route.snapshot.queryParamMap.get('returnUrl'), '/');
        void this.router.navigateByUrl(target);
      },
      error: (failure: unknown) => {
        this.error.set(messageFor(failure));
        this.busy.set(false);
      },
    });
  }
}

/** The same words for a wrong password, an unknown email and a locked account: the server does not say which, and neither do we. */
function messageFor(failure: unknown): string {
  if (!(failure instanceof ApiError)) {
    return 'Something went wrong. Please try again.';
  }

  switch (failure.status) {
    case 401:
      return 'The email or password is not correct, or the account is temporarily locked.';
    case 429:
      return failure.retryAfterSeconds === null
        ? 'Too many sign-in attempts. Please wait a little and try again.'
        : `Too many sign-in attempts. Please try again in ${failure.retryAfterSeconds} seconds.`;
    default:
      return failure.message;
  }
}
