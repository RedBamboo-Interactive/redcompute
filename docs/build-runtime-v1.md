# `build.v1`: the build runtime of a Leaf Node (W21)

A paired Leaf Node can run the **recipes its owner provisioned** (`docs/node-recipes-v1.md`) for the server: a build, a
rehearsal, an acceptance run, a publication. It exists so a RedLeaf extension (Release Manager, running on a Linux server)
can drive builds on a Windows PC that stays a node. The server can start, follow, cancel and read what a recipe produced; it
can never choose what runs.

## Shape

- The runtime is **inside Leaf Node** (`src/RedCompute.Node/Build/`): no loopback service, no listening port. Its
  registration (`runtimes.json`, kind `build.v1`, attach mode) carries a *virtual* port, so the server's existing port
  forward (`forward.http.v1`) reaches it like any runtime; the node answers the forwarded exchange itself
  (`RuntimeForwardTarget`).
- It reports capability `build.v1` in `runtime.list`/`runtime.changed`; status is `running` while the provisioned manifest is
  intact, `stopped` (with the reason) when it is not provisioned or the manifest file changed.
- Everything needs the pinned, end-to-end encrypted link: without an active pinned pairing every route is refused
  (`route_not_allowed`).

## Commands and grants

Six operations, each a `POST` with no query and a JSON `BuildRuntimeGrant` body (`src/RedCompute.NodeLink/BuildRuntimeGrant.cs`):

| Operation | Path | Payload members (no others) |
|---|---|---|
| Start | `/build/v1/start` | `recipe`, `expectedCommit`, `parameters?` |
| Inspect | `/build/v1/inspect` | `runId` |
| ReadEvents | `/build/v1/read-events` | `runId`, `after?`, `maxBytes?` |
| AcknowledgeEvents | `/build/v1/acknowledge-events` | `runId`, `through` |
| Cancel | `/build/v1/cancel` | `runId` |
| FetchArtifact | `/build/v1/fetch-artifact` | `runId`, `name` |

The grant is `{scope {nodeId, runtimeId, ownerId}, operation, requestId, expiresAtUnixSeconds, payload, signature}`, signed with
ECDSA P-256 by the **controller key the node pinned at pairing**. The signed bytes are a JSON object whose first member is
the domain `leaf.node-link.build.command.v1`, then the pairing key id, scope, operation, request id, expiry and the SHA-256
of the payload. The domain differs from the AI Session command grant's (`leaf.node-link.ai-session.command.v1`) and from the
asset grants' ASCII domain lines, so a signature made for any of them never verifies here (`BuildRuntimeGrantTests`). The
node checks, in this order: the pairing is pinned, the signature, the node id, the runtime id, the operation named by the
path, then the expiry (not expired, at most 60 seconds ahead). A grant for another path, another key, a changed payload or an
old time is refused with `route_not_allowed` before the runtime sees it.

The payload is at most 64 KiB; the node parses it strictly (an unknown member is `invalid_request`).

## Answers

JSON, `Content-Type: application/json`, `Cache-Control: no-store`; a refusal is `{ "error": { "code", "message" } }` with the
status below. The server's routes pass node answers through unchanged.

### Start

`{recipe, expectedCommit, parameters}` → **202** with the run view. Checked in this order: manifest intact
(`build_not_provisioned`, `manifest_changed`, `manifest_missing`, `manifest_invalid`, 409), payload shape (`invalid_request`, 400),
`recipe_unknown` (404), the recipe's parameter schema (`invalid_parameter`, 400), the grant's `requestId`, `build_busy` (409),
the recipe commit rule (`recipe_repo_dirty`, `recipe_commit_mismatch`, `recipe_commit_not_on_main`,
`recipe_origin_main_unknown`, `recipe_repo_unreadable`, 409), the script (`recipe_script_missing`), the launch
(`recipe_start_failed`, 500). Nothing is created when a check fails.

**Idempotent by request id**: a `Start` whose grant carries a request id that already started a run returns that run (200,
`idempotent: true`) whatever the run's state, so a retry after a lost answer is safe; the same request id with another recipe,
commit or parameters is `request_conflict` (409). The server's route requires the caller to supply the request id.

### The run view (Start, Inspect, Cancel)

```json
{
  "runId": "32 hex", "recipe": "build-component",
  "state": "running | succeeded | failed | cancelled",
  "step": "compiling", "exitCode": 0,
  "startedAt": "...", "endedAt": "...",
  "expectedCommit": "40 hex", "manifestSha256": "64 hex",
  "errorCode": "recipe_failed | run_timed_out | node_restarted | artifact_error | node_error", "errorMessage": "...",
  "lastEventSeq": 42, "ackedThrough": 30,
  "result": { "...": "result.json, once the run ended and the recipe wrote one" }, "resultError": null,
  "artifacts": [ { "name": "x.zip", "size": 123, "sha256": "64 hex" } ],
  "idempotent": false
}
```

