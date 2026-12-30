# Voice sessions: architecture and implementation plan

Status: accepted for implementation on 2026-10-11 in Nova discussion `65af5151`.

## Outcome

Leaf gains a provider-neutral `voice-session` capability. The first provider is OpenAI GPT-Live over WebRTC. A voice session is a low-latency media and conversational shell around the same Nova discussion and the same authoritative Nova AI session. It is not a second Agent, a second memory store, or a private transcript that disappears when the call ends.

The first product surface is Nova web on mobile and desktop. The browser carries microphone and speaker media directly to the provider over WebRTC. RedLeaf and RedCompute retain identity, authorization, provider credentials, transcript ownership, delegation, tools, and durable state.

## Product invariants

1. Starting voice never creates a second Nova discussion or replaces the linked AI session.
2. The OpenAI API key never reaches the browser, SDP, logs, transcript, query string, or Nova frontend bundle.
3. RedCompute owns provider-neutral voice lifecycle and ordered voice events. RedLeaf/Nova owns the authorized durable discussion projection. The existing AI session remains the authority for Nova memory, tools, actions, and full delegated answers.
4. Every canonical conversational turn has one stable `messageUid`. Provider event IDs and delegation IDs are correlation identities, not message identities.
5. Every completed semantic user utterance is delegated into Nova's ordinary message pipeline so current context,
   memory, tools, queueing, provenance, and Agent identity remain authoritative. GPT-Live may render returned
   commentary but does not independently answer, decide, invent, or refuse. Unexpected non-delegated transcript
   events are durably mirrored with signed provenance as a recovery trail, never as the intended conversation path.
6. A delegated backend answer is the canonical assistant answer. GPT-Live's spoken rendition is delivery metadata and must not become a duplicate assistant message.
7. Backend completion and audible delivery are separate facts. An action may complete after the caller interrupts or closes audio. The UI and records must never claim the user heard an answer merely because the backend completed.
8. Transcript fragments are not turns. They are accumulated by session timeline and finalized only at a proven speaker transition, delegation boundary, or graceful close. Gaps in packet arrival are not used as a completion signal.
9. A service restart ends an ephemeral voice transport visibly and safely. It may not replay a delegated action. Canonical AI-session and discussion records survive normally.
10. Existing typed chat, queue, commentary/final, tool, pagination, reconnect, confidential-discussion, and maintenance behavior remains unchanged when voice is unused.

## System boundary

### Browser

The Nova client owns only the user gesture and media plane:

- asks for microphone permission;
- creates `RTCPeerConnection`, the `oai-events` data channel, and an audio output element;
- sends the SDP offer to Nova on the current discussion route;
- applies the returned SDP answer;
- renders ephemeral captions and connection state from the data channel;
- exposes mute and end controls;
- reports coarse playback state without claiming per-utterance audibility.

The browser does not receive the OpenAI key, register tools, call Leaf tools, choose an arbitrary callback or voice,
or write canonical transcript records.

### Nova plugin

Nova is the authorized product adapter:

- validates access to the discussion and its Agent;
- resolves the Agent's current provider-neutral Live Voice profile and validates its provider capability;
- ensures the discussion has its ordinary AI session before voice begins;
- builds a bounded voice prompt identifying the Agent and requiring client delegation for every semantic user turn;
- creates the voice session through the signed Compute gateway with the discussion, Agent, beneficiary, and AI-session provenance;
- receives signed loopback voice events from RedCompute;
- persists any unexpected finalized non-delegated turn into the existing discussion and AI-session transcript with
  stable identities and signed provenance so a transport deviation cannot disappear on reconnect;
- sends delegated requests through `MessagePipeline`, preserving current Nova context, memory, tools, queueing, and signed provenance;
- observes the resulting AI-session turn, extracts the verified final answer, and returns it to the matching voice delegation;
- publishes only the ordinary canonical discussion invalidations already understood by shared Chat.

Nova does not implement provider-specific WebSocket events or own the media connection.

### RedCompute voice-session core

RedCompute owns the provider-neutral runtime:

