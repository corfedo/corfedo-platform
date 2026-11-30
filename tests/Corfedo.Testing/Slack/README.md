# Slack fake

`SlackFake` is a loopback Slack for tests: one HTTPS Kestrel host with a self-signed certificate that serves the Web API
methods Corfedo calls, the external upload URL and Socket Mode. `SlackIngressDriver` sends signed HTTP requests to a
request URL, and `SlackPayloads` builds inbound events and interactions.

The code depends only on ASP.NET Core and the base class library, not on Corfedo product code or a Slack client library,
so it can move to its own repository unchanged. Wire shapes follow Slack's documentation, not a client library's models,
so a client tested against the fake is tested against Slack's format.

## Use

- `SlackFake.StartAsync()` binds port 0. `CreateHttpHandler()` trusts the fake's certificate and sends requests for
  `https://slack.com/` to the fake, so clients keep Slack's URLs. `CertificateValidation` serves `ClientWebSocket`.
- Register `SlackBotToken`s, app-level tokens, OAuth clients, install grants and sign-in grants. Calls are checked against them:
  `not_authed`, `invalid_auth`, `token_revoked` (after `RevokeToken`) and `not_allowed_token_type` (an app-level token
  for a bot method or the reverse).
- `Calls`/`CallsTo(method)` return every call as received, before processing, with the time it arrived (`ReceivedAt`);
  state is in `Messages`, `Ephemerals`, `Streams`, `FindSession`, `SuggestedPrompts`, `Files` and `SocketMode`.
  `WaitUntilAsync` waits for a condition after each change.
- `Inject(method, fault, times)`: `RateLimited` (HTTP 429 with `Retry-After`), `Error(code)`, `Delay`, and
  `DropResponse`, which processes the call and aborts the connection. The upload URL is faulted as `SlackFake.UploadMethod`.

## Methods and payloads

