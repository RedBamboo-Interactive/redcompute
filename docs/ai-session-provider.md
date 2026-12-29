# Building a bespoke AI Session provider

A bespoke RedCompute provider may use any model API, local process, harness, container, or protocol internally. Consumers see only the `ISessionProvider` contract. Nova, Code, Roleplay, and Automations must not learn provider-specific behavior.

## Runtime contract

Create a .NET 9 class library named `RedCompute.Plugin.<Name>` and reference `RedCompute.PluginSdk` plus `RedCompute.Core`. The provider class must implement both `IPluginProvider` and `ISessionProvider` and expose a stable public static `ProviderTypeName`. RedCompute discovers `RedCompute.Plugin.*.dll` recursively from its `plugins` directory at startup and constructs the class from the longest constructor it can satisfy. The normal constructor shape is:

```csharp
public AcmeProvider(
    ProviderConfig config,
    string capabilitySlug,
    IJobTracker jobTracker,
    Action<string, Guid?> log)
```

`ProviderConfig` carries the authoritative Provider entity identity and configuration:

- `EntityId`, `EntitySlug`, and `DisplayName`
- `Backend` and `RuntimeBinding`
- `Endpoint`, `Model`, and vaulted `ApiKey`
- provider-specific non-secret settings through ordinary properties and `Extra`

Never read credentials from ordinary entity `settings`, source, logs, command arguments, transcripts, or generated files. A provider may pass a credential to its child process through a private process environment, or keep it in memory for an API client.

Declare only capabilities that work end to end. Unsupported interface operations must remain side-effect-free and return the contract's not-supported/not-found result or throw `NotSupportedException` at the admission boundary. In particular, never claim `Resume`, `Interrupt`, `ImageAttachments`, `FileAttachments`, `Generate`, or `StatelessExecution` because the underlying harness merely has something similarly named.

Stateless results report the isolation actually applied (`SessionIsolation`: `verified-tool-free`, `sandboxed-best-effort`, `unrestricted`); a result that reports nothing is surfaced as `unverified`. Claim `ToolFreeGenerate` only if the provider overrides `GenerateAsync(SessionGenerateRequest, CancellationToken)`, removes every tool by construction when `RequireToolFree` is set, verifies that for the call, and then reports `verified-tool-free`; the endpoint withholds text from any other report. A provider may enforce `SessionGenerateRequest.ResponseSchema` natively and set `NativeResponseSchema`, but RedCompute always validates. Claim `GenerateVision` only if `SessionGenerateRequest.Images` (already decoded and validated `GenerateImage` bytes) reach the model on every generate path you support, including tool-free ones, without adding any tool or file the model could use. See [tool-free-generate.md](tool-free-generate.md).

## Persistent-session invariants

For `PersistentSessions`, the provider owns one durable adapter state machine but not a second transcript:

1. Create the RedCompute job and provider session as one logical admission. A session never exists without its immutable job ID and provenance.
2. Persist the caller-supplied `messageUid` verbatim on the user record. Use it for the complete assistant turn as required by the shared session contract; it is not an individual stream-event ID.
3. Preserve provider-native message, part, and tool-call IDs. Stream fragments may be live-only; publish a completed turn atomically with stable native identities.
4. Emit ordered `SessionStreamEvent` records and return the same canonical history from `GetSession`, including after process restart.
5. `TrySendInputAsync` must report busy without interrupting the active turn. Duplicate admission with the same caller identity must not execute twice.
6. `InterruptSession`, `StopSessionAsync`, `ForceKillAsync`, and `ResumeSessionAsync` must preserve the distinction between user interruption, ordinary stop, error, and maintenance restart.
7. Confidential sessions, signed beneficiary provenance, repository identity, scratch-directory containment, attachments, and developer instructions must be enforced at the same boundary as existing providers.
8. Use RedCompute's completed transcript/checkpoint publisher and store conventions. Do not mirror partial output directly into RedLeaf or invent another conversation store.

### Optional: conversation rollback

`SessionCapabilities.SupportsRollback` says a provider can drop one of the person's messages and everything after it from its own context, leaving files alone. Declare it only if it does exactly that; `ISessionProvider.SupportsRollback(sessionId)` narrows it per session, and `UnifiedSessionInfo.SupportsRollback` carries the answer to clients the way `SupportsSteering` does. Never roll back automatically: the only caller is `POST /ai-session/sessions/{id}/rollback`, which the person triggers.

The shared `SessionRollbackService` owns the idle check, the durable ledger, marking RedLeaf's records and moving the transcript to a new epoch. The provider implements `RollbackAsync` and must treat a repeat of the same `RollbackId` as already done, because a restart re-issues it. Refuse what you cannot do exactly (`SessionRollbackResult.Refused`) rather than approximating. A `ContextCompaction` tool record after the target refuses as `target_before_compaction`, so an implementation never has to rewind across a compaction.

