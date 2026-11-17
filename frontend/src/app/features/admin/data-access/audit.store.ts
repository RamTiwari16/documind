import { Injectable, computed, inject, signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import { AdminUsersService as UsersApi } from '../../../core/api/generated/admin-users/admin-users.service';
import { AuditService as AuditApi } from '../../../core/api/generated/audit/audit.service';
import { messageOf } from '../../../core/http/api-error';
import type { AuditLogItem, ListAuditLogsParams, UserProfile } from '../../../shared/api/models';

export const AUDIT_PAGE_SIZE = 50;

export interface AuditFilters {
  /** A user id, or '' for everybody. */
  readonly userId: string;
  /** Matches actions that START with this text (`auth.` lists every sign-in event). */
  readonly action: string;
  /** A calendar day (`2026-11-17`), or ''. */
  readonly fromDay: string;
  readonly toDay: string;
}

export const NO_FILTERS: AuditFilters = { userId: '', action: '', fromDay: '', toDay: '' };

/** Admin: the audit log, filtered and paged. The rows carry ids, counts, flags and timings, never question or answer text (ADR-012). */
@Injectable()
export class AuditStore {
  private readonly auditApi = inject(AuditApi);
  private readonly usersApi = inject(UsersApi);

  readonly items = signal<readonly AuditLogItem[]>([]);
  readonly users = signal<readonly UserProfile[]>([]);
  readonly filters = signal<AuditFilters>(NO_FILTERS);
  readonly page = signal(1);
  readonly totalCount = signal(0);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  readonly pageCount = computed(() => Math.max(1, Math.ceil(this.totalCount() / AUDIT_PAGE_SIZE)));
  /** First visit: the users (for the filter and to name the rows) and the newest entries. */
  start(): void {
    this.usersApi.listUsers({ page: 1, pageSize: 200 }).subscribe({
      next: (users) => this.users.set(users.items),
      error: () => undefined, // the filter then has no names to offer; the log itself still loads
    });
    this.loadPage(1);
  }

  apply(filters: AuditFilters): void {
    this.filters.set(filters);
    this.loadPage(1);
  }

  goTo(page: number): void {
    this.loadPage(Math.min(Math.max(1, page), this.pageCount()));
  }

  /** Only the newest request may answer: applying filter F2 right after F1 must not end with F1's rows under F2's filter. */
  private request: Subscription | null = null;

  private loadPage(page: number): void {
    this.request?.unsubscribe();
    this.loading.set(true);
    this.error.set(null);
    this.request = this.auditApi.listAuditLogs(toParams(this.filters(), page)).subscribe({
      next: (result) => {
        this.items.set(result.items);
        this.page.set(result.page);
        this.totalCount.set(result.totalCount);
        this.loading.set(false);
      },
      error: (failure: unknown) => {
        this.error.set(messageOf(failure));
        this.loading.set(false);
      },
    });
  }
}

/** A calendar day to the instants that bound it, in the viewer's own time zone (the API takes ISO date-times). */
export function toParams(filters: AuditFilters, page: number): ListAuditLogsParams {
  const params: { -readonly [K in keyof ListAuditLogsParams]: ListAuditLogsParams[K] } = {
    page,
    pageSize: AUDIT_PAGE_SIZE,
  };
  if (filters.userId !== '') {
    params.userId = filters.userId;
  }

  if (filters.action.trim() !== '') {
    params.action = filters.action.trim();
  }

  const from = startOfDay(filters.fromDay);
  if (from !== null) {
    params.from = from.toISOString();
  }

  const to = startOfDay(filters.toDay);
  if (to !== null) {
    to.setDate(to.getDate() + 1); // the whole of the last day
    params.to = new Date(to.getTime() - 1).toISOString();
  }

  return params;
}

function startOfDay(day: string): Date | null {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(day);
  if (match === null) {
    return null;
  }

  const date = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]));
  return Number.isNaN(date.getTime()) ? null : date;
}
