import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MatProgressBar } from '@angular/material/progress-bar';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { PagerComponent } from '../../../shared/ui/pager.component';
import { AuditStore } from '../data-access/audit.store';
import { AuditFilterFormComponent } from '../ui/audit-filter-form.component';
import { AuditTableComponent } from '../ui/audit-table.component';

/** Admin: the audit log. Read-only. */
@Component({
  selector: 'app-audit-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [AuditStore],
  imports: [
    MatProgressBar,
    EmptyStateComponent,
    PagerComponent,
    AuditFilterFormComponent,
    AuditTableComponent,
  ],
  template: `
    <section class="page">
      <div class="page-header">
        <h1>Audit log</h1>
      </div>

      <app-audit-filter-form [users]="store.users()" (applied)="store.apply($event)" />

      @if (store.loading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading the audit log" />
      }
      @if (store.error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }

      @if (store.items().length > 0) {
        <app-audit-table [items]="store.items()" [names]="names()" />
        <app-pager
          [page]="store.page()"
          [pageCount]="store.pageCount()"
          (pageChange)="store.goTo($event)"
        />
      } @else if (!store.loading() && store.error() === null) {
        <app-empty-state
          title="Nothing matches"
          hint="Try a wider range of days or fewer filters."
        />
      }
    </section>
  `,
})
export class AuditPage {
  protected readonly store = inject(AuditStore);
  protected readonly names = computed(
    () => new Map(this.store.users().map((u) => [u.id, u.displayName])),
  );

  constructor() {
    this.store.start();
  }
}
