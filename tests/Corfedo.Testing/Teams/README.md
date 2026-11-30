# Teams fake

`TeamsFake` is a loopback Microsoft Teams for tests: one HTTPS Kestrel host with a self-signed certificate that serves the Bot
Connector a bot calls, the Entra endpoints it takes tokens from and signs users in with, and the Bot Framework OpenID metadata
that verifies its ingress. `TeamsIngressDriver` posts signed activities to a messaging endpoint, and `TeamsActivities` builds
them.

The code depends only on ASP.NET Core and the base class library, not on Corfedo product code or a Teams or identity library,
so it can move to its own repository unchanged. Wire shapes follow Microsoft's documentation and the activities a live tenant
sent (corfedo/corfedo-project#272), not a client library's models, so a client tested against the fake is tested against Teams'
format.

## Use

- `TeamsFake.StartAsync(time)` binds port 0; the `TimeProvider` drives token lifetimes, the stream time limit, targeted message
  expiry and rate limits. `CreateHttpHandler()` trusts the fake's certificate and sends requests for `login.microsoftonline.com`,
  `login.botframework.com` and `smba.trafficmanager.net` to the fake, so clients keep Microsoft's URLs. `ServiceUrl(tenant)` is
  a tenant's Bot Connector address, `{fake}/{region}/{tenant}/`, as activities carry it.
- `RegisterBot(homeTenant)` registers a bot's Entra application with `AddSecret` and `AddCertificate`; `GrantConsent` creates
  its service principal in another tenant. `AddUser`, `AddPersonalChat`, `AddGroupChat` (`copilot: true` for a Microsoft 365
  Copilot conversation) and `AddTeam` (General plus named channels) set up conversations with the bot in them;
  `ChannelThread` gives a thread's conversation ID. A personal chat has a `ChatId` as well, which names it for its threads; `ThreadsRefused`
  makes Teams refuse them, and `RemoveUserMessage` takes away a top-level message a thread hangs from, as Teams no longer having it. `SignInBrowser` sets the user the authorize and admin consent endpoints act for.
- `RemoveBot`, `BlockBot`, `DisableBot` and `StopStreamByUser` change what Teams answers. `LimitConversations` and
  `LimitStreams` turn on rate limits; `MaximumMessageBytes` sets the size limit.
- `Calls`/`CallsTo(operation)` return every request as received, before processing, with the time it arrived;
  `TeamsOperations` names the operations. State is in `Activities`, `ThreadActivities`, `Activity`, `Streams`, `Stream` and
  `Conversation`.
  `WaitUntilAsync` waits for a condition after each change.
- `Inject(operation, fault, times)`: `Throttled` (429 with `Retry-After`), `Error(status, code, message)`, `Delay` and
  `DropResponse`, which processes the call and aborts the connection.
- A failure inside the fake answers 500 with the exception text.

## Behaviour and its sources

Documentation: [connector authentication](https://learn.microsoft.com/azure/bot-service/rest-api/bot-framework-rest-connector-authentication),
[streaming](https://learn.microsoft.com/microsoftteams/platform/bots/streaming-ux),
[targeted messages](https://learn.microsoft.com/microsoftteams/platform/agents-in-teams/targeted-messages),
[status codes and message size](https://learn.microsoft.com/microsoftteams/platform/bots/build-conversational-capability),
[rate limits](https://learn.microsoft.com/microsoftteams/platform/bots/how-to/rate-limit). Live: the tenant results in #272.

| Surface | Source | The fake's behaviour and limits |
| --- | --- | --- |
| App token | Docs, live | `POST /{tenant}/oauth2/v2.0/token`, `client_credentials` with a client secret or a client assertion (RS256 or PS256, `x5t` or `x5t#S256`, issuer and subject the app, audience the token endpoint) for `https://api.botframework.com/.default`. A v1 token (`iss` `https://sts.windows.net/{tenant}/`, `appid`, `tid`), one hour. A tenant other than the home tenant issues one only after consent (`AADSTS7000229` before); `botframework.com` issues one that the Bot Connector refuses, as live |
| Bot Connector authorization | Live | 401 `Authorization has been denied for this request.` without a token, with an expired, foreign or wrongly signed one, or with a token of a tenant other than the app's home tenant |
| Send, reply | Docs, live | `POST /v3/conversations/{id}/activities` (the package adds a trailing slash) and `/activities/{replyToId}`: 201 `{"id"}`, 13-digit IDs. A `typing` activity without a stream is answered 200. Live, Microsoft 365 Copilot does not show a message sent as `extendedmarkdown`, answered as usual |
| Threads | Docs, live | `POST /v3/conversations/{id}/replyChains/{rootId}` posts under a top-level message: in a channel to its thread, in a personal chat named by its chat ID or conversation ID under a message the person or the bot wrote at the top level, 201 `{"id"}`. Updates and deletes of a thread's message take the chat ID or the conversation ID. A personal chat's thread named `{conversation ID};messageid={root}` gets 403 `BadArgument` "Failed to decrypt conversation id" (live; `{chat ID};messageid={root}` is a thread). Refused with 404 `ActivityNotFoundInConversation` for a root Teams does not have; a root the person deleted keeps its thread and takes new messages (live), 400 `BadArgument` "Reply chains is not allowed in this thread type." in a group chat and in a chat that refuses threads (`ThreadsRefused`, microsoft/teams-sdk#3086), and 400 `BadArgument` "Targeted messages are not supported for 1:1 bot thread." for a targeted activity (live). Every name of a personal chat counts against its one rate limit |
| Update, delete | Docs, live | `PUT` 200 `{"id"}`, `DELETE` 200; 404 `ActivityNotFoundInConversation` for an unknown, deleted or expired targeted activity |
| Streaming | Docs, live | Opened by `typing` with `streaminfo` (`informative` or `streaming`, sequence 1, text required): 201 `{"id"}`, the stream ID. Updates: 202 with an empty body; the text must start with the content streamed so far (403 `ContentStreamNotAllowed` "Request streamed content should contain the previously streamed content", the stream continues); an informative update after content is accepted and not shown; an update whose sequence is not above the last accepted one is dropped with 202 and `ContentStreamSequenceOrderPreConditionFailed`. Final: a `message` with `streamType: final` and no sequence, 202 without an ID; the message keeps the stream ID. Refused with 403 after the user stopped it ("Content stream was cancelled by user.", no activity is sent), after the final message, and from 10 minutes after the opening request ("Content stream finished due to exceeded streaming time."). Live, Microsoft 365 Copilot does not show a stream request or final message sent as `extendedmarkdown`, answered as usual: the stream's informative update and text leave it out |
| Message size | Docs, live | Text, attachments and entities counted as UTF-16 bytes, at most 100 KB (`MaximumMessageBytes`): 413 `MessageSizeTooBig`, in a stream 403 "Message size too large". Live: 110 KB accepted, 300 KB refused |
| Plan | Live | A `planInfo` entity of type `complete` with steps: 400 `BadArgument` "Invalid plan activity: steps are not allowed when planType is complete." |
| Targeted activities | Docs, live | `?isTargetedActivity=true` on send, update and delete; a send needs a `recipient` who is a member (400 `BadArgument` otherwise); an update must not carry one; they expire after 24 hours |
| Refusals | Docs, live | 404 `ConversationNotFound`; 403 `BotDisabledByAdmin` (`DisableBot`, every conversation of the tenant), `BotNotInConversationRoster` (`RemoveBot`), `ConversationBlockedByUser` (`BlockBot`, the user's personal chat) |
| Rate limits | Docs, live | Off by default. `LimitConversations(requests, window, retryAfter)` counts sends, replies, updates, deletes and team reads per conversation; `LimitStreams(interval)` allows one request per interval per stream. 429 with `Retry-After` in whole seconds and the body `"API calls quota exceeded"`, as live |
| Conversation creation | Live | `POST /v3/conversations` with one member, `isGroup: false` and the tenant: 201 `{"id"}` with the user's personal chat, also for a user who shares only a team with the bot. A user who never shares a conversation with the bot: 403 `ForbiddenOperationException` |
| Team and channels | Live | `GET /v3/teams/{id}`: ID, name, `aadGroupId`, channel and member counts. `GET /v3/teams/{id}/conversations`: the channels, General first with the team's ID and no name |
| Sign-in | Docs, live | `GET /{tenant}/oauth2/v2.0/authorize` (code flow, PKCE `S256`) redirects with `code` (1,600 characters; live codes are over 1,000), `state` and `session_state` for the signed-in browser user; the code is single-use and exchanged with the client credential and verifier for an RS256 ID token (`iss` `https://login.microsoftonline.com/{tenant}/v2.0`, `aud` the app, `oid`, `tid`, `name`, `preferred_username`, `nonce`) and `client_info` when asked for. No consent screen |
| Admin consent | Docs | `GET /{tenant}/v2.0/adminconsent` by an administrator redirects with `admin_consent=True`, `tenant` and `state` and grants consent; anyone else gets `error=access_denied` |
| Metadata | Docs | Entra: `/{tenant}/v2.0/.well-known/openid-configuration`, `/{tenant}/discovery/v2.0/keys`, `/common/discovery/instance`. Bot Framework: `/v1/.well-known/openidconfiguration` and `/v1/.well-known/keys`, whose keys carry `endorsements` |
| Ingress | Docs, live | `TeamsIngressDriver` signs with a listed key endorsed for `msteams`: issuer `https://api.botframework.com`, audience the app ID, `serviceurl` the activity's. `TeamsSigning` makes it expired, for another audience, signed with an unknown or an unendorsed key, for another service URL, or without a token. A 5xx answer is redelivered once with the same activity ID (live: about 350 ms later); a second failure, a 4xx or a slow acknowledgement is not |
| Activities | Live | `TeamsActivities`: personal messages with `clientInfo`, the chat ID and the thread's root, top-level or in a thread; group chat and channel messages that mention the bot (Teams delivers no others), channel threads as `{channel};messageid={root}` with `replyChain`; Copilot messages as group chats with `productContext: COPILOT` and a `ProductInfo` entity; `installationUpdate` (`add`, `remove`, `upgrade`), `conversationUpdate` (`teamMemberAdded` in teams) and the feedback invoke `message/submitAction` |

## Behaviour Microsoft does not document

- Whether a stream accepts a sequence continued after a gap: the fake accepts any sequence above the last accepted one.
- Whether a second stream may open while one is open in the conversation ("only one open stream per conversation"): the fake
  refuses it with 403 `ContentStreamNotAllowed` "Content stream is not allowed" until the first ends, is stopped or times out.
- A stream ID the fake does not know, a malformed stream update and a final message with a sequence: 400 `BadRequest`.
- A targeted activity in a personal chat or to a non-member: 400 `BadArgument`. An update whose `isTargetedActivity` does not
  match the activity: 400 `BadArgument`.
- Whether a final message must contain the streamed text: the fake accepts any text.
- The state of a stream after a final message Microsoft 365 Copilot does not show: the fake keeps the stream open.
- `RemoveBot` refuses sends to a team's channels; live, posting to a channel still succeeded minutes after the app was removed
  from the team, and listing its channels too.
- An informative update longer than 1,000 characters: 400 `BadRequest`.
- Entra's exact errors for a missing service principal, a wrong secret and a bad assertion: the fake answers `invalid_client`
  with `AADSTS7000229`, `AADSTS7000215` and `AADSTS700027` (401), as Entra's error code reference names them.
- Redelivery after a failed connection: the fake does not redeliver.
