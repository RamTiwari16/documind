import { Routes } from '@angular/router';
import { authGuard, guestGuard, roleGuard } from './core/auth/guards';

// Feature routes are lazy-loaded. The admin area also uses canMatch, so a Viewer never downloads its code (spec 4.4). The guards are
// usability only: the server answers 401/403 whatever the browser does (ADR-013).
export const routes: Routes = [
  {
    path: 'login',
    canMatch: [guestGuard],
    title: 'Sign in · DocuMind',
    loadComponent: () => import('./features/auth/pages/login.page').then((m) => m.LoginPage),
  },
  {
    path: '',
    canMatch: [authGuard],
    loadComponent: () => import('./core/layout/shell.component').then((m) => m.ShellComponent),
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'chat' },
      {
        path: 'chat',
        loadChildren: () => import('./features/chat/pages/chat.routes').then((m) => m.CHAT_ROUTES),
      },
      {
        path: 'folders',
        title: 'Folders · DocuMind',
        loadComponent: () =>
          import('./features/folders/pages/folders.page').then((m) => m.FoldersPage),
      },
      {
        path: 'folders/:id',
        title: 'Documents · DocuMind',
        loadComponent: () =>
          import('./features/documents/pages/documents.page').then((m) => m.DocumentsPage),
      },
      {
        path: 'settings',
        title: 'Settings · DocuMind',
        loadComponent: () =>
          import('./features/settings/pages/settings.page').then((m) => m.SettingsPage),
      },
      {
        path: 'admin',
        canMatch: [roleGuard('Admin')],
        loadChildren: () =>
          import('./features/admin/pages/admin.routes').then((m) => m.ADMIN_ROUTES),
      },
      {
        path: 'forbidden',
        title: 'Not allowed · DocuMind',
        loadComponent: () => import('./core/layout/forbidden.page').then((m) => m.ForbiddenPage),
      },
      {
        path: '**',
        title: 'Not found · DocuMind',
        loadComponent: () => import('./core/layout/not-found.page').then((m) => m.NotFoundPage),
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