- capability/provider resolution;
- voice-session admission, lifecycle, status, duration, and close;
- association with the immutable caller provenance, discussion, Agent, and AI session;
- normalized transcript fragments and utterances;
- delegation correlation and exactly-once admission identity;
- authenticated callbacks to Nova;
- provider updates for delegation progress/results;
- graceful close and final usage capture.

Voice transports are ephemeral. The core keeps active state in memory and emits durable conversational facts to the owning Nova discussion as they become stable. A restart closes active media rather than attempting to resurrect an external call.

### Local Leaf Voice transport

A call without a relay ticket comes from a browser on this PC, and its media stays on the PC. The native peer binds
127.0.0.1 and adds a passive ICE-TCP candidate there (`LocalIceTcpRelay`), which Chromium reaches. Firefox leaves its
loopback addresses out of the offer and never pairs them with another address, so for a Firefox offer the peer binds
the PC's own address that Firefox offered (`WebRtcPeer.DirectPath`): the default route's if it is among them. Windows
handles traffic to an own address locally, so it works while the firewall blocks incoming connections and raises no
firewall prompt. Media still requires the browser's end of the selected pair to be this PC (`local_pair_required`).

Only candidates on the bound address go to libdatachannel: libjuice keeps 30 remote candidates, and a PC with many
interfaces offers hundreds. A PC without any network gives Firefox no address to call from. The create route then answers
400 `invalid_request` at once, with a message for the user.

### Remote Leaf Voice transport

Nova submits a signed `POST /voice-session/relay-credentials` with `{discussionId, provider:"voice-pipeline"}`
before creating the browser offer. The signed execution identity names Nova, the Agent, a user beneficiary,
and the matching discussion. The response is `200 {relayTicket, iceServers, expiresAt}` with
`Cache-Control: private, no-store`. The browser uses the returned ICE servers with
`iceTransportPolicy: "relay"`. The response's ISO 8601 timestamp is the ticket deadline.

The preflight only mints credentials. The existing `POST /voice-session/sessions` spends the optional
`relayTicket` once for the same signed scope and configured provider instance. A ticket lasts at most 90 seconds.
Each preflight counts against a rolling limit of four attempts per scope and 60 in total per minute. The signed
requests can carry different execution tokens. Missing or null tickets use the provider's existing direct transport.
Errors use safe `error` and `message` fields. Preflight reports `relay_unsupported` (422),
`relay_unavailable` (503), `relay_rate_limited` (429), or `relay_mint_failed` (502).
Create reports scope or ticket rejection before peer creation and `relay_candidate_unavailable` (502)
when the native peer cannot gather a relay candidate.

