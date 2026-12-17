# Transfer ownership: the node-link contract (`leaf.transfer.v1`)

Slice 1a, RedCompute side. This document is the interface the RedLeaf transfer orchestrator (`Services/LeafTransfer/`)
codes against: how the kernel arms a transfer, drives the target node's **TransferHost** through RedCompute, installs a
receiver RedLeaf on the target, and reaches that receiver's Leaf Move setup API over the encrypted node link.

Model (owner decision): pair the new machine as a Leaf Node, then *Transfer ownership* to it; it becomes node zero and the
old server stays on as an ordinary node. The bulk data still travels through the off-site restic repository; the link
carries documents, credentials, the setup code and progress. The offline window (capture, stage-final, grant, promote)
does **not** go over this link (it ends in the stopped source's RedCompute); it is slice 1b's launcher helper over HTTPS.

Code: `src/RedCompute.NodeLink/Transfer/LeafTransferProtocol.cs` (shared contract),
`src/RedCompute.Node/Transfer/` (node), `src/RedCompute.App/Services/Nodes/NodeTransferRoutes.cs` and
`NodeTransferArming.cs` (RedCompute). Tests: `tests/RedCompute.NodeLink.Tests/LeafTransferLinkTests.cs`,
`tests/RedCompute.Node.Tests/LeafTransferHostTests.cs`, `tests/RedCompute.App.Tests/NodeTransferRouteTests.cs`.

## 1. Gating

`leaf.transfer.v1` is negotiated on a link only when **both** sides list it at the hello.

| Side | Lists `leaf.transfer.v1` when |
|---|---|
| Node (leaf-node) | its owner allowed it locally **and** the pairing is pinned (the link is Noise-encrypted to the server key). |
| Server (RedCompute NodeHub) | the kernel armed a transfer for **that node** (a live lease). Other nodes are never offered it. |

* **Owner permission** is local only: `leaf-node install --allow-leaf-transfer` records it in `<node data>/leaf-transfer.json`,
  `leaf-node install --disallow-leaf-transfer` withdraws it, an install with neither flag keeps the last answer (an
  upgrade never changes it), both flags is a usage error. `leaf-node status` shows it. Nothing on the link can change
  it. The node re-reads it on every method and forward, so a withdrawal refuses at once (`transfer_not_allowed`) even on
  a link that negotiated the feature; the next hello drops it.
* **Arming** is a lease the kernel sets through `PUT /nodes/internal/transfer/arm`. Arming or disarming a node ends that
  node's link session only (close 4012 *renegotiate*, no resumption); the node redials at once and negotiates what is
  offered now. Leases are kept in memory: a RedCompute restart disarms every node (re-arm when a call answers
  `transfer_not_armed`). A lease ends by itself at `expiresAt` unless renewed.
* Every method and the forward also require the session's Noise peer key (an encrypted link). RedCompute additionally
  requires the node's kernel record to mark the link `linkE2e: required`.

## 2. RedCompute routes (the kernel's interface)

All routes: `service:redleaf` identity only, from a direct loopback peer with no forwarding header (same rule as the
asset routes, `NodeHub.RefusePeer`). They are mapped on the app, hidden from `/discover` and OpenAPI, and the kernel's
public `/compute` proxy already blocks `/compute/nodes/internal` and below. Every answer carries `Cache-Control: no-store`.
Every refusal is `{"error": "<code>", "message": "<text>"}`; `Retry-After` is set on 503 and 429.

### 2.1 `GET /nodes/internal/transfer/arm`

`200 {"leases": [{"nodeId", "transferId", "armedAt", "expiresAt"}]}` (live leases only).

### 2.2 `PUT /nodes/internal/transfer/arm`

Body (exactly these members; anything else is `400 invalid_request`):

```json
{ "nodeId": "node_<26-char ULID>", "transferId": "<1-64 of A-Z a-z 0-9 _ ->", "armed": true, "leaseSeconds": 900 }
```

* `armed: true` arms, or renews the same `transferId`'s lease (no renegotiation on a renewal). `leaseSeconds` 60 to 3600,
  default 900.
* `armed: false` disarms (idempotent; disarming a node that is not armed answers 200).
* The answer waits up to 10 s for the node to relink, then reports what the link negotiated:

```json
{ "nodeId": "...", "transferId": "...", "armed": true, "expiresAt": "2026-12-17T20:15:00+00:00",
  "link": { "attached": true, "encrypted": true, "negotiated": true } }
```

`link.negotiated: false` with `armed: true` means the node did not list the feature: its owner has not allowed transfers,
its leaf-node is older, or its pairing is not pinned. The orchestrator must not continue.

| Status | `error` | When |
|---|---|---|
| 400 | `invalid_request` | body malformed or outside the grammar |
| 403 | `service_only` / NodeHub peer code | not the kernel, not loopback, or forwarded |
| 404 | `node_not_found` | unknown id, or node zero |
| 409 | `node_revoked` | arming a revoked node |
| 409 | `transfer_already_armed` | the node holds a live lease for another `transferId` |

### 2.3 Node routes: common refusals

`/nodes/internal/transfer/{nodeId}/...` checks, in this order, before anything reaches the node:

| Status | `error` | Meaning |
|---|---|---|
| 403 | `service_only` (or the peer code) | caller rule |
| 404 | `node_not_found` | unknown, malformed or node-zero id |
| 409 | `node_revoked` | revoked |
| 409 | `node_not_confirmed` | the owner has not confirmed the node |
| 409 | `transfer_not_armed` | no live lease for this node |
| 503 | `node_offline` | no attached link (`Retry-After: 5`) |
| 409 | `link_not_encrypted` | the link is not end-to-end encrypted |
| 409 | `feature_not_negotiated` | the link did not negotiate `leaf.transfer.v1` (owner permission, old agent) |

Errors the node returns from a method map as: `400` `invalid_params`, `installer_not_official`; `422`
`transfer_unsupported_os`; `409` `transfer_not_allowed`, `link_not_encrypted`, `transfer_busy`, `receiver_newer`,
`receiver_conflict`, `receiver_not_prepared`, `receiver_setup_code_unavailable`, `method_not_allowed`; `503 node_offline`
when the link drops; `504 node_timeout` when the node does not answer in time; anything else `502` with the node's code.

### 2.4 `POST /nodes/internal/transfer/{nodeId}/describe`

Body ignored. Answers the node's `transfer.describe` result (section 3.1) verbatim. Timeout 30 s.

### 2.5 `POST /nodes/internal/transfer/{nodeId}/prepare-receiver`

Body: exactly the `transfer.prepare-receiver` parameters (section 3.2), checked here first (400 `invalid_request`, or
400 `installer_not_official` for a URL that is not an official installer). Answers the node's first progress
(section 3.5) at once (200); the installation continues on the node. Poll `status` for the end.

### 2.6 `GET /nodes/internal/transfer/{nodeId}/status?after=<sequence>&waitSeconds=<0..60>`

Long poll. Returns once a progress with `sequence > after` was pushed by the node, or when `waitSeconds` passes
(default 0: at once). Then asks the node (`transfer.status`) for the authoritative state:

```json
{ "nodeId": "...", "source": "node", "operation": { ...progress... } }
```

`source: "pushed"` means the node could not answer and `operation` is the last pushed progress. `operation: null` means
the node has run no operation since its agent started (an agent restart forgets an operation in flight; check
`describe` and start again). Unknown query members or `waitSeconds > 60` are `400 invalid_request`.

### 2.7 `POST /nodes/internal/transfer/{nodeId}/receiver/setup-code`

Body ignored. Answers the receiver's one-time setup code (section 3.4) so nobody types it. Timeout 5 min (the receiver
may first bootstrap its managed database). RedCompute never logs it; treat the answer as a credential.

