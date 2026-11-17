import { ChangeDetectionStrategy, Component, effect, input, output } from '@angular/core';
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatError, MatFormField, MatLabel } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';
import { MatProgressBar } from '@angular/material/progress-bar';

export interface LoginCredentials {
  readonly email: string;
  readonly password: string;
}

/** The sign-in form. Presentational: it validates what it can and emits the credentials; the page talks to the server. */
@Component({
  selector: 'app-login-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ReactiveFormsModule,
    MatFormField,
    MatLabel,
    MatError,
    MatInput,
    MatButton,
    MatProgressBar,
  ],
  styles: `
    form {
      display: grid;
      gap: 0.5rem;
    }
    .alert {
      margin: 0;
    }
  `,
  template: `
    <form [formGroup]="form" (ngSubmit)="submit()" novalidate>
      <mat-form-field>
        <mat-label>Email</mat-label>
        <input matInput type="email" formControlName="email" autocomplete="username" required />
        @if (form.controls.email.hasError('required')) {
          <mat-error>Enter your email address.</mat-error>
        } @else if (form.controls.email.hasError('email')) {
          <mat-error>That does not look like an email address.</mat-error>
        }
      </mat-form-field>

      <mat-form-field>
        <mat-label>Password</mat-label>
        <input
          matInput
          type="password"
          formControlName="password"
          autocomplete="current-password"
          required
        />
        @if (form.controls.password.hasError('required')) {
          <mat-error>Enter your password.</mat-error>
        }
      </mat-form-field>

      @if (error(); as message) {
        <p class="alert error-text" role="alert">{{ message }}</p>
      }

      @if (busy()) {
        <mat-progress-bar mode="indeterminate" aria-label="Signing in" />
      }
      <button mat-flat-button type="submit" [disabled]="busy() || waiting()">Sign in</button>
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

  constructor() {
    // A password that was refused is not worth keeping on the screen.
    effect(() => {
      if (this.error() !== null) {
        this.form.controls.password.reset('');
      }
    });
  }

  protected submit(): void {
    if (this.busy() || this.waiting()) {
      return;
    }

    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }

    this.submitted.emit(this.form.getRawValue());
  }
}
