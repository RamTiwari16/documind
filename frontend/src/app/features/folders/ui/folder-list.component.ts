import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { FolderSummary } from '../../../shared/api/models';
import { IconComponent } from '../../../shared/ui/icon.component';

/**
 * The folders as a grid of cards. Names and descriptions are interpolated as text: Angular escapes them. Each card has one link, the folder's
 * name, stretched over the whole card (so the card is one big target, and a screen reader finds one link, not three).
 */
@Component({
  selector: 'app-folder-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, IconComponent],
  styles: `
    ul {
      list-style: none;
      margin: 0;
      padding: 0;
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(min(100%, 17rem), 1fr));
      gap: 0.875rem;
    }
    li {
      position: relative;
      display: grid;
      grid-template-columns: auto minmax(0, 1fr) auto;
      gap: 0.85rem;
      align-items: start;
      padding: 1rem 1.05rem 1.05rem;
      border: 1px solid var(--dm-edge);
      border-radius: 1rem;
      background: var(--dm-raised);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 6px 14px -8px rgb(0 0 0 / 0.3);
      /* One after the other: --i is the card's place, capped so a long list does not take seconds. */
      animation: dm-page-in 0.5s var(--dm-ease) backwards;
      animation-delay: calc(var(--i, 0) * 60ms + 80ms);
      transition:
        transform 0.3s var(--dm-ease),
        box-shadow 0.3s var(--dm-ease),
        border-color 0.2s ease;
    }
    li:hover,
    li:focus-within {
      transform: translateY(-3px);
      border-color: var(--dm-border);
      box-shadow:
        0 1px 2px rgb(0 0 0 / 0.07),
        0 16px 30px -14px rgb(0 0 0 / 0.42);
    }
    .icon {
      display: grid;
      place-items: center;
      width: 2.5rem;
      height: 2.5rem;
      border: 1px solid var(--dm-edge);
      border-radius: 0.75rem;
      background: var(--dm-sunk);
      font-size: 1.15rem;
      transition: transform 0.3s var(--dm-ease);
    }
    li:hover .icon {
      transform: rotate(-6deg) scale(1.08);
    }
    .body {
      min-width: 0;
    }
    a {
      /* The stretched link: its box is the whole card. */
      color: var(--dm-ink);
      font-size: 1rem;
      font-weight: 700;
      text-decoration: none;
      overflow-wrap: anywhere;
    }
    a::after {
      content: '';
      position: absolute;
      inset: 0;
      border-radius: inherit;
    }
    a:focus-visible {
      outline: none;
    }
    li:has(a:focus-visible) {
      outline: 2px solid var(--dm-ink);
      outline-offset: 2px;
    }
    .badge {
      display: flex;
      margin-top: 0.45rem;
    }
    p {
      margin: 0.55rem 0 0;
      font-size: 0.8125rem;
      line-height: 1.5;
      overflow-wrap: anywhere;
    }
    .go {
      align-self: center;
      color: var(--dm-muted);
      opacity: 0;
      transform: translateX(-6px);
      transition:
        opacity 0.25s ease,
        transform 0.3s var(--dm-ease);
    }
    li:hover .go,
    li:focus-within .go {
      opacity: 1;
      transform: none;
    }
    @media (hover: none) {
      .go {
        opacity: 1;
        transform: none;
      }
    }
  `,
  template: `
    <ul aria-label="Folders">
      @for (folder of folders(); track folder.id; let i = $index) {
        <li [style.--i]="i < 10 ? i : 10">
          <span class="icon" aria-hidden="true">
            <app-icon name="folder" />
          </span>
          <div class="body">
            <a [routerLink]="['/folders', folder.id]">{{ folder.name }}</a>
            <span class="badge">
              <span class="dm-chip dot" [attr.data-tone]="folder.canWrite ? 'ok' : null">{{
                folder.canWrite ? 'You can upload' : 'Read only'
              }}</span>
            </span>
            @if (folder.description) {
              <p class="dm-muted">{{ folder.description }}</p>
            }
          </div>
          <span class="go" aria-hidden="true"><app-icon name="arrow-forward" /></span>
        </li>
      }
    </ul>
  `,
})
export class FolderListComponent {
  readonly folders = input.required<readonly FolderSummary[]>();
}
