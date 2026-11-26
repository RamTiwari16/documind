import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { AuditLogItem, AuditOutcome } from '../../../shared/api/models';
import { initials } from '../../../shared/ui/initials';
import { ToolCallsResult, parseToolCalls } from './tool-calls';

/** The outcome's chip colour: green for success, red for a failure, amber for a refusal. */
const TONE: Readonly<Record<AuditOutcome, string>> = {
  Success: 'ok',
  Failure: 'bad',
  Denied: 'warn',
};

/**
 * The audit log. Everything here is text from the server (actions, details, ids), shown with interpolation only. The server keeps the
 * question and answer text out of the log (ADR-012), so there is none to show; AI turns show their ids, counts, flags and timings.
 * The look is the console's shared one (`styles/_console-pages.scss`).
 */
@Component({
  selector: 'app-audit-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe],
  styles: `
    :host {
      --dm-table-min: 60rem;
    }
    td {
      vertical-align: top;
      font-size: 0.8125rem;
    }
    .when {
      white-space: nowrap;
      color: var(--dm-muted);
    }
    .action {
      font-family: var(--dm-mono);
      font-size: 0.78rem;
      font-weight: 600;
      overflow-wrap: anywhere;
    }
    .dm-avatar {
      width: 1.7rem;
      height: 1.7rem;
      font-size: 0.68rem;
    }
    .dm-who {
      gap: 0.55rem;
      font-weight: 600;
    }
    .about {
      color: var(--dm-muted);
    }
    .about .details {
      display: block;
      margin-top: 0.15rem;
    }
    .tool-calls {
      display: flex;
      flex-direction: column;
      gap: 0.15rem;
      margin: 0.3rem 0 0;
      padding: 0;
      list-style: none;
      font-family: var(--dm-mono);
      font-size: 0.75rem;
    }
    .tool-calls-more,
    .tool-calls-unreadable {
      display: block;
      margin-top: 0.15rem;
      font-size: 0.75rem;
    }
    .ai {
      font-family: var(--dm-mono);
      font-size: 0.75rem;
      color: var(--dm-muted);
    }
  `,
  template: `
    <div class="dm-table-scroll">
      <table class="dm-table">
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
          @for (entry of items(); track entry.id; let i = $index) {
            <tr [style.--i]="i < 12 ? i : 12">
              <td class="when">{{ entry.occurredAt | date: 'medium' }}</td>
              <td>
                @if (nameOf(entry.userId); as name) {
                  <div class="dm-who">
                    <span
                      class="dm-avatar"
                      aria-hidden="true"
                      [attr.data-initials]="initialsOf(name)"
                    ></span>
                    <span>{{ name }}</span>
                  </div>
                } @else if (entry.userId) {
                  <span class="muted">{{ entry.userId }}</span>
                } @else {
                  <span class="muted">not signed in</span>
                }
              </td>
              <td class="action">{{ entry.action }}</td>
              <td>
                <span class="dm-chip dot" [attr.data-tone]="toneOf(entry.outcome)">{{
                  entry.outcome
                }}</span>
              </td>
              <td class="about">
                @if (entry.resourceType) {
                  {{ entry.resourceType }} {{ entry.resourceId }}
                }
                @if (entry.details) {
                  <span class="details">{{ entry.details }}</span>
                }
                @if (toolCalls(entry); as tools) {
                  @if (tools.kind === 'calls') {
                    <ul class="tool-calls" aria-label="Tool calls">
                      @for (call of tools.calls; track $index) {
                        <li>
                          {{ call.tool }} · {{ call.outcome }}
                          @if (call.ms !== null) {
                            · {{ call.ms }} ms
                          }
                        </li>
                      }
                    </ul>
                    @if (tools.more > 0) {
                      <span class="tool-calls-more muted">+{{ tools.more }} more</span>
                    }
                  } @else {
                    <span class="tool-calls-unreadable muted">Tool calls: unreadable</span>
                  }
                }
              </td>
              <td class="ai">{{ aiSummary(entry) }}</td>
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

  protected readonly initialsOf = initials;
  protected readonly toneOf = (outcome: AuditOutcome) => TONE[outcome];

  protected toolCalls(entry: AuditLogItem): ToolCallsResult | null {
    return parseToolCalls(entry.toolCallsJson);
  }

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
