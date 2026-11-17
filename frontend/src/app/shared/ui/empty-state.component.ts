import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** "Nothing here yet", with an optional hint and an action (projected content). */
@Component({
  selector: 'app-empty-state',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    :host {
      display: block;
      padding: 2rem 1rem;
      text-align: center;
    }
    h2 {
      margin: 0 0 0.25rem;
    }
    p {
      margin: 0 0 1rem;
    }
  `,
  template: `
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