| Surface | Documentation | The fake's behaviour and limits |
| --- | --- | --- |
| Arguments | [Web API basics](https://docs.slack.dev/apis/web-api#basics) | Query string, form or JSON body; form arrays are JSON strings |
| Rate limits | [Rate limits](https://docs.slack.dev/apis/web-api/rate-limits#headers) | Only injected; no per-method tiers |
| `oauth.v2.access` | [reference](https://docs.slack.dev/reference/methods/oauth.v2.access) | Basic or argument client credentials, single-use code, `redirect_uri` and `code_verifier` checks; registers the bot token |
| `openid.connect.token` | [reference](https://docs.slack.dev/reference/methods/openid.connect.token), [ID token](https://docs.slack.dev/authentication/sign-in-with-slack#response) | Basic or argument client credentials, single-use code, `redirect_uri` and `code_verifier` checks; an RS256 ID token with the `https://slack.com/` user and team claims, signed with a key of the fake |
| `auth.test` | [reference](https://docs.slack.dev/reference/methods/auth.test) | The bot token response |
| `apps.connections.open` | [reference](https://docs.slack.dev/reference/methods/apps.connections.open) | App-level token in the header only; a single-use `wss://` ticket URL |
| `users.info` | [reference](https://docs.slack.dev/reference/methods/users.info) | Users added with `AddUser`; `user_not_found` otherwise; `name`, `real_name` and the profile's `display_name` (empty when not set) |
| `conversations.list` | [reference](https://docs.slack.dev/reference/methods/conversations.list) | Channels added with `AddChannel`, paged by `limit` and `cursor`; archived ones excluded with `exclude_archived`, private ones listed when asked for and the app is in them; `missing_scope` after `WithholdScope(token, "channels:read")` |
| `chat.postMessage` | [reference](https://docs.slack.dev/reference/methods/chat.postmessage) | `text`, `markdown_text` or `blocks` required; a user ID as the channel posts in the app's direct message (`DirectMessageOf`: `U0ADA` → `D0ADA`); at most 50 blocks, 12,000 characters across `markdown` blocks ([markdown block](https://docs.slack.dev/reference/block-kit/blocks/markdown-block)) |
| `chat.update` | [reference](https://docs.slack.dev/reference/methods/chat.update) | Messages of `chat.postMessage` and stopped streams by the same app (an open stream: `streaming_state_conflict`; a stopped one joins `Messages`); replaces `text`, `markdown_text` and `blocks`; counts updates |
| Actions blocks | [actions block](https://docs.slack.dev/reference/block-kit/blocks/actions-block) | In `chat.postMessage`, `chat.update` and `chat.postEphemeral`: 1–25 buttons with plain text, an `action_id` and an absolute `url` when given |
| Plan blocks | [plan block](https://docs.slack.dev/reference/block-kit/blocks/plan-block) | In `chat.postMessage` and `chat.update`: a title and 1–50 tasks with unique `task_id`, a title, status `pending`, `in_progress`, `complete` or `error` and rich text `details` when given; at most 12,000 characters across `markdown` blocks and task details (`msg_blocks_too_long`) |
| Citation elements | [citation element](https://docs.slack.dev/reference/block-kit/block-elements/citation-element) | In `rich_text` blocks of messages and `chat.stopStream`: `url`, `text`, a numeric `index` and `details` with `citation_type` `file`, `external`, `web`, `message` or `memory` |
| `chat.postEphemeral` | [reference](https://docs.slack.dev/reference/methods/chat.postephemeral) | `channel`, `user` and `text` or `blocks` required; recorded in `Ephemerals`; no channel membership check |
| `chat.startStream` | [reference](https://docs.slack.dev/reference/methods/chat.startstream) | `thread_ts` required; channels other than DMs (`D…`) require the recipient; `task_display_mode` `timeline` (default) or `plan`, recorded; no 10-minute timeout |
| `chat.appendStream` | [reference](https://docs.slack.dev/reference/methods/chat.appendstream) | One mode per stream (`markdown_text` or `chunks`), 12,000 characters in total, owning app only, `stopped_by_user` after `StopStreamByUser`; a `plan_update` chunk needs a title |
| `chat.stopStream` | [reference](https://docs.slack.dev/reference/methods/chat.stopstream) | Sets the thread's session to `session_status` (default `active`); `blocks` checked as in messages and recorded in `StopBlocks` |
| `agents.sessions.setStatus` | [reference](https://docs.slack.dev/reference/methods/agents.sessions.setstatus) | Creates the session; title and initiator only on creation; thread sessions only |
| `assistant.threads.setSuggestedPrompts` | [reference](https://docs.slack.dev/reference/methods/assistant.threads.setsuggestedprompts) | 1–4 prompts with title and message; records `thread_ts`, which agent apps must omit |
| `files.getUploadURLExternal` | [reference](https://docs.slack.dev/reference/methods/files.getuploadurlexternal) | Reads `alt_txt` as the reference names it |
| Upload URL | [same page](https://docs.slack.dev/reference/methods/files.getuploadurlexternal#usage-info) | Raw bytes or multipart; `200 text/plain` |
| `files.completeUploadExternal` | [reference](https://docs.slack.dev/reference/methods/files.completeuploadexternal) | Each uploaded file completes once, into `channel_id` and `thread_ts` |
| Socket Mode | [Using Socket Mode](https://docs.slack.dev/apis/events-api/using-socket-mode) | `hello`, envelopes, acknowledgements with optional payload, `disconnect`, redelivery, 10 connections per app |
| Request signing | [Verifying requests](https://docs.slack.dev/authentication/verifying-requests-from-slack) | `v0:{timestamp}:{body}` HMAC-SHA256; skew, corruption, another secret, replaced `api_app_id` |
| Event retries | [Events API](https://docs.slack.dev/apis/events-api#retries) | Three retries with `X-Slack-Retry-Num` and `X-Slack-Retry-Reason`; `x-slack-no-retry: 1` stops them |
| Event callback | [Events API](https://docs.slack.dev/apis/events-api#callback-field) | `SlackPayloads.EventCallback` wraps the events below |
| Events | [`message.im`](https://docs.slack.dev/reference/events/message.im), [`app_mention`](https://docs.slack.dev/reference/events/app_mention), [`agent_session_stopped`](https://docs.slack.dev/reference/events/agent_session_stopped), [`app_context_changed`](https://docs.slack.dev/reference/events/app_context_changed), [`app_home_opened`](https://docs.slack.dev/reference/events/app_home_opened), [`app_uninstalled`](https://docs.slack.dev/reference/events/app_uninstalled), [`tokens_revoked`](https://docs.slack.dev/reference/events/tokens_revoked) | Shapes of the reference examples |
| Interactions | [`block_actions`](https://docs.slack.dev/reference/interaction-payloads/block_actions-payload), [payload field](https://docs.slack.dev/interactivity/handling-user-interaction#payloads) | Sent as the `payload` form field |
| Slash commands | [Implementing slash commands](https://docs.slack.dev/interactivity/implementing-slash-commands#app_command_handling) | Form-encoded over HTTP, JSON in Socket Mode |

## Behaviour Slack does not document

- How Slack refuses a Socket Mode connection over the limit: the fake rejects the WebSocket handshake with 403.
- Redelivered envelopes keep their `envelope_id` and carry `retry_attempt` and `retry_reason` (`timeout`), the fields
  Slack's SDK clients read. The redelivery interval and the three redeliveries are settings.
- A 429 response body: the fake sends `{"ok":false,"error":"ratelimited"}`.
- The upload URL's response body: the fake sends `OK - {length}`.
