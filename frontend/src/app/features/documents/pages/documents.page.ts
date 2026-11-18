import {
  ChangeDetectionStrategy,
  Component,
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
  template: `
    <section class="page">
      <p><a routerLink="/folders">← All folders</a></p>

      @if (store.loading()) {
        <mat-progress-bar mode="indeterminate" aria-label="Loading documents" />
      }

      @if (store.error(); as message) {
        <p class="error-text" role="alert">{{ message }}</p>
      }

      @if (store.folder(); as folder) {
        <div class="page-header">
          <h1>{{ folder.name }}</h1>
        </div>
        @if (folder.description) {
          <p class="muted">{{ folder.description }}</p>
        }

        @if (store.canWrite()) {
          <!-- Usability only: the API answers 403 to anybody without Write access to this folder. -->
          <app-upload-panel
            [uploads]="store.uploads()"
            (filesSelected)="store.upload($event)"
            (cancelUpload)="store.cancelUpload($event)"
            (dismiss)="store.dismissUpload($event)"
          />
        } @else {
          <p class="muted">You can read this folder but not add to it.</p>
        }

        @if (store.actionError(); as message) {
          <p class="error-text" role="alert">{{ message }}</p>
        }

        @if (store.documents().length > 0) {
          <h2>Documents</h2>
          <app-document-list
            [documents]="store.documents()"
            [canWrite]="store.canWrite()"
            [busyIds]="store.busyIds()"
            (reprocess)="store.reprocess($event)"
            (remove)="askToDelete($event)"
          />
          @if (store.hasMore()) {
            <p>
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
        } @else if (!store.loading()) {
          <app-empty-state
            title="No documents yet"
            [hint]="store.canWrite() ? 'Upload a PDF to get started.' : null"
          />
        }
      }
    </section>
  `,
})
export class DocumentsPage {
  /** The folder id, from the route (`withComponentInputBinding`). */
  readonly id = input.required<string>();

  protected readonly store = inject(DocumentsStore);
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