### 2.8 `POST /nodes/internal/transfer/{nodeId}/receiver/restore`

The receiver RedLeaf's `POST /api/setup/leaf-move/restore`, body forwarded byte for byte.

* Body: one JSON object of at most 1 MiB (RedLeaf's `LeafMoveContract.MaxRequestBytes`), its top-level `operation` one
  of **`stage`**, **`status`**, **`cancel`**. Any other operation (`promote`, `stage-final`, `adoption-*`), a repeated
  or non-string `operation`, or a body that is not one JSON object: `400 transfer_operation_not_allowed`, nothing sent.
  Larger: `413 body_too_large`. The node checks the operation again before it forwards.
* The body carries what RedLeaf expects, unchanged: `setupCode` (from 2.7), `source` (the signed manifest and
  `repositoryCredentials`), `cutover`, `sourceAbort`… The node sends it to `http://127.0.0.1:18804` as a plain loopback
  request (no `Origin`, no `Sec-Fetch-*`, no forwarding header), which RedLeaf's local-setup rule
  (`SetupEndpoints.IsTrustedLocalSetupRequest`) accepts, so repository credentials over loopback HTTP are allowed.
* Answer: **the receiver's own** status code and body (`content-type`, `cache-control`, `retry-after` carried back;
  nothing else). E.g. `202` with the stage state, `409 fresh_install_required`, `422 setup_code_invalid`,
  `409 restore_busy`. Read RedLeaf's `LeafMoveEndpoints` for those.
