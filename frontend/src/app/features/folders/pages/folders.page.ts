import { ChangeDetectionStrategy, Component, computed, inject, viewChild } from '@angular/core';
import { MatProgressBar } from '@angular/material/progress-bar';
import { HasRoleDirective } from '../../../shared/directives/has-role.directive';
import { EmptyStateComponent } from '../../../shared/ui/empty-state.component';
import { FoldersStore } from '../data-access/folders.store';
import { FolderCreateFormComponent, NewFolder } from '../ui/folder-create-form.component';
import { FolderListComponent } from '../ui/folder-list.component';

@Component({
  selector: 'app-folders-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [FoldersStore],
  imports: [
    MatProgressBar,
    HasRoleDirective,
    EmptyStateComponent,
    FolderListComponent,
    FolderCreateFormComponent,
  ],
  styles: `
    /* The list beside the form only when there is a form (an Admin): a Viewer's cards then use the whole width. */
    @media (min-width: 64rem) {
      .dm-layout:has(.create) {
        grid-template-columns: minmax(0, 1fr) 22rem;
      }
    }
    .list {
      position: relative;
      min-height: 4rem;
    }
    .list mat-progress-bar {
      position: absolute;
      inset: 0 0 auto;
    }
  `,
  template: `
    <section class="page">
      <header class="dm-head">
        <div>
          <p class="dm-caption">Library</p>
          <h1>Folders</h1>
          <p class="dm-sub">
            Every question is answered only from the folders you can read. Open one to see its
            documents.
          </p>
        </div>
        <div class="dm-stats" role="group" aria-label="Your folders">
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

      <div class="dm-layout">
        <div class="list">
          @if (store.loading()) {
            <mat-progress-bar mode="indeterminate" aria-label="Loading folders" />
          }
          @if (store.error(); as message) {
            <p class="dm-notice" role="alert">{{ message }}</p>
          }

          @if (store.folders().length > 0) {
            <app-folder-list [folders]="store.folders()" />
          } @else if (!store.loading() && store.error() === null) {
            <app-empty-state
              title="No folders yet"
              hint="You will see a folder here once an administrator gives you access to it."
            />
          }
        </div>

        <!-- Usability only: the API refuses everybody but an Admin (403). -->
        <section
          *appHasRole="'Admin'"
          class="dm-card dm-pad dm-fields create sticky"
          style="--dm-delay: 0.2s"
          aria-labelledby="new-folder"
        >
          <h2 id="new-folder">New folder</h2>
          <p class="dm-sub">
            A folder holds documents. Give people access to it on the Permissions page.
          </p>
          <app-folder-create-form
            [busy]="store.creating()"
            [error]="store.createError()"
            (created)="create($event)"
          />
        </section>
      </div>
    </section>
  `,
})
export class FoldersPage {
  protected readonly store = inject(FoldersStore);
  private readonly form = viewChild(FolderCreateFormComponent);

  /** How many folders there are, and how many of them the person may upload to (the bar is that share). */
  protected readonly stats = computed(() => {
    const folders = this.store.folders();
    const writable = folders.filter((folder) => folder.canWrite).length;
    const share = (count: number) =>
      folders.length === 0 ? 0 : Math.round((count / folders.length) * 100);
    return [
      { label: 'Folders', count: folders.length, share: folders.length === 0 ? 0 : 100 },
      { label: 'You can upload to', count: writable, share: share(writable) },
    ];
  });

  constructor() {
    this.store.load();
  }

  protected create(folder: NewFolder): void {
    this.store.create(folder.name, folder.description, () => this.form()?.reset());
  }
}