`artifacts` and `result` are filled when the run ends; `step` is null once it has ended. A run record is durable
(`<buildRoot>/<runId>/run.json`); the node keeps the 30 newest finished runs.

### Events and the cursor

Each stdout/stderr line, step change and state change is an event in a durable log (`SegmentFileSpool`, fsynced on every
state or step change and every 200 ms or 64 KiB otherwise). `ReadEvents {runId, after}` returns the events with `seq > after`:

```json
{ "runId": "...", "events": [ { "seq": 7, "at": "...", "kind": "output|step|state|notice", "stream": "stdout|stderr",
  "text": "...", "step": "...", "state": "..." } ],
  "nextCursor": 7, "firstAvailable": 1, "lastSeq": 9, "trimmed": false, "state": "running", "complete": false }
```

The cursor is the last `seq` the caller **stored**; asking from it again after a dropped link or a node restart returns
exactly the events after it, and sequence numbers keep counting across restarts. `AcknowledgeEvents {runId, through}` lets the
node drop events up to `through` (`cursor_ahead`, 400, past the last event; acknowledging never moves backwards);
afterwards a read from an older cursor starts at `firstAvailable` with `trimmed: true`. `complete` is true when the run has
ended and the read reached its last event. An answer holds at most `maxBytes` (1 KiB to 512 KiB) of events.

**A node restart cuts a run short**: the run's tree is contained (below), so it ends with the agent. The next time the node
opens that build root the run is recorded `failed` with `errorCode: node_restarted` and one `state` event, after the events it
had. There is no resume.

### Cancel

`{runId}` kills the whole process tree, waits for the run to settle (up to 30 s, `cancel_timeout` 504) and returns the view
(`state: cancelled`). A run that already ended is returned as it is; cancel works whatever happened to the manifest.

### FetchArtifact

`{runId, name}` → **200** `application/octet-stream` streamed from the file, with `Content-Length` (the recorded size) and
`X-Leaf-Artifact-Sha256` (the SHA-256 recorded when the run ended). Refusals: `run_not_finished` (409), `artifact_unknown` (404),
`artifact_changed` (409: a link, or a size that is not the recorded one), `invalid_request` for a name outside the grammar.
Integrity is the forward's: every exchange closes with a trailer carrying the byte count and SHA-256 of what was sent, and a
mismatch ends the exchange `forward_truncated`; the server also hands the recorded SHA-256 to its caller, who compares it
with what it received. The node does not re-hash a multi-gigabyte file before sending it.

## Process containment

Each run starts as `ContainmentMode.Session`: on **Windows** a Job Object that kills on close (Leaf Node's exit, a cancel and a
timeout all end the whole tree) with a ledger, on **Linux** a systemd session scope or process group. The recipe runs **as
the node's user in its session** (Windows Sandbox, DPAPI and `gh` need that), at **below-normal priority** (set right after
the start; a child created in the first instant may keep the normal one). After the root exits, anything left in the tree is
killed. One run at a time per node.

## The server

`NodeHub.SendBuildCommandAsync` (`NodeHub.BuildRuntimes.cs`) issues the grant with the link's controller key and posts it over
the forward. The caller must be **the node's owner**: the owner's own person session, or the owner's own Agent (an execution
token carries the person it works for, `NodeAccess.Subject`). A recipe runs code on the owner's PC and drives signing and
publication, so this is narrower than `NodeUse.Place`: an admin who is not the owner, another person's Agent, a service and
the kernel with no person are all answered `node_not_found`, exactly as for an unknown node. The node must be remote, not revoked and eligible, its link encrypted with the key pinned, and it must report
an enabled, running `build.v1` runtime (`build_runtime_unavailable`, 409; with several, name one with `?runtime=`). The grant's
`ownerId` is the node's owner whoever asked.

Routes (`NodeBuildEndpoints`, reachable through the kernel's `/compute` proxy and listed by `/discover`):

| Route | Operation |
|---|---|
| `POST /nodes/{id}/build/runs` `{requestId, recipe, expectedCommit, parameters?}` | Start (`requestId` is 8-100 of `A-Z a-z 0-9 . _ : -`) |
| `GET /nodes/{id}/build/runs/{runId}` | Inspect |
| `GET /nodes/{id}/build/runs/{runId}/events?after=&maxBytes=` | ReadEvents |
| `POST /nodes/{id}/build/runs/{runId}/events/ack` `{through}` | AcknowledgeEvents |
| `POST /nodes/{id}/build/runs/{runId}/cancel` | Cancel |
| `GET /nodes/{id}/build/runs/{runId}/artifacts/{name}` | FetchArtifact (streamed) |

Errors from the server itself: 400 `invalid_request`; 404 `node_not_found`; 409 `node_unavailable`,
`build_runtime_unavailable`, `build_runtime_ambiguous`, `secure_node_link_required`; 502 `build_forward_<code>` or
`build_node_unreachable`; 504 `build_node_timeout`. A node refusal keeps its own status and body. A failure while streaming an
artefact aborts the connection short of its `Content-Length`.
