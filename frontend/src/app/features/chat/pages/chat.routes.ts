import { Routes } from '@angular/router';
import { ChatStore } from '../data-access/chat.store';
import { ChatPage } from './chat.page';

/**
 * `/chat` (a new chat) and `/chat/:id`. The store is provided on the parent route, so it outlives the page: when a new chat is created the
 * address changes, the page is created again, and the answer that is still streaming keeps going into the same store.
 */
export const CHAT_ROUTES: Routes = [
  {
    path: '',
    providers: [ChatStore],
    children: [
      { path: '', component: ChatPage, title: 'Chat · DocuMind' },
      { path: ':id', component: ChatPage, title: 'Chat · DocuMind' },
    ],
  },
];
