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
  styles: `
    .stack {
      display: grid;
      /* minmax(0, ...): a plain column grows to the table's width and pushes the page sideways; this one lets the table scroll in its card. */
      grid-template-columns: minmax(0, 1fr);
      gap: 1rem;
    }
    .filters {
      padding: 1rem 1.25rem 0.85rem;
    }
    .results {
      min-height: 5rem;
    }
  `,
  template: `
    <section class="page">
      <header class="dm-head">
        <div>
          <p class="dm-caption">Administration</p>
          <h1>Audit log</h1>
          <p class="dm-sub">
            Sign-ins, permission changes, uploads and questions, newest first. The text of a
            question or an answer is never kept here.
          </p>
        </div>
        <div class="dm-stats" role="group" aria-label="Results on this page">
          @for (stat of stats(); track stat.label; let n = $index) {
            <div class="dm-stat" [style.--n]="n">
              <span class="dm-caption">{{ stat.label }}</span>
              <b>{{ stat.count }}</b>
              <div class="dm-bar" aria-hidden="true">
                <i [style.--share]="stat.share"></i>
              </div>
            </div>
          }
        </div>
      </header>

      <div class="stack">
        <section class="dm-card filters" style="--dm-delay: 0.08s" aria-label="Filters">
          <app-audit-filter-form [users]="store.users()" (applied)="store.apply($event)" />
        </section>

        <section class="dm-card results" style="--dm-delay: 0.18s" aria-label="Entries">
          @if (store.loading()) {
            <mat-progress-bar mode="indeterminate" aria-label="Loading the audit log" />
          }
          @if (store.error(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }

          @if (store.items().length > 0) {
            <app-audit-table [items]="store.items()" [names]="names()" />
            <div class="dm-foot">
              <app-pager
                [page]="store.page()"
                [pageCount]="store.pageCount()"
                (pageChange)="store.goTo($event)"
              />
              <span class="dm-caption" style="margin-left: auto">
                {{ store.totalCount() }} {{ store.totalCount() === 1 ? 'entry' : 'entries' }}
              </span>
            </div>
          } @else if (!store.loading() && store.error() === null) {
            <app-empty-state
              title="Nothing matches"
              hint="Try a wider range of days or fewer filters."
            />
          }
        </section>
      </div>
    </section>
  `,
})
export class AuditPage {
  protected readonly store = inject(AuditStore);
  protected readonly names = computed(
    () => new Map(this.store.users().map((u) => [u.id, u.displayName])),
  );

  /** The entries on this page by outcome, and each one's share of them. */
  protected readonly stats = computed(() => {
    const items = this.store.items();
    const count = (outcome: string) => items.filter((item) => item.outcome === outcome).length;
    const share = (n: number) => (items.length === 0 ? 0 : Math.round((n / items.length) * 100));
    return [
      { label: 'Succeeded', count: count('Success'), share: share(count('Success')) },
      { label: 'Denied', count: count('Denied'), share: share(count('Denied')) },
      { label: 'Failed', count: count('Failure'), share: share(count('Failure')) },
    ];
  });

  constructor() {
    this.store.start();
  }
}
