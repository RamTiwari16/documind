import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** "Nothing here yet", with an optional hint and an action (projected content). A dashed card with the product's ring mark. */
@Component({
  selector: 'app-empty-state',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    :host {
      display: grid;
      justify-items: center;
      padding: 2.25rem 1rem 2.5rem;
      margin: 0.75rem;
      border: 2px dashed var(--dm-edge);
      border-radius: 1rem;
      text-align: center;
      animation: dm-page-in 0.5s var(--dm-ease) backwards;
    }
    .mark {
      display: grid;
      place-items: center;
      width: 3rem;
      height: 3rem;
      margin-bottom: 0.75rem;
      border: 1px solid var(--dm-edge);
      border-radius: 50%;
      background: var(--dm-raised);
    }
    .mark svg {
      width: 1.6rem;
      height: 1.6rem;
    }
    h2 {
      margin: 0 0 0.25rem;
      font-size: 1.125rem;
      font-weight: 700;
    }
    p {
      max-width: 28rem;
      margin: 0 0 1rem;
      font-size: 0.875rem;
      line-height: 1.5;
    }
  `,
  template: `
    <span class="mark" aria-hidden="true">
      <svg viewBox="0 0 24 24" focusable="false">
        <circle cx="12" cy="12" r="8.5" fill="none" stroke="currentColor" stroke-width="2.4" />
        <circle cx="18.2" cy="6" r="2.4" fill="currentColor" />
      </svg>
    </span>
    <h2>{{ title() }}</h2>
    @if (hint(); as text) {
      <p class="muted">{{ text }}</p>
    }
    <ng-content />
  `,
})
export class EmptyStateComponent {
  readonly title = input.required<string>();
  readonly hint = input<string | null>(null);
}
