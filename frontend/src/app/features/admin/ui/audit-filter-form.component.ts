import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormControl, FormGroup, ReactiveFormsModule } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatFormField, MatHint, MatLabel } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';
import type { UserProfile } from '../../../shared/api/models';

export interface AuditFilterValues {
  readonly userId: string;
  readonly action: string;
  readonly fromDay: string;
  readonly toDay: string;
}

/** Narrow the audit log by person, action prefix and day range. The server filters; this only collects the values. */
@Component({
  selector: 'app-audit-filter-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ReactiveFormsModule, MatFormField, MatLabel, MatHint, MatInput, MatButton],
  styles: `
    :host {
      display: block;
    }
    form {
      display: grid;
      /* Four fields in a row where there is room, two on a tablet, one on a phone; the buttons follow on a row of their own. */
      grid-template-columns: minmax(0, 1fr);
      gap: 0.25rem 1rem;
      align-items: start;
    }
    @media (min-width: 34rem) {
      form {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }
    @media (min-width: 62rem) {
      form {
        grid-template-columns: repeat(4, minmax(0, 1fr));
      }
    }
    mat-form-field {
      width: 100%;
    }
    .actions {
      grid-column: 1 / -1;
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      padding-top: 0.25rem;
    }
  `,
  template: `
    <form [formGroup]="form" (ngSubmit)="apply()" aria-label="Filter the audit log">
      <mat-form-field>
        <mat-label>Person</mat-label>
        <select matNativeControl id="audit-user" formControlName="userId">
          <option value="">Everybody</option>
          @for (user of users(); track user.id) {
            <option [value]="user.id">{{ user.displayName }}</option>
          }
        </select>
      </mat-form-field>
      <mat-form-field>
        <mat-label>Action starts with</mat-label>
        <input matInput formControlName="action" maxlength="100" />
        <mat-hint>For example auth. or chat.</mat-hint>
      </mat-form-field>
      <mat-form-field>
        <mat-label>From</mat-label>
        <input matInput type="date" formControlName="fromDay" />
      </mat-form-field>
      <mat-form-field>
        <mat-label>To</mat-label>
        <input matInput type="date" formControlName="toDay" />
      </mat-form-field>
      <div class="actions">
        <button mat-flat-button type="submit">Apply</button>
        <button mat-button type="button" (click)="clear()">Clear</button>
      </div>
    </form>
  `,
})
export class AuditFilterFormComponent {
  /** The people to choose from. */
  readonly users = input<readonly UserProfile[]>([]);
  readonly applied = output<AuditFilterValues>();

  protected readonly form = new FormGroup({
    userId: new FormControl('', { nonNullable: true }),
    action: new FormControl('', { nonNullable: true }),
    fromDay: new FormControl('', { nonNullable: true }),
    toDay: new FormControl('', { nonNullable: true }),
  });

  protected apply(): void {
    this.applied.emit(this.form.getRawValue());
  }

  protected clear(): void {
    this.form.reset({ userId: '', action: '', fromDay: '', toDay: '' });
    this.apply();
  }
}
