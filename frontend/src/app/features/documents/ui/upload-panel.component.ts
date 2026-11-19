import { ChangeDetectionStrategy, Component, input, output, signal } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatProgressBar } from '@angular/material/progress-bar';
import { IconComponent } from '../../../shared/ui/icon.component';

/** What the panel needs to know about an upload; the store's items have this shape. */
export interface UploadView {
  readonly id: number;
  readonly fileName: string;
  readonly state: 'queued' | 'uploading' | 'done' | 'failed' | 'cancelled';
  /** 0 to 1. */
  readonly progress: number;
  readonly error: string | null;
}

const STATE_TEXT = {
  queued: 'Waiting',
  uploading: 'Uploading',
  done: 'Uploaded',
  failed: 'Failed',
  cancelled: 'Cancelled',
} as const;

/** Pick or drop PDF files, and follow each upload. Presentational: it hands the files up and shows what it is given. */
@Component({
  selector: 'app-upload-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButton, MatProgressBar, IconComponent],
  styles: `
    .drop {
      display: grid;
      justify-items: center;
      gap: 0.35rem;
      padding: 1.5rem 1rem 1.4rem;
      border: 2px dashed var(--dm-border);
      border-radius: 1rem;
      background: var(--dm-surface);
      text-align: center;
      transition:
        background-color 0.25s ease,
        border-color 0.25s ease,
        transform 0.3s var(--dm-ease);
    }
    .drop.over {
      border-style: solid;
      border-color: var(--dm-ink);
      background: var(--dm-sunk);
      transform: scale(1.01);
    }
    .badge {
      display: grid;
      place-items: center;
      width: 3rem;
      height: 3rem;
      margin-bottom: 0.25rem;
      border: 1px solid var(--dm-edge);
      border-radius: 50%;
      background: var(--dm-raised);
      font-size: 1.2rem;
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
    }
    .drop.over .badge {
      animation: lift 0.7s var(--dm-ease) infinite alternate;
    }
    @keyframes lift {
      to {
        transform: translateY(-6px);
      }
    }
    .drop p {
      margin: 0 0 0.5rem;
      font-size: 0.875rem;
    }
    ul {
      list-style: none;
      margin: 0.85rem 0 0;
      padding: 0;
      display: grid;
      gap: 0.5rem;
    }
    li {
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      gap: 0.25rem 0.75rem;
      align-items: center;
      padding: 0.55rem 0.55rem 0.55rem 0.9rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.75rem;
      background: var(--dm-surface);
      animation: dm-row-in 0.35s var(--dm-ease) backwards;
    }
    .file {
      font-size: 0.875rem;
      font-weight: 600;
      overflow-wrap: anywhere;
    }
    mat-progress-bar {
      grid-column: 1 / -1;
      margin-bottom: 0.3rem;
    }
    li .error-text,
    li [role='alert'] {
      grid-column: 1 / -1;
      font-size: 0.8125rem;
    }
    input[type='file'] {
      display: none;
    }
  `,
  template: `
    <div
      class="drop"
      [class.over]="dragging()"
      (dragover)="onDragOver($event)"
      (dragleave)="dragging.set(false)"
      (drop)="onDrop($event)"
    >
      <span class="badge" aria-hidden="true"><app-icon name="upload" /></span>
      <p class="dm-muted">Drop PDF files here (up to 20 MB each), or</p>
      <button mat-flat-button type="button" [disabled]="disabled()" (click)="picker.click()">
        <app-icon name="upload" /> Choose PDF files
      </button>
      <input
        #picker
        type="file"
        accept="application/pdf,.pdf"
        multiple
        tabindex="-1"
        aria-hidden="true"
        (change)="onPick(picker)"
      />
    </div>

    @if (uploads().length > 0) {
      <ul aria-label="Uploads" aria-live="polite">
        @for (upload of uploads(); track upload.id) {
          <li>
            <span class="file">{{ upload.fileName }} · {{ stateText(upload) }}</span>
            <span>
              @if (upload.state === 'uploading' || upload.state === 'queued') {
                <button
                  mat-button
                  type="button"
                  [attr.aria-label]="'Cancel the upload of ' + upload.fileName"
                  (click)="cancelUpload.emit(upload.id)"
                >
                  Cancel
                </button>
              } @else {
                <button
                  mat-button
                  type="button"
                  [attr.aria-label]="'Dismiss ' + upload.fileName"
                  (click)="dismiss.emit(upload.id)"
                >
                  Dismiss
                </button>
              }
            </span>
            @if (upload.state === 'uploading') {
              <mat-progress-bar
                mode="determinate"
                [value]="upload.progress * 100"
                [attr.aria-label]="'Uploading ' + upload.fileName"
              />
            }
            @if (upload.error; as message) {
              <span class="error-text" role="alert">{{ message }}</span>
            }
          </li>
        }
      </ul>
    }
  `,
})
export class UploadPanelComponent {
  readonly uploads = input<readonly UploadView[]>([]);
  readonly disabled = input(false);

  readonly filesSelected = output<File[]>();
  readonly cancelUpload = output<number>();
  readonly dismiss = output<number>();

  protected readonly dragging = signal(false);

  protected stateText(upload: UploadView): string {
    return upload.state === 'uploading'
      ? `Uploading ${Math.round(upload.progress * 100)}%`
      : STATE_TEXT[upload.state];
  }

  protected onPick(input: HTMLInputElement): void {
    const files = Array.from(input.files ?? []);
    input.value = ''; // so choosing the same file again fires another change
    this.hand(files);
  }

  protected onDragOver(event: DragEvent): void {
    event.preventDefault(); // allow a drop
    this.dragging.set(!this.disabled());
  }

  protected onDrop(event: DragEvent): void {
    event.preventDefault();
    this.dragging.set(false);
    this.hand(Array.from(event.dataTransfer?.files ?? []));
  }

  private hand(files: File[]): void {
    if (files.length > 0 && !this.disabled()) {
      this.filesSelected.emit(files);
    }
  }
}
