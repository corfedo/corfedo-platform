import type {
  BrowserAiUsageData,
  BrowserAiUsageResponses,
  BrowserConversation,
  BrowserConversationData,
  BrowserConversationResponses,
  BrowserConversationsData,
  BrowserConversationsResponses,
  BrowserListCodeTreeData,
  BrowserReadFileData,
  BrowserSecurityAdvisoryData,
  BrowserSecurityFindingData,
} from '../../api/generated';
import { get, live, paged, type ExampleRoute } from '../example/client';
import { ago, matching } from './example';

/** A recorded conversation of the example workspace, and when it started relative to the page load. */
export type ExampleConversation = { minutesAgo: number; conversation: BrowserConversation };

/** The generated conversations, loaded when an example conversation is first read. */
const load = async () => (await import('./generated/conversations')).exampleConversations;

/** The example conversation's times moved so that it started `minutesAgo` before the page load. */
function shifted({ minutesAgo, conversation }: ExampleConversation): BrowserConversation {
  const delta = Date.parse(ago(minutesAgo)) - Date.parse(conversation.conversation.createdAt);
  const move = <T extends string | null | undefined>(value: T) => (value ? new Date(Date.parse(value) + delta).toISOString() : value) as T;
  return {
    ...conversation,
    conversation: {
      ...conversation.conversation,
      createdAt: move(conversation.conversation.createdAt),
      lastActivityAt: move(conversation.conversation.lastActivityAt),
    },
    messages: conversation.messages.map((message) => ({
      ...message,
      createdAt: move(message.createdAt),
      runs: message.runs.map((run) => ({ ...run, createdAt: move(run.createdAt), completedAt: move(run.completedAt) })),
    })),
  };
}

const conversations = async () =>
  (await load()).map(shifted).toSorted((a, b) => Date.parse(b.conversation.lastActivityAt) - Date.parse(a.conversation.lastActivityAt));

/**
 * The example workspace's conversations, read-only: the list newest first and each thread by page, as the Web API answers them. Their
 * sources are the demo's repositories and their advisories, so a source opens the live file or folder and an advisory or finding the
 * live one.
 */
export const conversationRoutes = (): ExampleRoute[] => [
  get<BrowserConversationsData, BrowserConversationsResponses>('/web-api/ai/conversations', async ({ query }) => {
    const source = query.text('source');
    const rows = matching(
      (await conversations()).map((x) => x.conversation),
      query.text('q'),
      (x) => x.title,
    ).filter((x) => !source || source === 'All' || x.source === source);
    const page = paged(rows, query);
    return { conversations: page.rows, nextCursor: page.nextCursor };
  }),
  get<BrowserConversationData, BrowserConversationResponses>('/web-api/ai/conversations/{conversationId}', async ({ path, query }) => {
    const found = (await conversations()).find((x) => x.conversation.conversationId === path.conversationId);
    if (!found) throw new Error('This conversation does not exist in the example workspace.');
    const before = query.number('before');
    const earlier = found.messages.filter((message) => before === undefined || Number(message.ordinal) < before);
    const messages = earlier.slice(-(query.number('limit') ?? 20));
    return { ...found, messages, earlierBeforeOrdinal: messages.length < earlier.length ? messages[0]!.ordinal : null };
  }),
  get<BrowserAiUsageData, BrowserAiUsageResponses>('/web-api/ai/usage', () => {
    const now = new Date(ago(0));
    return {
      monthStart: new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), 1)).toISOString(),
      resetsAt: new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() + 1, 1)).toISOString(),
      amount: '18.42',
      limit: '300',
      tenantLimitReached: false,
    };
  }),
  live<BrowserReadFileData>('/web-api/search/file'),
  live<BrowserListCodeTreeData>('/web-api/search/tree'),
  live<BrowserSecurityAdvisoryData>('/web-api/security/advisories/{advisoryId}'),
  live<BrowserSecurityFindingData>('/web-api/repositories/{repositoryId}/security/findings/{findingId}'),
];
