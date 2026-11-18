import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { AuditLogItem } from '../../../shared/api/models';

/**
 * The audit log. Everything here is text from the server (actions, details, ids), shown with interpolation only. The server keeps the
 * question and answer text out of the log (ADR-012), so there is none to show; AI turns show their ids, counts, flags and timings.
 */
@Component({
  selector: 'app-audit-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe],
  styles: `
    .scroll {
      overflow-x: auto;
    }
    table {
      width: 100%;
      border-collapse: collapse;
      font: var(--mat-sys-body-small);
    }
    th,
    td {
      padding: 0.4rem 0.6rem;
      text-align: left;
      vertical-align: top;
      border-bottom: 1px solid var(--mat-sys-outline-variant);
    }
    td {
      overflow-wrap: anywhere;
    }
    .Failure {
      color: var(--mat-sys-error);
    }
    .Denied {
      color: var(--mat-sys-tertiary);
    }
  `,
  template: `
    <div class="scroll">
      <table>
        <caption class="visually-hidden">
          Audit log
        </caption>
        <thead>
          <tr>
            <th scope="col">When</th>
            <th scope="col">Who</th>
            <th scope="col">Action</th>
            <th scope="col">Result</th>
            <th scope="col">About</th>
            <th scope="col">AI turn</th>
          </tr>
        </thead>
        <tbody>
          @for (entry of items(); track entry.id) {
            <tr>
              <td>{{ entry.occurredAt | date: 'medium' }}</td>
              <td>
                @if (nameOf(entry.userId); as name) {
                  {{ name }}
                } @else if (entry.userId) {
                  <span class="muted">{{ entry.userId }}</span>
                } @else {
                  <span class="muted">not signed in</span>
                }
              </td>
              <td>{{ entry.action }}</td>
              <td [class]="entry.outcome">{{ entry.outcome }}</td>
              <td>
                @if (entry.resourceType) {
                  {{ entry.resourceType }} {{ entry.resourceId }}
                }
                @if (entry.details) {
                  <br /><span class="muted">{{ entry.details }}</span>
                }
              </td>
              <td>{{ aiSummary(entry) }}</td>
            </tr>
          }
        </tbody>
      </table>
    </div>
  `,
})
export class AuditTableComponent {
  readonly items = input.required<readonly AuditLogItem[]>();
  /** User id to display name, for the users the Admin list returned. */
  readonly names = input<ReadonlyMap<string, string>>(new Map());

  protected nameOf(id: string | null | undefined): string | null {
    return id ? (this.names().get(id) ?? null) : null;
  }

  /** "document_question · model · 120 in, 80 out · 940 ms · 3 sources · flags: x" for an AI turn, empty for anything else. */
  protected aiSummary(entry: AuditLogItem): string {
    const parts: string[] = [];
    if (entry.intent) {
      parts.push(entry.intent);
    }

    if (entry.model) {
      parts.push(entry.model);
    }

    if (entry.tokensIn !== null && entry.tokensIn !== undefined) {
      parts.push(`${entry.tokensIn} in, ${entry.tokensOut ?? 0} out`);
    }

    if (entry.latencyMs !== null && entry.latencyMs !== undefined) {
      parts.push(`${entry.latencyMs} ms`);
    }

    const sources = countSources(entry.sourcesJson);
    if (sources !== null) {
      parts.push(`${sources} ${sources === 1 ? 'source' : 'sources'}`);
    }

    if (entry.guardrailFlags) {
      parts.push(`flags: ${entry.guardrailFlags}`);
    }

    return parts.join(' · ');
  }
}

function countSources(json: string | null | undefined): number | null {
  if (!json) {
    return null;
  }

  try {
    const value: unknown = JSON.parse(json);
    return Array.isArray(value) ? value.length : null;
  } catch {
    return null; // not ours to interpret
  }
}
