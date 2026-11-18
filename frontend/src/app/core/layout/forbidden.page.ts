import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';

/** Where the role guard sends a signed-in user who tried a page their role does not include. (The server would refuse the data anyway.) */
@Component({
  selector: 'app-forbidden-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink],
  template: `
    <section class="page">
      <h1>You do not have access to that page</h1>
      <p class="muted">
        Your role does not include it. If you think it should, ask an administrator.
      </p>
      <a routerLink="/">Back to the start</a>
    </section>
  `,
})
export class ForbiddenPage {}