A repeat also has to finish what a crash left undone, such as marking local messages, because the provider cannot tell whether the first attempt got that far.

Rollback is a person's action, and the route enforces it, so a provider never checks who is asking. `/ai-session/sessions/{id}/rollback` answers `403 rollback_requires_person` to anything but a signed login used directly, a browser app's own token, or that token after one signed hop through a kernel service. An Agent, an automation, a service token, a session's own process and a tokenless loopback request are all refused, even with read access. Nothing in RedCompute rolls a conversation back on its own.

Claude's fork target and Codex's `thread/revert` are the two worked examples.

Read the current `ISessionProvider`, existing Codex/OpenCode implementations, and their tests before coding. The interface is the source of truth when this guide and source differ.

## Background work

Some harnesses keep working after a turn ends: subagents, background shells. Session status describes the main loop only, so background work never makes a session Active. Providers that support it follow one contract (Claude Code is the first adapter):

- Every record and stream event produced by background work carries `ParentToolUseId`, the tool call that launched it, and keeps that call's turn `MessageUid`. It never mints, reuses or resets the main loop's current turn uid. Clients attribute by this id, never by position or timing.
- Each task gets a durable `task` record (role `system`) when it starts and when it reaches a terminal state. `ToolInput` holds `{taskId, kind: agent|shell|other, status: running|completed|failed|stopped|lost, description, agentType, summary?, usage?{toolUses, tokens, durationMs}, startedAt, endedAt?, parentTaskId?}`. `ParentToolUseId` is the launching call and `MessageUid` is the launching turn. Progress is live-only.
- `UnifiedSessionInfo.BackgroundTasks` lists the running tasks (with `lastActivity` and `lastToolName`). Report it through `GetBackgroundTasks(sessionId)` and `session.updated`. The API overlays it on every session read.
- When the provider process ends with tasks still running, record each of them as `lost`, including at startup recovery for rows that still list them. Nothing may stay `running` forever.
- A turn the provider starts by itself because a task finished carries `TurnOrigin {kind: "background-task", taskId}` on its first record and on its closing status event.
- Claim `SupportsBackgroundTaskStop` only if `TryStopBackgroundTaskAsync` reaches the harness. Acceptance means the request was delivered; the terminal state comes from the harness's own events (`POST /ai-session/sessions/{id}/background-tasks/{taskId}/stop`).

## Session health: compactions and prompt cache freshness

Clients warn when a session has been compacted many times and when its prompt cache is cold. Fill what the harness lets you observe; never estimate:

- `UnifiedSessionInfo.CompactionCount`: successful context compactions in the session's lifetime. A failed compaction does not count, nor does a subagent's own. Start a new session at 0 and persist the count with the session. Null only when the provider cannot observe compactions (or an older session whose history could not be counted). Written as `null` on the wire, never omitted.
- `PromptCacheUsage.LastRequestAt`: when the latest main-loop request that read or wrote the cache *started* (not when its turn ended). `TtlSeconds`: the lifetime the provider reported for the entry that request wrote; a request that only read keeps the previous value. Both null when the provider does not report them.
- `UnifiedSessionInfo.ContextTokens`: what the latest main-loop request sent, cached or not. Clear it when the context is compacted: the old size is wrong, and clients read it as what the next message rewrites. Written as `null` on the wire, never omitted.
- `PromptCacheUsage.InvalidatedBy` (`PromptCacheInvalidations`: `model-changed`, `tools-changed`, `system-prompt-changed`, `compacted`): an observed event since `LastRequestAt` that guarantees the next request misses; cleared when the next request is observed. Persist the session and raise `session.updated` with that request, not at the end of its turn.

