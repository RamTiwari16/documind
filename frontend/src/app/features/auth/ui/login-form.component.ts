import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { IconComponent } from '../../../shared/ui/icon.component';

export interface LoginCredentials {
  readonly email: string;
  readonly password: string;
}

type Step = 'email' | 'password';

/**
 * The sign-in form, in two steps like the glass sign-up design the owner supplied: the email, then (with the email still on screen and
 * editable, so a password manager sees the pair) the password. Presentational: it validates what it can and emits the credentials; the page
 * talks to the server. Nothing is shown or sent that the server does not use (no social sign-in, no sign-up, no password rule beyond "given").
 */
@Component({
  selector: 'app-login-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ReactiveFormsModule, IconComponent],
  styles: `
    :host {
      display: block;
      width: min(20rem, 100%);
      margin: 0 auto;
      /* The glass sheen: white on the sage page, a faint lift on the night page (white at 50% would turn the pills grey and sink the text). */
      --hi: light-dark(rgb(255 255 255 / 0.5), rgb(255 255 255 / 0.1));
      --lo: light-dark(rgb(255 255 255 / 0.1), rgb(255 255 255 / 0.03));
      --edge: light-dark(rgb(255 255 255 / 0.55), rgb(255 255 255 / 0.12));
    }
    /* backwards, not both: after the entrance nothing may be left on the element (a leftover filter would make it a backdrop root, and the frosted blur inside would see nothing). */
    .rise {
      animation: rise 0.5s var(--dm-ease) backwards;
    }
    h1 {
      margin: 0 0 0.75rem;
      font-family: ui-serif, Georgia, Cambria, 'Times New Roman', serif;
      font-size: clamp(2.25rem, 9vw, 3.25rem);
      font-weight: 300;
      line-height: 1.05;
      letter-spacing: -0.02em;
      text-align: center;
      text-wrap: balance;
    }
    .sub {
      margin: 0 0 2rem;
      font-size: 0.875rem;
      font-weight: 500;
      text-align: center;
      color: var(--dm-muted);
    }
    fieldset {
      display: grid;
      gap: 1.6rem;
      min-width: 0;
      margin: 0;
      padding: 0;
      border: 0;
    }
    .field {
      position: relative;
    }
    .float {
      position: absolute;
      top: -1.4rem;
      left: 1rem;
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--dm-muted);
      animation: rise 0.3s ease backwards;
    }
    /* The glass pill: a frosted gradient, inset highlights, and a border whose bright arc turns when the field is focused. */
    .glass {
      position: relative;
      display: flex;
      align-items: center;
      gap: 0.25rem;
      height: 3.25rem;
      padding: 0.25rem;
      border-radius: 999px;
      -webkit-backdrop-filter: blur(4px);
      backdrop-filter: blur(4px);
      background: linear-gradient(-75deg, var(--lo), var(--hi), var(--lo));
      box-shadow:
        inset 0 0.125em 0.125em var(--edge),
        inset 0 -0.125em 0.125em color-mix(in srgb, var(--dm-ink) 8%, transparent),
        0 0.25em 0.2em -0.15em color-mix(in srgb, var(--dm-ink) 25%, transparent);
      transition:
        box-shadow 0.4s var(--dm-ease),
        background 0.4s var(--dm-ease);
    }
    .glass::after {
      content: '';
      position: absolute;
      inset: 0;
      padding: 1.5px;
      border-radius: inherit;
      pointer-events: none;
      background: conic-gradient(
        from var(--angle-1) at 50% 50%,
        color-mix(in srgb, var(--dm-ink) 45%, transparent) 0%,
        transparent 5% 40%,
        color-mix(in srgb, var(--dm-ink) 45%, transparent) 50%,
        transparent 60% 95%,
        color-mix(in srgb, var(--dm-ink) 45%, transparent) 100%
      );
      mask:
        linear-gradient(#000 0 0) content-box,
        linear-gradient(#000 0 0);
      mask-composite: exclude;
      -webkit-mask-composite: xor;
      transition: --angle-1 0.5s ease;
    }
    .glass:focus-within {
      box-shadow:
        inset 0 0.125em 0.125em var(--edge),
        0 0 0 2px color-mix(in srgb, var(--dm-ink) 75%, transparent);
    }
    .glass:focus-within::after {
      --angle-1: -125deg;
    }
    .lead {
      flex: none;
      display: grid;
      place-items: center;
      width: 2.5rem;
      padding-left: 0.4rem;
      font-size: 1.2rem;
      color: var(--dm-ink);
      opacity: 0.8;
    }
    input {
      position: relative;
      z-index: 1;
      flex: 1;
      min-width: 0;
      height: 100%;
      padding: 0 0.25rem;
      border: 0;
      outline: none;
      background: transparent;
      color: var(--dm-ink);
      font: inherit;
      /* 16px: a smaller size makes iOS zoom the page when the field is focused (it is, right after Continue). */
      font-size: 1rem;
    }
    /* Edge draws its own "reveal" eye in a password field; there is one already. */
    input::-ms-reveal,
    input::-ms-clear {
      display: none;
    }
    input::placeholder {
      color: var(--dm-faint);
      opacity: 1;
    }
    /* A round glass button slides in at the end of the pill when there is something to act on. */
    .end {
      position: relative;
      z-index: 1;
      flex: none;
      width: 0;
      overflow: hidden;
      transition: width 0.3s var(--dm-ease);
    }
    .end.show {
      width: 2.75rem;
    }
    .round {
      display: grid;
      place-items: center;
      width: 2.5rem;
      height: 2.5rem;
      border: 0;
      border-radius: 50%;
      background: linear-gradient(-75deg, var(--lo), var(--hi));
      box-shadow:
        inset 0 0.125em 0.125em var(--edge),
        inset 0 0 0 1px color-mix(in srgb, var(--dm-ink) 22%, transparent),
        0 0.2em 0.15em -0.1em color-mix(in srgb, var(--dm-ink) 30%, transparent);
      color: var(--dm-ink);
      font-size: 1.2rem;
      cursor: pointer;
      transition:
        transform 0.4s var(--dm-ease),
        box-shadow 0.4s var(--dm-ease);
    }
    .round:hover {
      transform: scale(0.95);
    }
    .round:active {
      transform: scale(0.9);
    }
    /* The ring is drawn inside the button: the strip it sits in crops anything outside it. */
    .round:focus-visible {
      outline: none;
      box-shadow:
        inset 0 0 0 2px var(--dm-ink),
        inset 0 0.125em 0.125em var(--edge);
    }
    .round:disabled {
      opacity: 0.45;
      cursor: default;
      transform: none;
    }
    .back:focus-visible {
      outline: 2px solid var(--dm-ink);
      outline-offset: 2px;
    }
    .eye {
      width: 2rem;
      height: 2rem;
      margin-right: 0.15rem;
      background: none;
      box-shadow: none;
      font-size: 1.1rem;
      opacity: 0.8;
    }
    .back {
      display: inline-flex;
      align-items: center;
      gap: 0.5rem;
      justify-self: start;
      padding: 0.25rem 0.1rem;
      border: 0;
      background: none;
      color: var(--dm-muted);
      font: inherit;
      font-size: 0.875rem;
      cursor: pointer;
      transition: color 0.2s ease;
    }
    .back:hover {
      color: var(--dm-ink);
    }
    .message {
      margin: 0;
      font-size: 0.8125rem;
      line-height: 1.45;
      text-align: center;
    }
    @keyframes rise {
      from {
        opacity: 0;
        transform: translateY(6px);
        filter: blur(6px);
      }
      to {
        opacity: 1;
        transform: none;
        filter: blur(0);
      }
    }
    @media (prefers-reduced-motion: reduce) {
      .rise,
      .float {
        animation: none;
      }
    }
  `,
  template: `
    <div class="rise">
      <h1>{{ step() === 'email' ? 'Welcome back' : 'Enter your password' }}</h1>
      <p class="sub">
        {{
          step() === 'email'
            ? 'Sign in to ask questions about your documents.'
            : 'The password for this account.'
        }}
      </p>
    </div>

    <form [formGroup]="form" (submit)="submit($event)" novalidate>
      <fieldset [disabled]="busy()">
        <div class="field rise">
          @if (step() === 'password') {
            <span class="float" aria-hidden="true">Email</span>
          }
          <div class="glass">
            <app-icon class="lead" name="mail" />
            <input
              #emailInput
              type="email"
              formControlName="email"
              aria-label="Email"
              placeholder="Email"
              autocomplete="username"
              autocapitalize="off"
              autocorrect="off"
              spellcheck="false"
              (input)="typed()"
            />
            <span
              class="end"
              [class.show]="step() === 'email' && emailValid()"
              [attr.inert]="step() === 'email' && emailValid() ? null : ''"
            >
              <button class="round" type="button" aria-label="Continue with email" (click)="next()">
                <app-icon name="arrow-forward" />
              </button>
            </span>
          </div>
        </div>

        @if (step() === 'password') {
          <div class="field rise">
            @if (hasPassword()) {
              <span class="float" aria-hidden="true">Password</span>
            }
            <div class="glass">
              <app-icon class="lead" name="lock" />
              <input
                #passwordInput
                [type]="showPassword() ? 'text' : 'password'"
                formControlName="password"
                aria-label="Password"
                placeholder="Password"
                autocomplete="current-password"
                autocapitalize="off"
                autocorrect="off"
                spellcheck="false"
                (input)="typed()"
              />
              <span class="end show">
                <button
                  class="round eye"
                  type="button"
                  aria-label="Show password"
                  [attr.aria-pressed]="showPassword()"
                  (click)="showPassword.set(!showPassword())"
                >
                  <app-icon [name]="showPassword() ? 'visibility-off' : 'visibility'" />
                </button>
              </span>
              <span
                class="end"
                [class.show]="hasPassword()"
                [attr.inert]="hasPassword() ? null : ''"
              >
                <button class="round" type="submit" aria-label="Sign in" [disabled]="waiting()">
                  <app-icon name="arrow-forward" />
                </button>
              </span>
            </div>
          </div>
          <button class="back" type="button" (click)="back()">
            <app-icon name="arrow-back" /> Go back
          </button>
        }

        <!-- One alert at a time: what is wrong with the form now beats the server's answer to an earlier try, which is also dropped once the person types. -->
        @if (hint(); as text) {
          <p class="message error-text" role="alert">{{ text }}</p>
        } @else if (error(); as text) {
          @if (!answerIsStale()) {
            <p class="message error-text" role="alert">{{ text }}</p>
          }
        }
      </fieldset>
    </form>
  `,
})
export class LoginFormComponent {
  readonly busy = input(false);
  /** Something else must finish first (the previous sign-out): the form cannot be submitted, and says nothing about signing in. */
  readonly waiting = input(false);
  readonly error = input<string | null>(null);
  readonly submitted = output<LoginCredentials>();