The existing Voice Pipeline Provider settings are `turnEnabled` (default false) and `turnKeyId`.
For vault destination binding, set the Provider entity's `endpoint_url` to `https://rtc.live.cloudflare.com`
before storing the TURN secret in its existing vaulted `api_key` field. The plugin sends it only to the fixed
Cloudflare credential endpoint. It mints separate browser and native credentials with 48-hour lifetimes
(Cloudflare's maximum; it disconnects a call soon after its credential expires, and the native peer cannot take a new
one mid-call) and an eight-second deadline for the pair. The browser receives only Cloudflare TURN UDP on 3478 and TURN over
TLS on 443. The shipped libdatachannel v0.25.0 uses libjuice and receives only UDP/3478. The native peer binds
outbound-capable IPv4 interfaces and advertises a relay-only answer. Media requires the selected browser endpoint
to match a UDP relay candidate in the offer, including a matching endpoint reported as peer-reflexive. libjuice can
reach the browser's TURN allocation from its native base socket. Cloudflare Tunnel carries signaling while TURN
carries browser WebRTC media. [Cloudflare Realtime TURN credential generation](https://developers.cloudflare.com/realtime/turn/generate-credentials/)

### OpenAI GPT-Live provider

The provider plugin owns only OpenAI protocol details:

- creates `POST /v1/live/sessions` with `{ session, transport: { type: "webrtc", sdp } }`;
- uses `gpt-live-1`, the voice resolved from the current Agent profile, input transcription, and client delegation;
- returns only the opaque OpenAI session ID and SDP answer to the core;
- attaches a server-side sideband WebSocket to `/v1/live/sessions/{id}/attach`;
- normalizes input/output transcript deltas, delegation-created, error, usage, and closed events;
- accepts provider-neutral thinking/commentary/instruction updates and maps them to GPT-Live commands;
- closes gracefully and waits for `session.closed` within a bounded drain, with idempotent cleanup when the sideband
  reader and explicit close race to own disposal.

It never receives Leaf tools or RedLeaf credentials. Marin is a fixed compatibility fallback only when an Agent has
not selected a Live Voice; provider settings do not own Agent voice identity.

## API contract

The browser calls Nova. Nova calls RedCompute through `IComputeGateway`.

### Nova surface

`POST /api/apps/nova/discussions/{discussionId}/voice-sessions`

Request:

```json
{
  "offerSdp": "...",
  "provider": "openai-live",
  "model": "gpt-live-1",
  "voice": "marin"
}
```

Response:

```json
{
  "id": "vs_...",
  "provider": "openai-live",
  "model": "gpt-live-1",
  "answerSdp": "...",
  "state": "connecting"
}
```

`GET /api/apps/nova/discussions/{discussionId}/voice-sessions/{voiceSessionId}` returns safe status, elapsed time, delegation state, and final usage when available.

`POST /api/apps/nova/discussions/{discussionId}/voice-sessions/{voiceSessionId}/close` requests graceful close and is idempotent.

### RedCompute surface

`POST /voice-session/sessions` creates a session. Required signed execution context includes the discussion and linked AI session. The request carries the SDP offer and bounded provider-neutral prompt. Callback routes are server-owned configuration, not caller-supplied arbitrary URLs.

`GET /voice-session/sessions/{id}` returns a confidentiality-safe lifecycle snapshot after authorization.

An active call has no maximum duration. The coordinator closes it after one minute without speech, a delegation or an
update (`idle_timeout`); while a Nova handoff is pending it waits 15 minutes for any sign of it, longer than Nova itself
waits for a result. The callback token is renewed for as long as the call runs. Only two outside limits remain: the
48-hour TURN credential of a relayed call, and OpenAI Live's own session duration limit, which it does not publish.

`GET /voice-session/sessions?limit=&since=` lists durable, content-free call records, newest first:
`{ items: VoiceCallRecord[], total }` (`limit` default 200, at most 5000; `since` filters on `createdAt`; `total`
counts the matches before `limit`). A record (`VoiceCalls` table in the job database) holds the id, the provider's name
under the voice-session capability, model, `isRoom`, `discussionId`, `originApp`, `status`
(`connecting|active|closed|failed`), `createdAt`, `connectedAt`, `closedAt`, `durationMs`, `endReason`, `errorCode` and
`delegationCount`; never SDP, instructions, history, transcripts, voice prompts or tokens. It is written at admission
and updated on connection, delegation and provider error, and exactly once when the call ends: `client_close`,
`peer_closed`, `provider_error`, `idle_timeout`, `admission_failed`, `admission_cancelled`,
`watchdog_failed`, `host_shutdown`, or, for a call a previous process left open, `host_restart` at its last known
activity. Records from before the duration limit was removed can also say `max_lifetime`. Writes go through one background writer and never delay a call. It is scoped like the snapshot route (the
call's beneficiary, or trusted RedLeaf infrastructure), and each change is broadcast as `voice-session.updated`.

`POST /voice-session/sessions/{id}/delegations/{delegationId}/update` accepts `thinking`, `commentary`, or `failed` updates from the owning Nova execution. It is idempotent by `eventId`.

`POST /voice-session/sessions/{id}/updates` delivers unsolicited backend content that no delegation asked for
(`{ updateId, mode: "speak" | "context", content }`), with the same authorization as the delegation update. It is
idempotent by `updateId`. `context` is appended at once as unspoken context (GPT-Live `session.thinking.append`,
`delegation_id: null`). `speak` asks the voice model to convey it (`session.commentary.append`, `delegation_id: null`)
but is queued while either side has produced a transcript delta, or a spoken append was sent, within a short quiet
period (2 s), because the provider exposes no speech start/stop events; when several are waiting only the newest is
spoken and older ones become context. Output caused by a spoken update is finalized with `updateId` and is delivery
of the existing canonical message, not a new assistant turn. Providers that keep the SDK default report
`501 voice_update_unsupported`.

`POST /voice-session/sessions/{id}/close` is idempotent and performs a bounded graceful shutdown.

The Nova-to-RedCompute contract never exposes the provider API key or the sideband socket.

## Transcript and delegation state machine

Transcript deltas are ordered by `(startMs, endMs, arrivalOrdinal)`. The accumulator keeps one open utterance per current speaker.

- A speaker change finalizes the previous open utterance.
- `session.delegation.created` finalizes user text through the delegation offset and binds it to the provider delegation ID.
- Graceful close finalizes remaining non-empty utterances.
- Network arrival gaps alone do not finalize text.
- Repeated provider event IDs are ignored. Distinct events with identical text are retained.

For an unexpected non-delegated exchange (recovery only, not the configured policy):

1. user utterance finalizes when assistant output begins;
2. RedCompute posts a stable `voice.utterance.finalized` callback;
3. Nova injects the user turn into the current AI-session transcript and persists the discussion bridge;
4. assistant utterance finalizes on the next user input or close and is persisted the same way;
5. telemetry marks this as a provider-policy deviation for investigation because normal semantic turns delegate.

For delegated work:

1. the delegation boundary finalizes the user utterance and assigns `voice:{voiceSessionId}:{delegationId}:user` as the stable operation/message identity;
2. RedCompute posts `voice.delegation.created` once;
3. Nova calls its ordinary `MessagePipeline` with `inputMethod=voice`, the stable UID, and the transcript text;
4. the existing AI session executes with Nova's full instructions, memory, context, and tools;
5. Nova observes the canonical final after that UID and posts a matching commentary update to RedCompute;
6. RedCompute appends commentary on the sideband using the original delegation ID;
7. the backend final remains the one canonical assistant message. Output transcript caused by that commentary is marked as spoken delivery and is not persisted as another assistant turn.

If voice closes during step 4, the backend work continues under normal Nova semantics. Its canonical result remains visible in chat. Delivery to the closed voice session becomes `not_delivered`, never `failed_action`.

Starting a replacement transport for the same discussion is serialized with close. Nova first asks RedCompute to
flush the old session, waits through provider drain and the `voice.session.closed` callback (or a bounded terminal
fallback), then reads canonical history and admits the replacement. A reconnect may therefore take a few seconds,
but it cannot snapshot history while the prior transport is still publishing final turns.

## Security and privacy

- All browser routes use the existing RedLeaf authenticated origin and discussion access policy.
- All Nova mutations into RedCompute use signed execution identity with discussion and session context.
- RedCompute callbacks target a fixed loopback Nova route and use authenticated service transport. No arbitrary callback URL is accepted.
- Provider credentials come from the existing vaulted Provider entity snapshot. The provider refuses admission when the key is absent.
- SDP is treated as sensitive transient data: no structured logging of request/response bodies and `private, no-store` on every route.
- Confidential discussions retain owner and owning-Agent checks. Safe status events omit transcript text.
- Provider errors are normalized before reaching the browser. Raw headers, keys, and upstream bodies are never returned.

## Prompt and context policy

GPT-Live receives a compact voice-shell prompt, not the entire Agent workspace or hidden instructions. It includes:

- Agent display name and conversational voice guidance;
- that it may handle lightweight social conversation directly;
- that factual work, memory lookup, actions, tools, commitments, and uncertainty must delegate to the client;
- that it must not claim an action succeeded until commentary arrives from Leaf;
- that it should keep speech concise, natural, interruptible, and honest about waiting.

The current AI session receives the ordinary Nova context built by `MessagePipeline`; no parallel memory synchronization protocol is introduced.

## Failure behavior

- Missing API key: admission returns `provider_not_configured`; the UI links the user to Provider settings.
- Microphone denial: no server session is created.
- SDP/OpenAI failure: close peer connection, retain no canonical turn, show retryable error.
- Sideband failure while media remains up: mark delegation unavailable, instruct GPT-Live not to claim actions, keep casual audio if safe, and show degraded state.
- Nova callback failure: retry the same event ID with bounded backoff; never mint a new message UID.
- Backend queue/busy: preserve the existing Nova queue semantics and send quiet progress to GPT-Live.
- Browser disconnect: close after a short bounded grace; finalized stable turns are retained.
- RedCompute restart: media ends visibly; canonical delegated work is not replayed.

## Implementation plan

### Phase 1: provider-neutral RedCompute core

1. Add `voice-session` capability manifest and default disabled/unconfigured OpenAI Live provider entry.
2. Add Plugin SDK contracts for create, close, update, normalized events, and safe snapshots.
3. Add a coordinator with admission authorization, stable IDs, transcript accumulation, callback retry/deduplication, and shutdown drain.
4. Map typed discovery endpoints and tests for authorization, idempotency, transcript boundaries, close, callback retries, and secret redaction.

### Phase 2: GPT-Live provider

1. Add `RedCompute.Plugin.OpenAILive` and build/package wiring.
2. Implement JSON WebRTC session creation and sideband WebSocket attachment with the vaulted key.
3. Normalize GPT-Live transcript/delegation/lifecycle events.
4. Implement thinking/commentary updates and graceful close.
5. Add deterministic HTTP/WebSocket protocol tests with fake handlers; no paid call in the default suite.

### Phase 3: Nova backend adapter

1. Add `VoiceSessionService` and discussion routes.
2. Ensure the ordinary AI session exists and construct signed voice-session provenance.
3. Persist casual finalized turns using stable message identities and existing discussion invalidation semantics.
4. Admit delegated user work through `MessagePipeline`.
5. Observe the matching AI-session completion, return verified commentary, and keep backend/spoken-delivery states separate.
6. Add backend tests for access, confidential discussions, duplicate callbacks, casual turns, delegated turns, queueing, interruption, and closed voice delivery.

### Phase 4: Nova web experience

1. Add a voice-session client hook and focused full-screen/mobile panel.
2. Negotiate WebRTC only after the microphone user gesture.
3. Render live captions, mute, elapsed time, backend-working state, degraded state, and end.
4. Reconcile canonical chat through existing history/live paths; captions remain ephemeral.
5. Add unit tests and a browser fixture for connect, close, permission failure, reconnect failure, and mobile layout.

### Phase 5: provider entity and setup

1. Add the `voice-session` capability and OpenAI Live Provider package/seeds in `leaf-capabilities` once its current unrelated work is reconciled.
2. Vault the OpenAI project API key through the existing Provider settings flow.
3. Expose model `gpt-live-1`, supported voices, and cost text. Do not imply ChatGPT subscription billing.

### Phase 6: verification and deployment

1. Run focused tests first, then full affected RedCompute and Nova suites, frontend typecheck/build, and release contract checks.
2. Verify clean canonical commits and `HEAD == origin/main` for every changed repository.
3. Preflight active sessions and imminent schedules. Use the checked-in RedLeaf rebuild controller; never force active work down.
4. Verify loaded versions and served frontend hashes.
5. Run a zero-cost mocked browser acceptance, then one short real GPT-Live call only after a vaulted API key is present. Confirm casual continuity, one delegated tool-capable turn, interruption, close, reload, and no duplicate transcript turns.

## Explicit non-goals for the first slice

- replacing Nova's primary model with GPT-Live;
- sending Leaf tool schemas or credentials to OpenAI;
- resurrecting a provider call across a RedCompute restart;
- claiming exact per-utterance audible completion without a real playback acknowledgement;
- modifying shared Chat reconciliation unless a proven contract gap requires it;
- changing the existing recorded-message STT/TTS push-to-talk path.
