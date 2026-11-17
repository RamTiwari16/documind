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

/**
 * The documents of a folder. File names and error codes are interpolated as text, so a name such as `<img onerror=…>.pdf` is shown, not
 * run. The action buttons are offered only when `canWrite` is set; the server re-checks (403) whatever this screen shows.
 */
@Component({
  selector: 'app-document-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FileSizePipe, MatButton, IconComponent],
  styles: `
    .scroll {
      overflow-x: auto;
    }
    table {
      width: 100%;
      border-collapse: collapse;
    }
    th,
    td {
      padding: 0.5rem 0.75rem;
      text-align: left;
      border-bottom: 1px solid var(--mat-sys-outline-variant);
      vertical-align: top;
    }
    th {
      font: var(--mat-sys-label-large);
    }
    .name {
      overflow-wrap: anywhere;
    }
    .status {
      white-space: nowrap;
    }
    .Ready {
      color: var(--mat-sys-primary);
    }
    .Failed {
      color: var(--mat-sys-error);
    }
    .flag {
      display: inline-block;
      margin-top: 0.25rem;
      padding: 0.1rem 0.5rem;
      border-radius: 1rem;
      background: var(--mat-sys-error-container);
      color: var(--mat-sys-on-error-container);
      font: var(--mat-sys-label-small);
    }
    .actions {
      white-space: nowrap;
    }
  `,
  template: `
    <div class="scroll">
      <table>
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
          @for (document of documents(); track document.id) {
            <tr>
              <td class="name">
                {{ document.fileName }}
                @if (document.injectionFlagged) {
                  <br /><span class="flag"
                    >Flagged for review: it may contain instructions aimed at the assistant</span
                  >
                }
              </td>
              <td>{{ document.sizeBytes | appFileSize }}</td>
              <td class="status">
                <span [class]="document.status">{{ statusText(document.status) }}</span>
                @if (document.status === 'Failed' && document.errorCode) {
                  <br /><span class="muted">{{ document.errorCode }}</span>
                }
              </td>
              <td>{{ document.status === 'Ready' ? document.chunkCount : '-' }}</td>
              <td>{{ document.updatedAt | date: 'medium' }}</td>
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
}
