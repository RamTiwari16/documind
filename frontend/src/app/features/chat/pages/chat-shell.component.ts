import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { provideMarkdown } from 'ngx-markdown';
import { AnswerRenderer } from '../../../shared/markdown/answer-renderer';
import { ChatLayout } from '../data-access/chat-layout';
import { ChatStore } from '../data-access/chat.store';

/**
 * The frame of the whole chat area (`/chat` and `/chat/:id`), and the owner of its state.
 *
 * The store lives here and not in the routes' `providers`: a route-level provider is kept for the life of the app (Angular does not clean up
 * route injectors unless asked to), so one user's conversation would still be in memory for the next person to sign in on the same tab,
 * and a streaming answer would keep running after the user left. A component's providers end with the component: leaving `/chat` (to another
 * page, or to the login page when the session ends) destroys the store, which aborts the stream and drops every message.
 *
 * It still outlives the *page*: `/chat` and `/chat/:id` are two routes of one parent, so when a new chat gets its address only the child
 * changes and the answer that is streaming keeps arriving. The markdown parser is provided here too, so its code is only downloaded with the chat.
 */
@Component({
  selector: 'app-chat-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterOutlet],
  providers: [ChatStore, ChatLayout, AnswerRenderer, provideMarkdown()],
  template: '<router-outlet />',
})
export class ChatShell {}