* Transport refusals (the receiver was not reached): `409 receiver_not_prepared` (no receiver prepared by this node),
  `409 transfer_not_allowed`, `502 receiver_unreachable` (nothing answers on the receiver port), `429
  transfer_forward_busy`, `503 node_offline`, `504 receiver_timeout`, `502 <forward code>` otherwise. A response cut
  short after its head aborts the HTTP response.

### 2.9 `POST /nodes/internal/transfer/{nodeId}/receiver/warm-assets-catalogue`

The receiver's `POST /api/setup/leaf-move/warm-assets-catalogue`, streamed.

* Requires `Content-Length` (`411 length_required` otherwise), at most 512 MiB (RedLeaf's
  `MaxAdoptionCatalogueBytes`; `413 body_too_large`). Send the setup code in `X-Leaf-Setup-Code`; it is forwarded, and
  `Content-Type`. No other header reaches the receiver.
* Answer: the receiver's own (`204` on success). Budget 60 s + 2 s per MiB.

## 3. Link methods (node side, for reference and for other servers)

Requests on the control channel, only on a link that negotiated `leaf.transfer.v1` (otherwise `method_not_allowed`).
Each first checks the encrypted link (`link_not_encrypted`) and the owner's permission (`transfer_not_allowed`).

### 3.1 `transfer.describe` → 

```json
{ "os": "linux|windows|other", "arch": "x64|arm64|…", "agentVersion": "1.2.3",
  "receiver": { "supported": true, "port": 18804, "freeBytes": 123, "totalBytes": 456,
                "installed": false, "version": null, "preparedByNode": false, "conflict": null,
                "running": true, "setupState": "needs_admin" },
  "operation": null }
```

* `supported`: Linux x86-64 (the only receiver slice 1a installs).
* `freeBytes`/`totalBytes`: the volume holding the receiver's data root (its nearest existing folder). No path is sent.
* `installed`/`version`: a receiver kernel found at the receiver data root (`components[redleaf].active.version` of its
  release selection). `preparedByNode`: leaf-node's marker exists (this node installed it at that version).
* `conflict`: a sentence when another RedLeaf owns this user's `redleaf.service`/`redleaf-server` (section 4), else null.
* `running`/`setupState`: present when a receiver is installed or marked: whether RedLeaf answers `GET /api/setup/status`
  on loopback and its `state` (`setup`, `needs_admin`, `ready`…; `ready` means already claimed).
* `operation`: the latest operation's progress (section 3.5) or null.

### 3.2 `transfer.prepare-receiver`

Parameters, exactly:

```json
{ "version": "1.4.2", "installerUrl": "https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/<tag>/install.sh",
  "installerSha256": "<64 lower-case hex>", "channel": "nightly" }
```

