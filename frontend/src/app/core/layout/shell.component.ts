import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatMenu, MatMenuItem, MatMenuTrigger } from '@angular/material/menu';
import { MatToolbar } from '@angular/material/toolbar';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { HasRoleDirective } from '../../shared/directives/has-role.directive';
import { AuthSession } from '../auth/auth-session';

/**
 * The frame around every signed-in screen: the product name, the navigation for this user's role and the sign-out menu. The admin
 * links are hidden from other roles for tidiness only; the admin routes and the API refuse them anyway (ADR-013).
 */
@Component({
  selector: 'app-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterOutlet,
    RouterLink,
    RouterLinkActive,
    MatToolbar,
    MatButton,
    MatMenu,
    MatMenuItem,
    MatMenuTrigger,
    HasRoleDirective,
  ],
  styles: `
    mat-toolbar {
      flex-wrap: wrap;
      gap: 0.25rem;
      height: auto;
      min-height: 3.5rem;
    }
    .brand {
      font: var(--mat-sys-title-large);
      color: inherit;
      text-decoration: none;
      margin-right: 1rem;
    }
    nav {
      display: flex;
      flex-wrap: wrap;
      gap: 0.25rem;
    }
    .spacer {
      flex: 1 1 auto;
    }
    .active {
      background: var(--mat-sys-secondary-container);
    }
  `,
  template: `
    <header>
      <mat-toolbar>
        <a class="brand" routerLink="/">DocuMind</a>
        <nav aria-label="Main">
          <a mat-button routerLink="/chat" routerLinkActive="active">Chat</a>
          <a mat-button routerLink="/folders" routerLinkActive="active">Folders</a>
          <ng-container *appHasRole="'Admin'">
            <a mat-button routerLink="/admin/users" routerLinkActive="active">Users</a>
            <a mat-button routerLink="/admin/permissions" routerLinkActive="active">Permissions</a>
            <a mat-button routerLink="/admin/audit" routerLinkActive="active">Audit</a>
          </ng-container>
        </nav>
        <span class="spacer"></span>
        @if (session.user(); as user) {
          <button mat-button type="button" [matMenuTriggerFor]="account" aria-label="Account menu">
            {{ user.displayName }} ({{ user.role }})
          </button>
          <mat-menu #account="matMenu">
            <button mat-menu-item type="button" (click)="signOut()">Sign out</button>
          </mat-menu>
        }
      </mat-toolbar>
    </header>
    <main><router-outlet /></main>
  `,
})
export class ShellComponent {
  protected readonly session = inject(AuthSession);
  private readonly router = inject(Router);

  /**
   * The session is forgotten at once (`logout()` clears it before it calls the server), and so is the screen: the page must not stay up for
   * the length of a slow or hung sign-out request, still polling and still offering a question box. The login page shows the warning if the
   * server was not reached, when the answer (or the time limit) arrives. (The login page is a small lazy chunk: on a dead network the
   * navigation can wait for it. What keeps the session ended in the meantime is not this but the rule that a request that carried no token is
   * never refreshed for, see the auth interceptor.)
   */
  protected signOut(): void {
    this.session.logout().subscribe();
    void this.router.navigateByUrl('/login');
  }
}
