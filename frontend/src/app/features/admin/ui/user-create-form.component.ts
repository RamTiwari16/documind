import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatError, MatFormField, MatHint, MatLabel } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';
import { MatOption } from '@angular/material/core';
import { MatSelect, MatSelectTrigger } from '@angular/material/select';
import type { CreateUserRequest, Role } from '../../../shared/api/models';

/** The server's own limits (CreateUserCommandValidator): the form only saves a round trip, the server decides. */
export const MIN_PASSWORD_LENGTH = 12;

/** Admin: add a user. The password is typed here once and goes to the server; it is not kept, shown or logged anywhere. */
@Component({
  selector: 'app-user-create-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ReactiveFormsModule,
    MatFormField,
    MatLabel,
    MatError,
    MatHint,
    MatInput,
    MatSelect,
    MatSelectTrigger,
    MatOption,
    MatButton,
  ],
  styles: `
    form {
      display: grid;
      gap: 0.25rem;
    }
    button[type='submit'] {
      margin-top: 0.5rem;
      transition: transform 0.25s var(--dm-ease);
    }
    button[type='submit']:not(:disabled):hover {
      transform: translateY(-2px);
    }
  `,
  template: `
    <form [formGroup]="form" (ngSubmit)="submit()" novalidate>
      <mat-form-field>
        <mat-label>Email</mat-label>
        <input matInput type="email" formControlName="email" autocomplete="off" required />
        @if (form.controls.email.hasError('required')) {
          <mat-error>Enter an email address.</mat-error>
        } @else if (form.controls.email.hasError('email')) {
          <mat-error>That does not look like an email address.</mat-error>
        }
      </mat-form-field>
      <mat-form-field>
        <mat-label>Name</mat-label>
        <input matInput formControlName="displayName" autocomplete="off" required />
        @if (form.controls.displayName.hasError('required')) {
          <mat-error>Enter a name.</mat-error>
        }
      </mat-form-field>
      <mat-form-field subscriptSizing="dynamic">
        <mat-label>Password</mat-label>
        <input
          matInput
          type="password"
          formControlName="password"
          autocomplete="new-password"
          required
        />
        <mat-hint
          >At least {{ minPassword }} characters, with upper and lower case letters and a
          digit.</mat-hint
        >
        @if (
          form.controls.password.hasError('required') ||
          form.controls.password.hasError('minlength')
        ) {
          <mat-error>The password must have at least {{ minPassword }} characters.</mat-error>
        }
      </mat-form-field>
      <mat-form-field>
        <mat-label>Role</mat-label>
        <mat-select formControlName="role">
          <!-- The closed field shows the role's name; the long sentence is only in the list (it did not fit and was cut off). -->
          <mat-select-trigger>{{ form.controls.role.value }}</mat-select-trigger>
          <mat-option value="Viewer">Viewer (reads documents, asks questions)</mat-option>
          <mat-option value="Manager"
            >Manager (also uploads to folders with Write access)</mat-option
          >
          <mat-option value="Admin">Admin (everything, including users and permissions)</mat-option>
        </mat-select>
      </mat-form-field>
      <mat-form-field>
        <mat-label>Department</mat-label>
        <input matInput formControlName="department" autocomplete="off" />
      </mat-form-field>
      <mat-form-field>
        <mat-label>Language of the answers</mat-label>
        <mat-select formControlName="language">
          <mat-option value="en">English</mat-option>
          <mat-option value="hi">हिन्दी</mat-option>
        </mat-select>
      </mat-form-field>
      @if (error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }
      <button mat-flat-button type="submit" [disabled]="busy()">Create user</button>
    </form>
  `,
})
export class UserCreateFormComponent {
  readonly busy = input(false);
  readonly error = input<string | null>(null);
  readonly created = output<CreateUserRequest>();

  protected readonly minPassword = MIN_PASSWORD_LENGTH;
  protected readonly form = new FormGroup({
    email: new FormControl('', {
      nonNullable: true,
      validators: [Validators.required, Validators.email],
    }),
    displayName: new FormControl('', {
      nonNullable: true,
      validators: [Validators.required, Validators.pattern(/\S/)],
    }),
    password: new FormControl('', {
      nonNullable: true,
      validators: [Validators.required, Validators.minLength(MIN_PASSWORD_LENGTH)],
    }),
    role: new FormControl<Role>('Viewer', { nonNullable: true }),
    department: new FormControl('', { nonNullable: true }),
    language: new FormControl('en', { nonNullable: true }),
  });

  /** Called by the page after the user was created: the password must not stay in the box. */
  reset(): void {
    this.form.reset({
      email: '',
      displayName: '',
      password: '',
      role: 'Viewer',
      department: '',
      language: 'en',
    });
  }

  protected submit(): void {
    if (this.busy()) {
      return;
    }

    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }

    const value = this.form.getRawValue();
    this.created.emit({
      email: value.email.trim(),
      displayName: value.displayName.trim(),
      password: value.password,
      role: value.role,
      department: value.department.trim(),
      language: value.language,
    });
  }
}
