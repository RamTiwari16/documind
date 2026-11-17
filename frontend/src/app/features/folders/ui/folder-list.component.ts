import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { FolderSummary } from '../../../shared/api/models';

/** The folders as a list of links. Names and descriptions are interpolated as text: Angular escapes them. */
@Component({
  selector: 'app-folder-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink],
  styles: `
    ul {
      list-style: none;
      margin: 0;
      padding: 0;
      display: grid;
      gap: 0.5rem;
    }
    li {
      border: 1px solid var(--mat-sys-outline-variant);
      border-radius: 0.75rem;
      padding: 0.75rem 1rem;
    }
    a {
      font: var(--mat-sys-title-medium);
    }
    p {
      margin: 0.25rem 0 0;
    }
    .badge {
      margin-left: 0.5rem;
      padding: 0.1rem 0.5rem;
      border-radius: 1rem;
      background: var(--mat-sys-secondary-container);
      color: var(--mat-sys-on-secondary-container);
      font: var(--mat-sys-label-small);
    }
  `,
  template: `
    <ul aria-label="Folders">
      @for (folder of folders(); track folder.id) {
        <li>
          <a [routerLink]="['/folders', folder.id]">{{ folder.name }}</a>
          <span class="badge">{{ folder.canWrite ? 'You can upload' : 'Read only' }}</span>
          @if (folder.description) {
            <p class="muted">{{ folder.description }}</p>
          }
        </li>
      }
    </ul>
  `,
})
export class FolderListComponent {
  readonly folders = input.required<readonly FolderSummary[]>();
}
