import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  inject,
  input,
  untracked,
} from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatDialog } from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { RouterLink } from '@angular/router';
import type { DocumentSummary } from '../../../shared/api/models';
import { confirm } from '../../../shared/ui/confirm-dialog.component';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { DocumentsStore } from '../data-access/documents.store';
import { DocumentListComponent } from '../ui/document-list.component';
import { UploadPanelComponent } from '../ui/upload-panel.component';

/** One folder: its documents with live status, and (with Write access) uploading. The route's `:id` arrives as an input. */
@Component({
  selector: 'app-documents-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [DocumentsStore],
  imports: [
    RouterLink,
    MatButton,
    MatProgressBar,
    EmptyStateComponent,
    DocumentListComponent,
    UploadPanelComponent,
  ],
  styles: `
    .readonly {
      margin: 0 0 1rem;
      padding: 0.7rem 1rem;
      font-size: 0.875rem;
    }
    h2 {
      margin: 0;
      font-size: 1.125rem;
      font-weight: 700;
    }
    .card-head {
      display: flex;
      align-items: baseline;
      justify-content: space-between;
      gap: 1rem;
      padding: 1rem 1.25rem 0.8rem;
    }
    .stack {
      display: grid;
      /* minmax(0, ...): a plain column grows to the table's width and pushes the page sideways; this one lets the table scroll in its card. */
      grid-template-columns: minmax(0, 1fr);
      gap: 1rem;
    }
    .more {
      padding: 0.25rem 1rem 1rem;
    }
  `,
  template: `
    <section class="page">
      <a class="dm-back" routerLink="/folders"><span aria-hidden="true">←</span> All folders</a>

      @if (store.loading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading documents" />
      }

      @if (store.error(); as message) {
        <p class="dm-notice" role="alert">{{ message }}</p>
      }

      @if (store.folder(); as folder) {
        <header class="dm-head">
          <div>
            <p class="dm-caption">Folder</p>
            <h1>{{ folder.name }}</h1>
            @if (folder.description) {
              <p class="dm-sub">{{ folder.description }}</p>
            }
          </div>
          <div class="dm-stats" role="group" aria-label="Documents in this folder" data-count="4">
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
          @if (store.canWrite()) {
            <!-- Usability only: the API answers 403 to anybody without Write access to this folder. -->
            <section class="dm-card dm-pad" aria-label="Upload">
              <app-upload-panel
                [uploads]="store.uploads()"
                (filesSelected)="store.upload($event)"
                (cancelUpload)="store.cancelUpload($event)"
                (dismiss)="store.dismissUpload($event)"
              />
            </section>
          } @else {
            <p class="dm-card readonly dm-muted" style="--dm-delay: 0.1s">
              You can read this folder but not add to it.
            </p>
          }

          @if (store.actionError(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }

          @if (store.documents().length > 0) {
            <section class="dm-card" style="--dm-delay: 0.2s" aria-labelledby="documents-heading">
              <div class="card-head">
                <h2 id="documents-heading">Documents</h2>
                <span class="dm-caption">{{ store.documents().length }} shown</span>
              </div>
              <app-document-list
                [documents]="store.documents()"
                [canWrite]="store.canWrite()"
                [busyIds]="store.busyIds()"
                (reprocess)="store.reprocess($event)"
                (remove)="askToDelete($event)"
              />
              @if (store.hasMore()) {
                <p class="more">
                  <button
                    mat-stroked-button
                    type="button"
                    [disabled]="store.loadingMore()"
                    (click)="store.loadMore()"
                  >
                    Show more
                  </button>
                </p>
              }
            </section>
          } @else if (!store.loading()) {
            <app-empty-state
              title="No documents yet"
              [hint]="store.canWrite() ? 'Upload a PDF to get started.' : null"
            />
          }
        </div>
      }
    </section>
  `,
})
export class DocumentsPage {
  /** The folder id, from the route (`withComponentInputBinding`). */
  readonly id = input.required<string>();

  protected readonly store = inject(DocumentsStore);

  /** The documents on screen by state, and each one's share of them. "In progress" is waiting plus being processed. */
  protected readonly stats = computed(() => {
    const documents = this.store.documents();
    const count = (...states: DocumentSummary['status'][]) =>
      documents.filter((d) => states.includes(d.status)).length;
    const share = (n: number) =>
      documents.length === 0 ? 0 : Math.round((n / documents.length) * 100);
    const rows = [
      { label: 'Documents', count: documents.length },
      { label: 'Ready', count: count('Ready') },
      { label: 'In progress', count: count('Pending', 'Processing') },
      { label: 'Failed', count: count('Failed') },
    ];
    return rows.map((row, i) => ({
      ...row,
      share: i === 0 ? (documents.length === 0 ? 0 : 100) : share(row.count),
    }));
  });
  private readonly dialog = inject(MatDialog);

  constructor() {
    // Open again when the route's id changes. Untracked: only the id may restart it, not whatever `open` happens to read.
    effect(() => {
      const id = this.id();
      untracked(() => this.store.open(id));
    });
  }

  protected askToDelete(document: DocumentSummary): void {
    confirm(this.dialog, {
      title: 'Delete this document?',
      message: `“${document.fileName}” will be removed and the assistant will no longer answer from it.`,
      confirmLabel: 'Delete',
    }).subscribe((confirmed) => {
      if (confirmed) {
        this.store.remove(document);
      }
    });
  }
}