  protected readonly form = new FormGroup({
    email: new FormControl('', {
      nonNullable: true,
      validators: [Validators.required, Validators.email],
    }),
    password: new FormControl('', { nonNullable: true, validators: [Validators.required] }),
  });

  protected readonly step = signal<Step>('email');
  protected readonly showPassword = signal(false);
  /** What is wrong with the form, said once the person has tried to go on. */
  protected readonly hint = signal<string | null>(null);
  /** The server's answer to the last try is out of date: the person has typed, or gone back, since. */
  protected readonly answerIsStale = signal(false);

  private readonly injector = inject(Injector);
  private readonly emailInput = viewChild<ElementRef<HTMLInputElement>>('emailInput');
  private readonly passwordInput = viewChild<ElementRef<HTMLInputElement>>('passwordInput');
  private readonly values = toSignal(this.form.valueChanges, {
    initialValue: this.form.getRawValue(),
  });
  protected readonly emailValid = computed(() => {
    this.values();
    return this.form.controls.email.valid;
  });
  protected readonly hasPassword = computed(() => (this.values().password ?? '').length > 0);

  constructor() {
    // A password that was refused is not worth keeping on the screen, and is hidden again if it had been shown.
    effect(() => {
      if (this.error() !== null) {
        this.form.controls.password.reset('');
        this.showPassword.set(false);
        this.answerIsStale.set(false);
        this.focusAfterRender(this.passwordInput);
      }
    });
  }

