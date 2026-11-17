import { Routes } from '@angular/router';
import { ChatPage } from './chat.page';
import { ChatShell } from './chat-shell.component';

/** `/chat` (a new chat) and `/chat/:id`, both under one `ChatShell` that owns the chat state (see there for why it is not a route provider). */
export const CHAT_ROUTES: Routes = [
  {
    path: '',
    component: ChatShell,
    children: [
      { path: '', component: ChatPage, title: 'Chat · DocuMind' },
      { path: ':id', component: ChatPage, title: 'Chat · DocuMind' },
    ],
  },
];
