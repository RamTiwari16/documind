import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatError, MatFormField, MatHint, MatLabel } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';

/** Limits the server enforces (Folder.MaxNameLength, MaxDescriptionLength); the form only saves a round trip. */
export const FOLDER_NAME_MAX = 100;
export const FOLDER_DESCRIPTION_MAX = 500;

export interface NewFolder {
  readonly name: string;
  readonly description: string;
}

@Component({
  selector: 'app-folder-create-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ReactiveFormsModule, MatFormField, MatLabel, MatError, MatHint, MatInput, MatButton],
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
        <mat-label>Folder name</mat-label>
        <input matInput formControlName="name" [attr.maxlength]="nameMax" required />
        @if (form.controls.name.hasError('required')) {
          <mat-error>Enter a name for the folder.</mat-error>
        }
      </mat-form-field>
      <mat-form-field>
        <mat-label>Description (optional)</mat-label>
        <textarea
          matInput
          formControlName="description"
          rows="2"
          [attr.maxlength]="descriptionMax"
        ></textarea>
        <mat-hint align="end"
          >{{ form.controls.description.value.length }} / {{ descriptionMax }}</mat-hint
        >
      </mat-form-field>
      @if (error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }
      <button mat-flat-button type="submit" [disabled]="busy()">Create folder</button>
    </form>
  `,
})
export class FolderCreateFormComponent {
  readonly busy = input(false);
  readonly error = input<string | null>(null);
  readonly created = output<NewFolder>();

  protected readonly nameMax = FOLDER_NAME_MAX;
  protected readonly descriptionMax = FOLDER_DESCRIPTION_MAX;
  protected readonly form = new FormGroup({
    name: new FormControl('', {
      nonNullable: true,
      validators: [
        Validators.required,
        Validators.pattern(/\S/),
        Validators.maxLength(FOLDER_NAME_MAX),
      ],
    }),
    description: new FormControl('', {
      nonNullable: true,
      validators: [Validators.maxLength(FOLDER_DESCRIPTION_MAX)],
    }),
  });

  /** Called by the page after the folder was created. */
  reset(): void {
    this.form.reset({ name: '', description: '' });
  }

  protected submit(): void {
    if (this.busy()) {
      return;
    }

    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }

    this.created.emit(this.form.getRawValue());
  }
}