  protected typed(): void {
    this.hint.set(null);
    this.answerIsStale.set(true);
  }

  protected next(): void {
    if (this.busy()) {
      return;
    }

    const email = this.form.controls.email;
    if (email.invalid) {
      this.hint.set(
        email.hasError('required')
          ? 'Enter your email address.'
          : 'That does not look like an email address.',
      );
      return;
    }

    this.hint.set(null);
    this.step.set('password');
    this.focusAfterRender(this.passwordInput);
  }

  protected back(): void {
    this.form.controls.password.reset('');
    this.showPassword.set(false);
    this.hint.set(null);
    this.answerIsStale.set(true);
    this.step.set('email');
    this.focusAfterRender(this.emailInput);
  }

  /** Enter in either field, or the arrow on the password step. */
  protected submit(event: Event): void {
    event.preventDefault();
    if (this.busy()) {
      return;
    }

    // Going on from the email costs nothing: only the sign-in itself must wait for the previous sign-out.
    if (this.step() === 'email') {
      this.next();
      return;
    }

    if (this.waiting()) {
      return;
    }

    if (this.form.controls.email.invalid) {
      this.hint.set(
        this.form.controls.email.hasError('required')
          ? 'Enter your email address.'
          : 'That does not look like an email address.',
      );
      return;
    }

    if (this.form.controls.password.invalid) {
      this.hint.set('Enter your password.');
      return;
    }

    this.hint.set(null);
    // Not left showing under the "Signing you in…" card, which only dims the page.
    this.showPassword.set(false);
    this.submitted.emit(this.form.getRawValue());
  }

  private focusAfterRender(target: () => ElementRef<HTMLInputElement> | undefined): void {
    afterNextRender(() => target()?.nativeElement.focus(), { injector: this.injector });
  }
}
