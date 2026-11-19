import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { safeReturnUrl } from '../../../core/auth/return-url';
import { ApiError } from '../../../core/http/api-error';
import { ThinkingOrbComponent } from '../../../shared/ui/thinking-orb.component';
import { LoginCredentials, LoginFormComponent } from '../ui/login-form.component';

@Component({
  selector: 'app-login-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.busy]': 'busy()' },
  imports: [LoginFormComponent, MatButton, ThinkingOrbComponent],
  styles: `
    :host {
      display: block;
      position: relative;
      min-height: 100dvh;
      /* clip, not hidden: a hidden box can still be scrolled by the browser (focusing a field scrolled this page by the blobs' overflow). */
      overflow: clip;
    }
    /*
     * Soft colour behind everything. Radial gradients that fade to transparent, moved with transform: no blur filter, which would be
     * redone on every frame on a machine without a GPU. (The two frosted fields keep a 4px backdrop blur over it, which is cheap.)
     */
    .blobs {
      position: absolute;
      inset: 0;
      pointer-events: none;
    }
    .blob {
      position: absolute;
      will-change: transform;
    }
    .one {
      left: -16rem;
      bottom: -12rem;
      width: 44rem;
      height: 34rem;
      background: radial-gradient(
        closest-side,
        #4cc2e9 0%,
        color-mix(in srgb, var(--dm-accent) 60%, transparent) 55%,
        transparent 100%
      );
      opacity: 0.6;
      animation: float-a 20s ease-in-out infinite;
    }
    .two {
      right: -8rem;
      top: -2rem;
      width: 30rem;
      height: 26rem;
      background: radial-gradient(
        closest-side,
        #9c43fe 0%,
        color-mix(in srgb, var(--dm-ok) 50%, transparent) 60%,
        transparent 100%
      );
      opacity: 0.5;
      animation: float-b 25s ease-in-out infinite;
    }
    .three {
      right: 4%;
      bottom: 2%;
      width: 24rem;
      height: 24rem;
      background: radial-gradient(closest-side, var(--dm-warn), transparent 100%);
      opacity: 0.22;
      animation: float-b 25s ease-in-out infinite reverse;
    }
    .four {
      left: -8rem;
      top: -2rem;
      width: 26rem;
      height: 20rem;
      background: radial-gradient(closest-side, var(--dm-raised), transparent 100%);
    }
    :host(.busy) .blob {
      animation-play-state: paused;
    }
    /*
     * The colour is for the corners. Behind the form it fades to the plain page colour, so the text on it (the subtitle, the labels, "Go back",
     * the error) keeps the contrast it was chosen for on that colour; on a phone this covers most of the screen.
     */
    .calm {
      position: absolute;
      inset: 0;
      pointer-events: none;
      background: radial-gradient(
        ellipse 22rem 26rem at 50% 50%,
        var(--dm-surface) 0%,
        var(--dm-surface) 70%,
        transparent 100%
      );
    }
    @keyframes float-a {
      50% {
        transform: translate(-14px, 14px);
      }
    }
    @keyframes float-b {
      50% {
        transform: translate(14px, -14px);
      }
    }
    .brand {
      position: absolute;
      top: 1rem;
      left: 1rem;
      z-index: 2;
      display: flex;
      align-items: center;
      gap: 0.55rem;
      margin: 0;
      font-family: var(--dm-mono);
      font-size: 0.75rem;
      font-weight: 800;
      letter-spacing: 0.14em;
      text-transform: uppercase;
    }
    .brand svg {
      width: 1.5rem;
      height: 1.5rem;
    }
    @media (min-width: 48rem) {
      .brand {
        left: 50%;
        transform: translateX(-50%);
      }
    }
    main {
      position: relative;
      z-index: 1;
      box-sizing: border-box;
      display: grid;
      place-content: center;
      justify-items: center;
      gap: 1rem;
      min-height: 100dvh;
      padding: 5rem 1rem 2.5rem;
    }
    .notice {
      width: min(20rem, 100%);
      box-sizing: border-box;
      padding: 0.75rem 1rem;
      border-radius: 0.875rem;
      background: var(--dm-raised);
      box-shadow: inset 0 0 0 1px var(--dm-rule);
      font-size: 0.875rem;
    }
    .notice p {
      margin: 0 0 0.75rem;
    }
    .waiting {
      margin: 0;
      font-size: 0.875rem;
    }
    /* While a sign-in is checked: the thinking orb, as the supplied design shows a loading card. It fades in after a beat, so a quick answer never flashes it. A plain scrim, not a blur: see the blobs. */
    .overlay {
      position: fixed;
      inset: 0;
      z-index: 50;
      display: grid;
      place-items: center;
      padding: 1rem;
      background: color-mix(in srgb, var(--dm-surface) 72%, transparent);
      animation: appear 0.3s ease 0.3s both;
    }
    .card {
      display: grid;
      justify-items: center;
      gap: 0.5rem;
      width: min(16rem, 100%);
      padding: 1.25rem 1.5rem 1.5rem;
      border-radius: 1.25rem;
      background: var(--dm-raised);
      box-shadow:
        inset 0 0 0 1px var(--dm-rule),
        0 1.5rem 3rem -1rem rgb(0 0 0 / 0.35);
    }
    .card .orb {
      width: 8rem;
    }
    .card p {
      margin: 0;
      font-weight: 500;
    }
    @keyframes appear {
      from {
        opacity: 0;
      }
    }
    @media (prefers-reduced-motion: reduce) {
      .blob,
      .overlay {
        animation: none;
      }
    }
  `,
  template: `
    <div class="blobs" aria-hidden="true">
      <div class="blob one"></div>
      <div class="blob two"></div>
      <div class="blob three"></div>
      <div class="blob four"></div>
    </div>
    <div class="calm" aria-hidden="true"></div>

    <p class="brand">
      <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
        <circle cx="12" cy="12" r="8.5" fill="none" stroke="currentColor" stroke-width="2.4" />
        <circle cx="18.2" cy="6" r="2.4" fill="currentColor" />
      </svg>
      DocuMind
    </p>

    <main>
      @if (session.signOutIncomplete()) {
        <div role="status" class="notice">
          <p>
            You were signed out on this device, but the server could not be reached, so your session
            there may still be active for up to 7 days. Try signing out again, or close this browser
            window.
          </p>
          <button mat-stroked-button type="button" [disabled]="retrying()" (click)="retrySignOut()">
            Try signing out again
          </button>
        </div>
      }
      @if (session.signingOut()) {
        <p class="waiting muted" aria-live="polite">Finishing signing you out…</p>
      }
      <app-login-form
        [busy]="busy()"
        [waiting]="session.signingOut()"
        [error]="error()"
        (submitted)="signIn($event)"
      />
    </main>

    <!-- Always in the page (a live region that appears together with its text is not announced by every screen reader). -->
    <p class="visually-hidden" role="status">{{ busy() ? 'Signing you in…' : '' }}</p>
    @if (busy()) {
      <div class="overlay" aria-hidden="true">
        <div class="card">
          <div class="orb"><app-thinking-orb [active]="true" /></div>
          <p>Signing you in…</p>
        </div>
      </div>
    }
  `,
})
export class LoginPage {
  protected readonly session = inject(AuthSession);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly retrying = signal(false);

  protected retrySignOut(): void {
    if (this.retrying()) {
      return;
    }

    this.retrying.set(true);
    this.session.retrySignOut().subscribe({ complete: () => this.retrying.set(false) });
  }

  protected signIn(credentials: LoginCredentials): void {
    // Not while the previous sign-out is still on its way: its answer would delete the refresh cookie of the session this starts.
    if (this.busy() || this.session.signingOut()) {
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