Clients derive warm, expiring and cold from `LastRequestAt + TtlSeconds`; the server reports no time-based state. Today: Claude Code fills all of them (count from `compact_boundary`, a session from before the count is counted once from its CLI transcript when it is resumed; TTL from `usage.cache_creation`'s 1h/5m buckets at `message_start`); Codex counts completed `contextCompaction` items and marks `compacted`/`model-changed` (no TTL or request start is reported); OpenCode reads its count from its own store.

## Database registration

A dedicated plugin instance is opt-in. Upsert a Provider entity by exact slug:

```http
PUT /api/entities/by-slug/acme-cloud
Authorization: Bearer <signed Leaf execution token>
Content-Type: application/json

{
  "type_slug": "provider",
  "name": "Acme Cloud",
  "data": {
    "backend": "acme",
    "provider_type": "AcmeHarness",
    "runtime_binding": "dedicated",
    "capabilities": ["ai-inference"],
    "endpoint_url": "https://api.acme.example/v1",
    "default_model": "acme-reasoner",
    "status": "active",
    "api_format": "custom",
    "settings": {
      "timeoutSeconds": 900,
      "region": "eu"
    }
  }
}
```

`provider_type` must exactly match `ProviderTypeName`. `runtime_binding: dedicated` causes RedCompute to create a runtime instance keyed by the Provider slug. Omit it or use `shared` only for a profile that deliberately reuses an existing backend such as OpenCode.

Put the credential in the vault after reading the created entity ID:

```http
PUT /api/entities/{provider-id}/secret-fields/api_key
Authorization: Bearer <signed Leaf execution token>
Content-Type: application/json

{ "value": "<secret>" }
```

Never place `api_key` inside the general Provider payload.

Register every selectable model as an `inference-model` entity whose `data.provider` references the Provider entity and whose `data.model_id` is the exact value sent to the harness. Add `quality-mode` entities when the model should participate in Fast, Standard, or Deep tier resolution. A Provider with `ai-inference` capability and a `default_model` is still admitted to the provider picker before quality modes exist.

## Build and deployment

Build and test in the canonical RedCompute checkout. Put the plugin project under `plugins/`, add it to `RedCompute.sln`, and add focused tests. The normal release staging process copies plugin outputs into the server's `plugins` directory. Provider discovery happens at process startup; do not hot-copy a replacement assembly into the live process.

Creating the Provider/model entities is safe before deployment: `/ai-session/providers/configured` reports `runtimeAvailable: false` until the declared plugin type is loaded. After a coordinated RedCompute handoff or restart it reports the runtime provider ID, capability flags, model list, and any bounded discovery error.

## Acceptance

At minimum prove:

- the plugin assembly is discovered by its declared `provider_type`;
- the Provider slug resolves to the dedicated instance, while existing shared profiles still resolve to their backend;
- no secret appears in entity data, logs, persisted configuration, process arguments, or transcript;
- provider/model discovery returns the expected default and available models;
- every claimed operation works through the public AI Session API;
- persistent sessions survive history reload and, when claimed, provider restart/resume;
- busy admission, duplicate retry, interruption, cancellation, failure, and stop have distinct correct outcomes;
- completed turns preserve order, `messageUid`, native identities, tool results, and atomic completion;
- a consuming app can select the Provider entity and model without provider-specific code.

Do not declare completion from a successful model response alone. The lifecycle, persistence, security, and discovery proofs are the provider.
## Local ACP agents

One node-local `Acp` runtime shares the existing ACP process, transcript, permission and recovery code with Antigravity. The runtime is discovered in the same plugin DLL at startup. A profile is local launch authority, so it lives in the ACP plugin's SQLite store. Generic Provider entity writes cannot authorize an executable. ProviderConfigService and QualityModeService project enabled profiles into their existing catalogues. Each profile has an immutable `acp-…` slug. Apps send that slug and a quality tier through the usual session API. Empty mappings are unavailable and cannot fall through to another model.

Install and enable the ACP agents extension (`provider-acp`) for AI Inference. Its shared `acp` seed owns the provider, with one local profile per selectable entry. The seed itself cannot be selected as a model. The client stays resident so a late RedLeaf connection and existing sessions keep their stream subscriptions. Removing or disabling the extension blocks new process launches, including resume, and keeps the local database for reinstallation.

As a signed-in administrator, open Settings > Extensions > ACP agents > Settings > Add ACP agent. Choose Mistral Vibe or supply the agent executable and one literal argument per line. Install and sign in to the agent separately. On Windows use a native executable or a full path to one. No shell is invoked. For Vibe, use `vibe-acp`. Use a distinct signed-in `VIBE_HOME` for each Mistral account. A display name by itself does not select an account.

Testing and saving an enabled profile each start the executable, negotiate ACP v1 and open a temporary session without sending a prompt. Only run a trusted program. It runs with the local OS account's privileges. Ask handles ACP permission requests, it cannot sandbox an executable or force the agent to request permission. Never supply secrets in arguments. The environment starts empty, with only selected system variables and allowlisted profile directory overrides. No Leaf bearer or API keys are injected. Use the agent's native sign-in. Check billing with the provider.

Choose models from the returned catalogue and save. Deep can use GLM 5.3 if the account advertises it. The model alias travels over ACP and the agent's approval mode stays separate. The profile records the resolved executable path, arguments, directory overrides and model IDs. Restore previous version swaps the last saved configuration back with a new revision. Disabling removes a profile from new picks. Existing sessions retain their original launch settings and job identity. The installed executable and its native login can change outside Leaf.

The management routes are GET `/ai-session/acp-profiles` and POST `/ai-session/acp-profiles/{test,save,restore}`. Only an administrator present in a signed-in browser can use them. Test returns model IDs and names, or a bounded diagnostic. Save and restore check the owner and revision. Test creates no job. New sessions use the same verified beneficiary on start, input and resume.

Supported agents must implement persistent text sessions over stdio, advertise native resume or load, expose selectable models and support Ask or default approval mode. Session load replay is ignored until the open response because Leaf already owns the transcript. The adapter rejects unsupported native developer instructions, unattended and confidential starts. It advertises no image input, stateless inference, remote execution or tool-free generation.