* `version`: the source's product (kernel) version, `major.minor.patch[-pre][+build]`, at most 64 characters.
* `installerUrl`: exactly the official prefix, one release tag (`[A-Za-z0-9][A-Za-z0-9._-]{0,127}`, no `..`), then
  `/install.sh`; no query, no fragment. The node refuses anything else (`installer_not_official`), so the server can only
  choose *which official release*, never what code runs.
* `installerSha256`: the SHA-256 the server checked against the signed release; the node checks the downloaded bytes
  against it before running anything.
* `channel` (optional, default `nightly`): `nightly` or `stable`, the channel the installer follows (the source's).

Synchronous refusals (RPC error, nothing downloaded): `invalid_params`, `installer_not_official`,
`transfer_unsupported_os` (not Linux x86-64), `transfer_busy` (another preparation in flight; the *same* parameters
again return the running operation instead), `receiver_conflict` (another RedLeaf for this user, or a data-root path
the installer cannot render), `receiver_newer` (the installed receiver is newer than `version`: never downgraded).

Otherwise it answers the operation's first progress (`state: running`, `phase: checking`), or, when the receiver is
already installed at exactly `version` and marked by this node, a terminal `succeeded`/`ready` at once.

Steps (each a progress event): `checking` (nothing else on 127.0.0.1:18804 unless it is this user's receiver;
a marked receiver already claimed, `setupState: ready`, fails `receiver_conflict`) → `downloading` (HTTPS only, at most
1 MiB) → `verifying` (SHA-256) → `installing` (`/bin/sh install.sh --server` from a private 0700 folder, with
`HOME=<user home>`, `XDG_DATA_HOME=<receiver data root>`, `REDLEAF_QUIET_SETUP_CODE=1`, `REDLEAF_CHANNEL` for stable,
and every feed/trust/proxy override variable removed; the launcher it downloads verifies the signed feed with its
built-in trust) → `confirming` (the installed kernel version must equal `version`) → `ready` (marker written).

Asynchronous failures (progress `state: failed`, `error`): `installer_unavailable`, `installer_sha256_mismatch`
(nothing was run), `receiver_install_failed` (the message carries the installer's last lines, setup codes scrubbed),
`receiver_version_mismatch` (`installedVersion` says what the channel installed: the official installer installs its
channel's current release, so a source behind its channel cannot be matched; the orchestrator reports
`target_release_unavailable`), `receiver_conflict`, `transfer_cancelled` (owner's kill-all, agent stop).

### 3.3 `transfer.status` → `{ "operation": <progress> | null }`

### 3.4 `transfer.receiver-setup-code` → `{ "setupCode": "XXXX-XXXX-XXXX-XXXX", "issuedAt": "...", "expiresAt": "..." }`

Runs the receiver's `redleaf-server setup-code` helper (issues a code if none is current), then reads
`<receiver data root>/RedLeaf/setup-code.txt` (owner-only, 24 h lifetime). `receiver_not_prepared` without the marker;
`receiver_setup_code_unavailable` when no current code exists (already claimed, not ready). Audited as *answered*, never
logged.

### 3.5 Progress: `transfer.progress` notification (node → server) and the `operation` objects above

```json
{ "operationId": "<32 hex>", "operation": "prepare-receiver", "state": "running|succeeded|failed",
  "phase": "checking|downloading|verifying|installing|confirming|ready", "version": "1.4.2",
  "sequence": 7, "at": "2026-12-17T19:59:00.0000000+00:00",
  "error": "installer_sha256_mismatch", "message": "...", "bytesDone": 0, "bytesTotal": 0, "installedVersion": "1.4.3" }
```

`error`, `message`, `bytes*`, `installedVersion` appear only when set. A failed progress keeps the phase it failed in.
`sequence` grows with every change, across operations, for the life of the agent (it restarts at 1 with the agent).
Notifications are best effort; `transfer.status` is the truth. RedCompute keeps the last one per node (the long poll).

### 3.6 The `transfer.http` forward

Channel class `transfer.http` (priority 2, autotuned window), the Phase 4 `port` protocol unchanged (strict OPEN meta,
response head, `{bytes, sha256}` trailers) under `leaf.transfer.v1`, HTTP only. Runtime id `leaf-receiver`. The node
accepts `POST` without a query to exactly `/api/setup/leaf-move/restore` (≤ 1 MiB; top-level operation `stage`,
`status` or `cancel`, else reset `transfer_operation_not_allowed` before the receiver is called) and
`/api/setup/leaf-move/warm-assets-catalogue` (≤ 512 MiB), only with a prepared receiver (`receiver_not_prepared`). Other
paths, methods or queries: `route_not_allowed`; another runtime: `runtime_unknown`. At most 4 exchanges at a time.
Request headers carried: `content-type`, `accept`, `x-leaf-setup-code`. Response headers carried: `content-type`,
`cache-control`, `retry-after`. The receiver is reached on `http://127.0.0.1:18804`, no proxy, no redirects.

## 4. The receiver on the target

* Linux x86-64 only in slice 1a. Installed per user, beside leaf-node, from the official signed installer, in server
  mode (a `redleaf.service` systemd user unit; the installer requires lingering for the user, FUSE 3, fontconfig and
  python3, and fails with its own message otherwise).
* Separate data root: `$XDG_DATA_HOME/leaf-node-receiver` (RedLeaf's state in `RedLeaf/`, its components in
  `RedLeaf-Suite/`). It is outside every folder leaf-node owns, so uninstalling leaf-node never removes a receiver that
  became node zero. Marker: `leaf-node-receiver.json` there (`version`, `installerSha256`, `channel`, `preparedAt`).
* The installer writes `~/.config/systemd/user/redleaf.service` and `~/.local/libexec/redleaf-server`, which embeds the
  data root it was rendered for. When those exist for another data root, the node refuses (`receiver_conflict`) rather
  than let the installer take another RedLeaf's service over. Consequence for going back (slice 2): a machine whose old
  RedLeaf is still installed for the same user cannot receive a new one until that installation is removed or a
  separate unit name exists.
* The receiver listens on 127.0.0.1:18804 (the kernel's fixed port; the installer's setup-code helper also assumes it).
  Anything else answering there fails `checking` with `receiver_conflict`.

## 5. Logging and secrets

Never logged or audited by the node or by RedCompute: request and response bodies, the setup code (answer of 3.4,
`setupCode` member, `X-Leaf-Setup-Code` header), `repositoryCredentials` and any other body member. A forwarded exchange
leaves one node log line `receiver restore operation=stage requestBytes=N status=202 outcome=forwarded` (the operation
only when it is one the proxy forwards), one node audit line (path, outcome, method, status, byte counts) and one
RedCompute log line `[NodeTransfer] <node> receiver restore operation=stage answered 202`. Installer output reaches the
server only through a failure message, with setup-code-shaped tokens replaced by `[redacted]`.

## 6. A transfer's slice-1a calls, in order (orchestrator sketch)

1. `PUT …/arm {armed: true}`; require `link.negotiated`. Renew the lease well before `expiresAt` while the transfer runs.
2. `POST …/describe`: require `receiver.supported`, enough `freeBytes`, `conflict: null`; a `receiver.version` newer
   than the source's means stop.
3. `POST …/prepare-receiver` with the source's version, the release's `install.sh` URL and its SHA-256 from the signed
   feed; then `GET …/status?after=<sequence>&waitSeconds=50` until `state` is terminal. `receiver_version_mismatch` →
   `target_release_unavailable`.
4. `POST …/receiver/setup-code`.
5. `POST …/receiver/restore {operation: "stage", setupCode, source: {...}, cutover: true}`; then `status` operations
   until staged; `POST …/receiver/warm-assets-catalogue` with `X-Leaf-Setup-Code` when warming assets.
6. On abort before the grant: `POST …/receiver/restore {operation: "cancel", setupCode, sourceAbort: …}`.
7. `PUT …/arm {armed: false}` when the link part ends (the offline window does not use the link).
