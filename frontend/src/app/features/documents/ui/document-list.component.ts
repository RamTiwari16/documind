import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MatButton } from '@angular/material/button';
import type { DocumentStatus, DocumentSummary } from '../../../shared/api/models';
import { FileSizePipe } from '../../../shared/pipes/file-size.pipe';
import { IconComponent } from '../../../shared/ui/icon.component';

const STATUS_TEXT: Readonly<Record<DocumentStatus, string>> = {
  Pending: 'Waiting to be processed',
  Processing: 'Processing',
  Ready: 'Ready',
  Failed: 'Failed',
};

/** The chip's colour, and whether its dot pulses (something is still happening to the document). */
const STATUS_LOOK: Readonly<Record<DocumentStatus, { tone: string; live: boolean }>> = {
  Pending: { tone: 'warn', live: true },
  Processing: { tone: 'info', live: true },
  Ready: { tone: 'ok', live: false },
  Failed: { tone: 'bad', live: false },
};

/**
 * The documents of a folder. File names and error codes are interpolated as text, so a name such as `<img onerror=…>.pdf` is shown, not
 * run. The action buttons are offered only when `canWrite` is set; the server re-checks (403) whatever this screen shows.
 * The look is the console's shared one (`styles/_console-pages.scss`).
 */
@Component({
  selector: 'app-document-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FileSizePipe, MatButton, IconComponent],
  styles: `
    :host {
      --dm-table-min: 46rem;
    }
    .icon {
      flex: none;
      display: grid;
      place-items: center;
      width: 2.1rem;
      height: 2.1rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.6rem;
      background: var(--dm-sunk);
      color: var(--dm-ink);
      transition: transform 0.3s var(--dm-ease);
    }
    tr:hover .icon {
      transform: rotate(-6deg) scale(1.08);
    }
    .name .file {
      min-width: 0;
      overflow-wrap: anywhere;
    }
    .nowrap {
      white-space: nowrap;
    }
    td.dm-muted {
      font-size: 0.8125rem;
    }
    .code {
      display: block;
      margin-top: 0.3rem;
      font-family: var(--dm-mono);
      font-size: 0.75rem;
    }
    .flag {
      display: inline-block;
      margin-top: 0.35rem;
      padding: 0.15rem 0.6rem;
      border: 1px solid currentColor;
      border-radius: 0.5rem;
      background: color-mix(in srgb, var(--dm-warn) 10%, transparent);
      color: var(--dm-warn);
      font-size: 0.75rem;
      font-weight: 600;
      line-height: 1.4;
    }
    .actions {
      white-space: nowrap;
      text-align: right;
    }
  `,
  template: `
    <div class="dm-table-scroll">
      <table class="dm-table">
        <caption class="visually-hidden">
          Documents in this folder
        </caption>
        <thead>
          <tr>
            <th scope="col">Name</th>
            <th scope="col">Size</th>
            <th scope="col">Status</th>
            <th scope="col">Sections</th>
            <th scope="col">Updated</th>
            @if (canWrite()) {
              <th scope="col"><span class="visually-hidden">Actions</span></th>
            }
          </tr>
        </thead>
        <tbody>
          @for (document of documents(); track document.id; let i = $index) {
            <tr [style.--i]="i < 12 ? i : 12">
              <td class="name">
                <div class="dm-who">
                  <span class="icon" aria-hidden="true"><app-icon name="description" /></span>
                  <span class="file">
                    {{ document.fileName }}
                    @if (document.injectionFlagged) {
                      <br /><span class="flag"
                        >Flagged for review: it may contain instructions aimed at the
                        assistant</span
                      >
                    }
                  </span>
                </div>
              </td>
              <td class="nowrap dm-mono">{{ document.sizeBytes | appFileSize }}</td>
              <td class="status">
                <span
                  class="dm-chip dot"
                  [class.live]="look(document.status).live"
                  [attr.data-tone]="look(document.status).tone"
                  [attr.data-status]="document.status"
                  >{{ statusText(document.status) }}</span
                >
                @if (document.status === 'Failed' && document.errorCode) {
                  <span class="code dm-muted">{{ document.errorCode }}</span>
                }
              </td>
              <td class="dm-mono">{{ document.status === 'Ready' ? document.chunkCount : '-' }}</td>
              <td class="nowrap dm-muted">{{ document.updatedAt | date: 'medium' }}</td>
              @if (canWrite()) {
                <td class="actions">
                  @if (document.status === 'Failed' || document.status === 'Ready') {
                    <button
                      mat-button
                      type="button"
                      [disabled]="busyIds().has(document.id)"
                      [attr.aria-label]="'Process ' + document.fileName + ' again'"
                      (click)="reprocess.emit(document)"
                    >
                      <app-icon name="refresh" /> Reprocess
                    </button>
                  }
                  <button
                    mat-button
                    type="button"
                    [disabled]="busyIds().has(document.id)"
                    [attr.aria-label]="'Delete ' + document.fileName"
                    (click)="remove.emit(document)"
                  >
                    <app-icon name="delete" /> Delete
                  </button>
                </td>
              }
            </tr>
          }
        </tbody>
      </table>
    </div>
  `,
})
export class DocumentListComponent {
  readonly documents = input.required<readonly DocumentSummary[]>();
  readonly canWrite = input(false);
  readonly busyIds = input<ReadonlySet<string>>(new Set());

  readonly reprocess = output<DocumentSummary>();
  readonly remove = output<DocumentSummary>();

  protected statusText(status: DocumentStatus): string {
    return STATUS_TEXT[status];
  }

  protected look(status: DocumentStatus): { tone: string; live: boolean } {
    return STATUS_LOOK[status];
  }
}
