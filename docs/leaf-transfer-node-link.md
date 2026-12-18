# Transfer ownership: the node-link contract (`leaf.transfer.v1`)

Slices 1a and 1b, RedCompute side. This document is the interface the RedLeaf transfer orchestrator (`Services/LeafTransfer/`)
codes against: how the kernel arms a transfer, drives the target node's **TransferHost** through RedCompute, installs a
receiver RedLeaf on the target, and reaches that receiver's Leaf Move setup API over the encrypted node link. Slice 1b
(sections 7 to 10) adds the target's public HTTPS name, the kernel's handle on the source PC's own leaf-node, the source
PC's pairing by key proof once the target is promoted, the target's retirement as a node, and what the old server serves
the new one afterwards.

Model (owner decision): pair the new machine as a Leaf Node, then *Transfer ownership* to it; it becomes node zero and the
old server stays on as an ordinary node. The bulk data still travels through the off-site restic repository; the link
carries documents, credentials, the setup code and progress. The offline window (capture, stage-final, grant, promote)
does **not** go over this link (it ends in the stopped source's RedCompute); it is slice 1b's launcher helper over HTTPS.

Code: `src/RedCompute.NodeLink/Transfer/LeafTransferProtocol.cs` (shared contract),
`src/RedCompute.Node/Transfer/` (node), `src/RedCompute.App/Services/Nodes/NodeTransferRoutes.cs` and
`NodeTransferArming.cs` (RedCompute). Tests: `tests/RedCompute.NodeLink.Tests/LeafTransferLinkTests.cs`,
`tests/RedCompute.Node.Tests/LeafTransferHostTests.cs`, `tests/RedCompute.App.Tests/NodeTransferRouteTests.cs`.
Slice 1b: `src/RedCompute.NodeLink/Local/LocalNodeControl.cs`, `src/RedCompute.Node/Transfer/LocalTransferControl.cs`,
`NodePublicOrigin.cs`, `src/RedCompute.Node/Pairing/NodeServerClient.Adoption.cs`, `NodeCommands.MoveAdoption.cs`,
`src/RedCompute.App/Services/Nodes/LocalNodeRoutes.cs` and `NodeRuntimeReportRoutes.cs`; tests
`tests/RedCompute.Node.Tests/SourcePcAdoptionTests.cs` and `tests/RedCompute.App.Tests/LocalNodeRouteTests.cs`.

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
                "running": true, "setupState": "needs_admin", "state": "running",
                "missingPackages": [ { "library": "libfontconfig.so.1", "apt": "libfontconfig1",
                                       "dnf": "fontconfig", "pacman": "fontconfig" } ] },
  "publicOrigin": "https://leaf.example.com",
  "operation": null }
```

* `supported`: Linux x86-64 (the only receiver slice 1a installs).
* `freeBytes`/`totalBytes`: the volume holding the receiver's data root (its nearest existing folder). No path is sent.
* `installed`/`version`: a receiver kernel found at the receiver data root (`components[redleaf].active.version` of its
  release selection). `preparedByNode`: leaf-node's marker exists (this node installed it at that version).
* `conflict`: a sentence when another RedLeaf owns this user's `redleaf.service`/`redleaf-server` (section 4), else null.
* `missingPackages` (W10): one `{library, apt, dnf, pacman}` entry per prerequisite of RedLeaf's official Linux installer
  that this machine lacks, checked locally without privileges the way `install.sh` checks them: `fusermount3` (with
  `/dev/fuse`; packages `fuse3`), the tools `tar`, `sha256sum` (`coreutils`), `python3` (pacman: `python`) and `mktemp`
  (`coreutils`), and `libfontconfig.so.1` asked of the dynamic loader (apt `libfontconfig1`, dnf and pacman
  `fontconfig`). `library` names the tool or library. An empty array means nothing is missing. The member is absent when
  `supported` is false and on nodes that predate it: an orchestrator treats absence as "unknown", never as a refusal.
  The orchestrator refuses before `prepare-receiver` when it is non-empty (`target_missing_packages`), because the
  installer would die on the first missing item after the node was touched.
* `running`/`setupState`: present when a receiver is installed or marked: whether RedLeaf answers `GET /api/setup/status`
  on loopback and its `state` (`setup`, `needs_admin`, `ready`…; `ready` means already claimed).
* `state` (W13): `absent` (no receiver installed or marked), `running` (RedLeaf answers on loopback) or `stopped`
  (installed, not answering: leaf-node stopped it when the transfer ended unpromoted, section 4.2, or the owner did).
  Absent on nodes that predate it; read `running` there.
* `publicOrigin` (slice 1b): the HTTPS origin the owner set up for this machine with `--domain` (section 4.1), or null.
  The orchestrator prefills the new server's public address from it; it is the owner's local record, not a check that
  the name still points here.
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
built-in trust; with a recorded public origin, also `REDLEAF_PUBLIC_ORIGIN`, section 4.1) → `confirming` (the installed kernel version must equal `version`) → `ready` (marker written).

Asynchronous failures (progress `state: failed`, `error`): `installer_unavailable`, `installer_sha256_mismatch`
(nothing was run), `receiver_install_failed` (the message carries the installer's last lines, setup codes scrubbed),
`receiver_version_mismatch` (`installedVersion` says what the channel installed: the official installer installs its
channel's current release, so a source behind its channel cannot be matched; the orchestrator reports
`target_release_unavailable`), `receiver_conflict`, `transfer_cancelled` (owner's kill-all, agent stop).

A failed preparation puts the node back as it found it (W10): once the installer was started and no receiver is installed
(no readable version, no `redleaf.service`, no marker), the node removes the receiver data folder when this attempt
created it or it held nothing before (otherwise only what the attempt added), and the
`20-redleaf-public-origin.conf` drop-in when this attempt wrote it (with its folder, if it created that too). A receiver
that was already installed, or a drop-in or folder that was there before, is never touched.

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

### 4.2 A receiver that did not become the server is stopped (W13)

A receiver that is not promoted must not keep running: it is a fresh, unclaimed RedLeaf (`needs_admin`), reachable
through the public name, holding the default ports and a managed PostgreSQL. leaf-node therefore **stops and disables**
`redleaf.service` (`systemctl --user disable --now`; the installed files, marker and data stay) when the transfer ends
without a promotion. It notices that by:

* **disarm**: a new link session that does not list `leaf.transfer.v1` (the kernel disarmed the node, its arm lease ran
  out or was lost with a restart of the server, or the owner withdrew the permission). An unarmed session is **not** a
  disarm at once (W15): forwards and an operation in flight end immediately, but the stop waits a grace
  (`TransferHostOptions.DisarmGrace`, **5 minutes**) and is dropped if any later session lists the feature again. 5 minutes
  because the source re-armed 23 s after its restart in the M4 run, a kernel restart or an offline window is shorter than
  that, a fresh unclaimed receiver left running that long is harmless, and it stays under the arm lease (default 15
  minutes) so a transfer that really ended is still cleaned up. A second unarmed session does not extend the deadline. A
  dropped link without a new session never stops anything. At start, a node whose permission is withdrawn stops at once
  (the owner's local, explicit act), as does kill-all;
* **cancel**: a forwarded restore `cancel` the receiver answered with a 2xx, stopped once that answer has gone out (a
  refused cancel, such as 409 past the grant, stops nothing);
* **kill-all** by the owner.

It only ever touches the unit this node installed: the node's marker exists, `redleaf.service` exists and its
`redleaf-server` entry was rendered for the receiver's data folder (never another RedLeaf's service, section 4).

**Invariant (RedLeaf's cancel cleanup, W17, relies on it): leaf-node only ever stops an unpromoted receiver.** No path,
immediate or after the grace, skips the checks below.

**Promoted is never stopped, and the node decides from the receiver's own state, not from the source.** It stops only
when all of these hold, and in any doubt it does nothing and logs why: the receiver answers `GET /api/setup/status` as
a RedLeaf whose state is `setup` or `needs_admin` (not `ready`, i.e. not claimed); there is no `.leaf-move-return`
journal; there is no `<receiver data root>/.leaf-move` folder at all, or its Leaf Move journal is present and in
`staging`, `ready`, `failed` or `cancelled` with `cutover.accepted` not true and no `cutover.acceptedGrant`.

The journal is **`<receiver data root>/.leaf-move/offsite-staging/restore.json`** (W15). RedLeaf's `LeafMoveJournal`
builds an `OffsiteStaging` over `<data root>/.leaf-move` (its *backups directory*), whose root is that folder's
`offsite-staging` (`OffsiteStaging.FolderName`), and writes `restore.json` there; a hand-back uses the same layout under
`.leaf-move-return`. (Earlier versions of this node read `.leaf-move/restore.json`, which RedLeaf never writes, so the
journal guard never ran and only the setup state protected the receiver.) A `.leaf-move` folder **without** that journal
is not "fresh": some Leaf Move activity happened and its state cannot be read, so the node leaves the receiver and logs
why. A journal in `armed`, `applying`, `applied`, `quiet`, `rolling_back` or `discarding_portable`, an accepted writer
grant, a claimed receiver, an unreadable journal, or a receiver that does not answer all mean "leave it". The setup state
is a second, independent guard: only `setup` and `needs_admin` read as unclaimed; `starting`, `migrating`, `relocating`,
`recovery`, `ready` and an unknown or unanswered state all mean "leave it", which covers a receiver that is applying,
quiet-starting or just promoted. The retirement of this node on promotion (section 9) never stops it. A stop is
idempotent, audited (`receiver-stop`) and logged.

**Can a disarm fire after the grant?** Yes. The arm is a lease (`NodeTransferArming`, 1 minute to 1 hour, default 15
minutes) that only the kernel renews, and in the offline window the source kernel is stopped, so nobody renews it: it
expires on the RedCompute server, the node's link renegotiates without `leaf.transfer.v1`, and the node runs
`StopUnpromotedReceiverAsync` while the receiver may be applying or accepting the grant. Nothing in the disarm path knows
the source's progress, so the guard above is the only protection; it must (and, with the journal read at the real path,
does) refuse for every journal state from `armed` on and for any accepted grant, and the setup state refuses for the
states the receiver reports meanwhile.

The next `transfer.prepare-receiver` of the same version finds the receiver installed: it enables and starts the unit
again (`enable --now`), waits until it answers (up to 3 minutes), and answers `succeeded`/`ready` without downloading
or installing anything. If a link goes down without a session starting, nothing is stopped: a dropped link is not a
disarm.

### 4.1 The public HTTPS name (`--domain`, slice 1b)

A target that will serve the Leaf on the internet gets its name when leaf-node is installed, with the same result as
RedLeaf's `scripts/releases/linux/provision-server.sh`:

```sh
curl -fsSL <leaf-node-install.sh> | sh -s -- --allow-leaf-transfer --domain leaf.example.com
```

* `leaf-node-install.sh --domain <host>`: Ubuntu or Debian only; checks the name with provision-server's hostname rule,
  that it resolves (`getent ahosts`) and only to this machine's addresses (`ip`), and that `sudo` exists, **before**
  anything is installed. It implies `--keep-running-when-logged-out` (lingering: the receiver is a user service). After
  leaf-node is installed, one `sudo sh -s` step installs Caddy (masked during the apt install so it never serves the
  stock page), writes provision-server's managed `/etc/caddy/Caddyfile` (its marker line `# Managed by RedLeaf server
  provisioning.`, then `<host> { reverse_proxy 127.0.0.1:18804 }` stripping `Cf-*`, `Forwarded`, `X-Original-For` and
  `X-Original-Proto`, so that script's `--repair-public-origin` still recognizes it), refuses a Caddyfile without that
  marker or naming another host, validates it, enables Caddy and reloads it when the file changed, opens 80 and 443 only
  when ufw is already active (never enables ufw) and waits up to a minute until `https://<host>/` (resolved to
  127.0.0.1) answers over a trusted certificate; any HTTP status counts, since nothing listens behind it yet. A failure there leaves leaf-node installed and
  says what to fix; running it again is safe.
* `leaf-node-install.sh --allow-leaf-transfer` (with or without `--domain`; W10): after leaf-node is installed, installs
  what RedLeaf's installer needs and the machine lacks (the `missingPackages` list: FUSE 3, tar, coreutils, python3,
  libfontconfig) through apt, dnf or pacman, in one `sudo sh -c` (it asks for the password; sudo is used for that step
  only). It never fails the node install: with no supported package manager, no sudo, or a declined or failed install, it
  prints what is missing and the command to run (`sudo apt install …`; all three families when no package manager is
  found), and `transfer.describe` keeps reporting the gap, so the transfer is refused before it starts.
* `leaf-node install --keep-running-when-logged-out` (implied by `--domain`): lingering is `loginctl enable-linger`; when
  that is refused unprivileged ("Interactive authentication required" on a server without a polkit agent) it is run again
  as `sudo loginctl enable-linger <user>` on the owner's terminal. If that fails too, the install keeps leaf-node
  installed but prints, and logs, that lingering is not enabled with the exact command, because the node would stop at logout.
* `leaf-node install --domain <host>` (the installer passes it on) records `<node data>/public-origin.json`
  `{domain, origin: "https://<host>", recordedAt}`; `--no-domain` forgets it; neither keeps it. A malformed name is a
  usage error before anything changes. The install prints the public address.
* `transfer.prepare-receiver` then writes `~/.config/systemd/user/redleaf.service.d/20-redleaf-public-origin.conf`
  (`[Service]` / `Environment=REDLEAF_PUBLIC_ORIGIN=https://<host>`, the drop-in provision-server writes) and passes the
  same variable to the installer, so the receiver knows its public origin from its first start.
* Windows and other Linux distributions: no `--domain`; `publicOrigin` stays null and the orchestrator asks the owner.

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

Slice 1b adds, on the **source** (its own leaf-node, section 7): `GET /nodes/internal/local-node/adoption` early, to know
whether this PC can keep its files for the new server; before the fence, `POST …/adoption-key` with the receiver's
origin, which also hands the agent what this machine runs as node zero (section 10.1). The custody runs **inside the
offline window**, after the final capture, because the challenge it seals only exists then: the kernel starts it on the
agent's control channel (`local-adoption-custody-start`, RedCompute's `POST …/prepare-adoption` being the same call) and
follows it until the custody document is ready, which goes to the receiver. On abort before the grant:
`POST …/discard-adoption`. After the
promotion nothing is called: the source PC's agent pairs by key proof by itself (section 8). On the **target**, once its
receiver is promoted, the new kernel calls its own `POST /nodes/internal/local-node/retire` (section 9). Then
`GET /nodes/internal/node-runtimes/{nodeId}` says what the old server serves (section 10).

## 7. The kernel's handle on this machine's leaf-node (slice 1b)

The source PC is node zero, not a remote node: there is no node link to it. RedCompute reaches the leaf-node agent of its
own OS user over the agent's **local control channel**, as the owner's `leaf-node` CLI does
(`LocalNodeControl`): the same-user named pipe `leaf-node-<user SID>` on Windows, the socket
`$XDG_RUNTIME_DIR/leaf-node.sock` (else `$XDG_STATE_HOME/leaf-node/leaf-node.sock`, else
`~/.local/state/leaf-node/leaf-node.sock`) on Linux; with `LEAF_NODE_HOME` set, `<home>/run/leaf-node.sock` and a pipe name
suffixed with a hash of the home. One JSON line each way. Going through the agent rather than spawning `leaf-node` keeps
leaf-node's own paths: the receiver's `redleaf-server` sets `XDG_DATA_HOME` to the receiver root, which would send a child
CLI to the wrong data folder.

Routes, all under `/nodes/internal/local-node`, with the caller rule of section 2 (`service:redleaf`, direct loopback,
no forwarding header), `Cache-Control: no-store`, hidden from `/discover`. Bodies: exactly the members named (a trailing
`?` is optional), strings unless said, at most 16 KiB; anything else `400 invalid_request`.

| Route | Body | Answer | Control verb |
|---|---|---|---|
| `GET /adoption` | | `{supported, code, message, keyStore, fileKeyOnly, paired, pending, agentVersion, os}` | `local-adoption-describe` |
| `POST /adoption-key` | `{receiverOrigin, allowFileKey?: bool}` | `{publicKey, fingerprint, keyStore, receiverOrigin, created, carried}` | `local-adoption-key`, then `local-adoption-runtimes` |
| `POST /prepare-adoption` | `{challengePath, receiverFingerprint, folder, inventoryPath, quotaBytes?: int > 0}` | `202 {operation}` | `local-adoption-custody-start` |
| `GET /prepare-adoption` | | `{operation}` | `local-adoption-custody-status` |
| `POST /discard-adoption` | `{receiverOrigin}` | `{discarded}` | `local-adoption-discard` |
| `POST /retire` | `{nodeId, leafInstallId}` | `{nodeId, retired, already}` | `local-retire` |

* `adoption`: `supported` false with `code`/`message` when this PC cannot keep its files (no usable key store);
  `keyStore` is where the adoption key would live (`cng`, `secret-service`, `file`); `fileKeyOnly` true when only a
  0600 file is available (a headless Linux server without a Secret Service), in which case the kernel decides and passes
  `allowFileKey: true` (the CLI's `--allow-file-key`); `paired` true refuses an adoption (this PC is already a node);
  `pending` is null or `{receiverOrigin, nodeId, receiverInstallId, custodySealed, warmSealed, carriedRuntimes}`
  (`carriedRuntimes`: the ids of the runtimes section 10.1 will register).
* `adoption-key` is `leaf-node storage adoption-key --server <receiverOrigin> [--allow-file-key]`: the key is created and
  kept in the store at once (section 8 depends on it surviving). Calling it again for the same origin answers the same key
  (`created: false`). Once the key exists, RedCompute hands the agent what this machine runs as node zero (section 10.1,
  control verb `local-adoption-runtimes`); this is the call before the fence that carries it. `carried` is
  `{runtimes: [ids], sessions: [providers] | null}`, what the agent will register at the pairing, or null when nothing
  was carried (an agent that refuses or does not know the verb: the key is still given, and the owner registers the
  runtimes by hand).
* `prepare-adoption` is `leaf-node storage prepare-adoption`: the paths are files the kernel wrote on this machine (the
  receiver's challenge, the inventory) and the original asset folder; `receiverFingerprint` is the receiver's key
  fingerprint from the challenge. It hashes every original file (hours for a large Leaf), so it starts and answers
  `202 {operation: {operationId, receiverOrigin, state: "running"}}`; `GET` follows it: `state` `running`, `succeeded`
  with `document` (the custody document as the JSON object it is, for the receiver), or `failed` with `error` and
  `message`. The same parameters while it runs join it; other parameters are `409 adoption_busy`. The operation lives in
  the agent's memory: an agent restart forgets it (start again; the sealed state on disk is kept). On success the agent
  reloads, which arms section 8. It runs inside the offline window (section 6), so the kernel may send
  `local-adoption-custody-start` to the agent itself rather than through this route. Through this route RedCompute hands
  the agent the node zero plan again first (the latest wins); straight to the agent, the plan recorded at `adoption-key`
  stays, or the kernel adds `runtimes` (and `sessions`) to `local-adoption-custody-start`, which records them first as
  `local-adoption-runtimes` would (a bad plan is refused before anything is hashed) and answers them as `carried`.
* `discard-adoption` forgets the pending adoption for that origin and deletes the prepared store only when it was never
  enabled, its adopted folder is outside the store, and its own `files/` is empty: the original files are never touched.
* `retire`: section 9.

Refusals: `{error, message}`. `503 local_node_unavailable` (`Retry-After: 5`) when no leaf-node agent runs for this user;
`504 local_node_timeout` when it does not answer (30 s, 90 s for `retire`); `501 local_node_outdated` when the agent does
not know the verb; `400` `invalid_request`, `usage`, `bad_server`; `409` `already_paired`, `adoption_already_prepared`,
`adoption_requires_https`, `no_secret_service`, `adoption_key_missing`, `key_missing`, `asset_adoption_refused`,
`adoption_busy`, `adoption_discard_refused`, `not_paired`, `node_mismatch`, `install_id_mismatch`, `receiver_not_prepared`;
anything else `502` with the agent's code. Only the verb and its outcome are logged, never a path or a document.

## 8. The source PC pairs by key proof (slice 1b)

Before 1b the source PC became a node of the moved Leaf only with a pairing code a person created on the new server
(`leaf-node pair --adopt-source-pc --code …`). With the receiver holding the PC's key (its custody document) and the
reserved node id, the PC proves itself with that key instead. RedLeaf's side: `LeafMoveAdoptionEnrollment` and
`NodePairing` (workstream 3).

**When.** The agent tries on its own as soon as it is unpaired and holds a sealed adoption (`node.json`
`pendingAdoption` with node id, receiver install id, challenge digest and catalogue digest, and the prepared store's
manifest matching it). It retries a "not yet" answer 15 s, doubling to 60 s, for an hour, then every 10 minutes (a
`Retry-After` longer than that wins); status shows `adopting`. A final refusal stops it (`adoption-refused`, logged and
audited) until the agent reloads (a new custody, a CLI pairing). `leaf-node pair --adopt-source-pc` without `--code` makes
one attempt now.

**Request.** `POST {receiverOrigin}/api/nodes/link/adopt`, `Authorization: LeafNode <assertion>` (the pairing's ES256
assertion: `iss` the reserved node id, `aud` origin + path, 60 s, a fresh `jti`), signed by the **PC key** (the adoption
key of section 7):

```json
{ "contract": "leaf-node-adopt.v1", "nodeId": "node_<26>", "receiverInstallId": "<32 hex>",
  "challengeSha256": "<64 lower hex>", "publicKey": "<SPKI, base64>", "proof": "<base64url P1363>",
  "name": null, "credentialStore": "cng|secret-service|file",
  "machine": { "name", "machineIdHash", "os", "arch", "osDescription", "chassis" },
  "agent": { "version": "1.2.3", "protocol": { "min": 1, "max": 1 } } }
```

`proof` signs, in UTF-8, one item per line joined with `\n` and no trailing newline:
`leaf-node-adopt.v1`, node id, `publicKey` exactly as sent, receiver origin (normalized, no trailing slash), receiver
install id, challenge digest. The server accepts only when the node id is reserved for exactly that key (its SPKI and
fingerprint as the custody document named), the install id is its own, the challenge digest is the one it sealed, and the
receiver has been promoted.

**Answer** (200): the code pairing's answer, `{nodeId, serverOrigin, linkPath, fingerprint, serverInstallId, linkKey}`,
`linkKey` required. The node checks the node id, the install id (it must equal `receiverInstallId`), `serverOrigin`, the
fingerprint of its own key, and the link key; then commits the key under the node id, creates its link key and pins:

**Pin.** `POST {receiverOrigin}/api/nodes/link/adopt/pin`, a fresh assertion, body
`{challengeSha256, fingerprint, keyId, publicKeySha256, proof}`: the server link key's fingerprint and key id from
`linkKey`, `publicKeySha256` the SHA-256 of its 65-byte point in upper-case hex, and `proof` over
`leaf-node-link-pin-adopt.v1`, node id, challenge digest, `publicKeySha256` (same encoding). No code exists to bind, so the
challenge does. The server must accept the same pin again (idempotent): a node that crashed between the two calls repeats
both. Then the node turns on the prepared store for the reserved node, records the pairing (encrypted from the first dial)
and connects.

**Refusals.** `{error, message}` or the `X-Leaf-Node-Error` header. "Not yet", retried: `adoption_pairing_unavailable`
(not promoted, or not ready to pair), `link_key_unavailable`, `kernel_unavailable`, `pairing_failed`, `rate_limited`,
`server_unreachable`, `assertion_replayed`, and any 429, 502, 503 or 504. A `404` without a code is an older Leaf
(`adoption_not_supported`). Everything else is final for this challenge (`adoption_pairing_mismatch`, `link_key_mismatch`,
a mismatch the node found itself). The PC key is never deleted on a failure: it is the adoption's only key.

## 9. The target leaves its node pairing when promoted (slice 1b)

The target was paired as a node of the source's Leaf. Once its receiver is promoted it **is** that Leaf's server, its
node row is retired on the server side, and its leaf-node must not keep dialing as a node. The new kernel calls its own
`POST /nodes/internal/local-node/retire {nodeId, leafInstallId}` (section 7). The agent requires the pairing's node id and
recorded install id to match (`node_mismatch`, `install_id_mismatch`; never a guess) and this node's receiver marker to
exist (`receiver_not_prepared`); then it ends the link, resets every transfer operation (`node_retired`), stops the
runtimes it manages and forgets the pairing locally (`Ended.Reason: "promoted"`; `leaf-node status` says this machine
became its Leaf's server). It **never calls the server** (the row is already retired there, and the server is itself).
Repeating it answers `{retired: true, already: true}`. The receiver, its data root and the asset store's files are untouched.

## 10. What the old server serves the new one (slice 1b)

After the switch the old machine's RedCompute is fenced with its kernel. Its leaf-node is now a node of the moved Leaf
(section 8) and serves what its owner registered as runtimes. The kernel cannot see a remote node's runtimes in
`/nodes` (it sees node zero only), so:

`GET /nodes/internal/node-runtimes/{nodeId}` (caller rule of section 2; `404 node_not_found` for an unknown id or node
zero):

```json
{ "nodeId": "...", "attached": true, "eligible": true, "reason": null,
  "runtimes": [ { "id": "comfy", "kind": "comfyui", "label": "ComfyUI", "status": "running", "reason": null,
                  "serving": true, "managed": "spawn", "capabilities": ["image-gen"] } ],
  "missing": [ { "kind": "tts-local", "setupCommand": "leaf-node runtime add tts-local --attach http://127.0.0.1:<port>" } ] }
```

`serving`: the node is eligible for placement and the runtime enabled and running. `missing` lists the kinds a former
node zero may have run that the node does not report, each with the command its owner runs on that machine (ports and
folders are placeholders; only the owner registers runtimes). RedLeaf shows it after the switch
(`src/RedLeaf.App/Services/LeafMove/LeafMoveAdoptedNode.cs`, workstream 5).

What RedLeaf relies on (its `docs/architecture/leaf-transfer-not-carried.md`, "What a transfer of ownership carries
now"); keep these stable:

* It reads `nodeId`, `attached`, `eligible`, `reason`, `runtimes[].{id, kind, label, status, serving}` and
  `missing[].{kind, setupCommand}`; `managed` and `capabilities` are informative. New members may be added; none of these
  is renamed or removed without a new route.
* It turns a provider placed on the node on only when `attached && eligible` and a runtime of its kind has `serving: true`;
  otherwise it shows the kind as needing setup, with `missing[].setupCommand` (or its own `leaf-node runtime add <kind>
  --attach …` when the kind is not listed).
* Kind names are the node's runtime kinds: `comfyui`, `tts-local`, `stt-local`, `kev-local-quality` (and
  `ai-session.v1`).
* Status codes: `200` the report; `404` (`node_not_found`) or `405` (an older RedCompute without the route) make RedLeaf
  fall back to its own setup steps; `429` and `5xx` are transient (retried at its next quiet start); `403` and anything
  else a refusal.
* Sessions: a former node zero's Claude Code and Codex sessions resume on the node through the ordinary
  `POST /ai-session/sessions/{id}/resume` (10.4). RedLeaf shows a session resumable when the node is `attached &&
  eligible` and lists an `ai-session.v1` runtime with `serving: true` whose `capabilities` include
  `ai-session.resume-carried.v1`; otherwise readable, not continuable.

Inventory, per kind:

| Kind | Works through RemoteRuntimes | Owner's step | Gaps |
|---|---|---|---|
| `comfyui` | yes: carried from node zero (10.1) with its folders and database (10.2), kept up; image and video generation placed on the node | none when carried; else `runtime add comfyui --path … --port 8188 [--output-dir …] [--user-dir …] --keep-running --accept-graphs-run-installed-nodes` | none known |
| `ai-session.v1` | yes: new sessions with a remote `placement.nodeId` start on a managed session worker (`/ai-session/execute` stays 422), and the old zero's Claude Code and Codex sessions resume there (10.4) | none when carried: the adoption provisions the worker (`sessions`, ports from 18820) for node zero's session providers, and leaf-node runs RedCompute's own executable as it and keeps it up. Else `runtime provision ai-session.v1 --port … --api-port … [--repositories <checkouts folder>] --providers claude-code,codex [--carried-data-root <old data root>]`, then run the worker it prints | One `--repositories` root. The worker has its own data root and takes an old session over (a copy of its row, the old database only read) when it is resumed. Under `dotnet RedCompute.dll` the owner runs the worker. `leaf-node uninstall` deletes the worker's databases. |
| `tts-local`, `stt-local`, `kev-local-quality` | yes: carried from node zero (10.1), started and kept up by leaf-node with node zero's launch; attached when node zero only reached them; TTS custom voices served from their folder (10.2) | none when carried; else `runtime add <kind> --path … --port … --keep-running` (Kev: `--launch-command`; TTS: `--voices-dir`) or `--attach` | none known; Kev reports the model and revisions it serves (10.3) |

Not done (owner decisions, later slices): OpenCode and Antigravity sessions are not carried. The diarization backend
STT calls on 127.0.0.1:8768 is not a node runtime kind: a diarizing STT on the node needs it started by hand.

### 10.1 What node zero ran, carried to its leaf-node and kept up

Nobody re-registers the old zero's backends by hand. Before the fence, when the kernel asks for the adoption key
(section 7, `adoption-key`), the source's RedCompute builds the plan from its effective config (`NodeZeroRuntimePlan`:
config.json with the defaults and the kernel's provider entities applied) and sends it to its own leaf-node,
`local-adoption-runtimes {runtimes, sessions}`; the custody itself runs inside the offline window, when RedCompute may
already be fenced, and either sends the plan again (through `prepare-adoption`) or carries it as `runtimes`/`sessions`
of `local-adoption-custody-start`. For each
capability's **active** provider (what RedCompute starts at each start) of type `TtsLocal`, `SttLocal` or
`KevLocalQuality`:

| Node zero | Runtime on the node |
|---|---|
| RedCompute launched it (`ServerPath` set; Kev: `LaunchCommand` set) | `managed: spawn`, `keepRunning: true`, with the same distro, server folder, venv, model and revision (Kev: launch command, `MergeLora`, `Dtype`) and port, launched by the same shared recipe (`RuntimeRecipes.LocalWsl`, `RuntimeRecipes.Kev`) |
| RedCompute only reached it (no `ServerPath`; Kev without a launch command) | `managed: attach` on the same loopback port |
| A Kev endpoint that is not loopback, a provider without a port | not carried |

Ids are the kind (`tts-local`, …; a second runtime of a kind adds `-<port>`), accelerators the provider's `AcceleratorId`
(else `cuda:0`), each marked `origin: node-zero`. The agent accepts a plan only for its pending adoption (else
`adoption_key_missing`), validates each entry as `leaf-node runtime add` would (else `invalid_request`), keeps it in
`<data>/carried-runtimes.json` and registers it when that adoption pairs (section 8, or `pair --adopt-source-pc` with a
code); an id or port the owner registered meanwhile keeps the owner's. A discard drops it.

**Kept up.** A `keepRunning` runtime (the owner can set it too: `runtime add … --keep-running`) runs while the node is
paired: the agent starts it when it starts, at the pairing, and after it exits on its own (2 s, doubling to 5 min while
it keeps exiting within a minute). A stop (the owner's or the server's `runtime.stop`), kill-all, a revoke, an unpair or
a retirement holds it down until the next start; a new pairing or an agent restart is a fresh start. Node zero did no
more: RedCompute started its active backends at each of its starts and nothing restarted a crashed one, while the kernel
restarted RedCompute itself. A hung process (running, not answering) stays in error, as on node zero.

**WSL.** The wrappers announce their process group (`REDCOMPUTE_LOCALWSL_PROCESS=`, `REDCOMPUTE_KEV_PROCESS=`); the agent
keeps it with the runtime's state (so a restarted agent still knows it) and stops it with node zero's stop script
(`RuntimeRecipes.WslProcessGroupStop`: TERM to the group while its leader is that process, then KILL) at every stop and
after a wrapper died, before anything starts again; ending `wsl.exe` alone leaves the Linux side running. Kev's output is
drained, never written to its log. The node reaches a WSL backend on 127.0.0.1 (WSL's localhost forwarding), where node
zero's provider used the distribution's address.

### 10.2 What stays on the old PC, served from where it was

Nothing is copied or duplicated: the node runs the old zero's backends on the same folders.

* **ComfyUI.** The carried registration has node zero's `OutputDirectory`, `InputDirectory`, `TempDirectory`,
  `UserDirectory` and `DatabaseUrl` (config extras), and the node launches ComfyUI with the same `--output-directory`,
  `--input-directory`, `--temp-directory`, `--user-directory` and `--database-url` (derived from the user folder when unset,
  as on node zero) through the shared recipe. Unset on node zero means ComfyUI's own folders inside its server folder,
  the same on the node. Earlier outputs, uploads, workflows and job history stay where they were. The owner sets them by
  hand with `runtime add comfyui … --output-dir --input-dir --temp-dir --user-dir --database-url`.
* **TTS custom voices.** They stay in node zero's `VoicesBasePath`, carried as the runtime's `voicesDirectory` with its
  `model` (`runtime add tts-local … --voices-dir <folder> --model <model>`, also with `--attach`). Two routes join the
  tts-local allowlist, and `GET /model/info` (the loaded speakers):
  * `GET /leaf-node/voices`, answered by the node: `{"custom": [names]}`, each folder of the voices folder holding
    `model/checkpoint/model.safetensors` (node zero's rule).
  * `POST /leaf-node/voice` with exactly `{"voice": "<name>"}` (1-64 letters, digits, spaces, `_`, `-`, `.`; not starting
    with a dot): the node sends the runtime `POST /model/reload {"checkpoint_path"}` with the voice's checkpoint folder
    (as WSL sees it on Windows, as node zero did) or, for any other name (a built-in voice), the runtime's model. Anything
    else is refused before the runtime is called. `POST /model/reload` itself stays off the list: the server never names a
    path.

  The new server's provider for a node's TTS (`RemoteProviderConfig`: `NodeVoices`) lists the node's custom voices among
  its voices (read at most every 30 s) and, before a job, chooses the voice by name when it is not loaded. An older node
  without these routes answers neither, and the provider keeps the voice the node's service loaded, as before.

### 10.3 Kev's model revision: what the old PC runs

A Kev decision records the model and revisions that produced it (`model`, `modelRevision`, `calibrationRevision`, and
`baseModelRevision` in its status). After the move the old PC's Kev still serves the model node zero pinned, which may
not be the one the new server's own config pins. So the node says what it serves, and the new server uses that:

* **Carried.** Node zero's Kev provider config (`Model`, `ModelRevision`, `CalibrationRevision`, extra
  `BaseModelRevision`) travels in the carried registration as `model`, `modelRevision`, `calibrationRevision` and
  `baseModelRevision`, for a spawned or an attached Kev. A revision that is not a lower-case 40-hex commit SHA (which
  Kev itself refuses) is left out, and the rest is still carried.
* **By hand.** `leaf-node runtime add kev-local-quality … [--model <name>] [--revision <sha>] [--calibration <revision>]
  [--base-revision <sha>]`, with `--attach` too. A revision that is not a pinned commit is refused (`bad_runtime`).
* **Reported.** A Kev's `runtime.list` entry (and `runtime.changed`) adds, when its registration names any:

  ```json
  "model": { "name": "kev-latest", "revision": "<40 hex>", "calibrationRevision": "<text>", "baseRevision": "<40 hex>" }
  ```

  Other kinds never carry it. The server reads it only for `kev-local-quality`, keeps a revision only when it is a
  lower-case 40-hex SHA, and a name or calibration only when it is 1-200 characters with no control character. It keeps
  it in its node cache.
* **Used.** The new server's provider for the node's Kev (`RemoteProviderConfig`) takes each of the four from the report
  and falls back to its own config for any the node does not give (an older node gives none: as before). A change of
  any of them rebuilds the provider.

### 10.4 Resuming the old zero's sessions on the node

Agreed with RedLeaf workstream 5. There is no new client route: `POST /ai-session/sessions/{id}/resume` stays the only
call, and RedLeaf (or a person in the dashboard) calls it as for any session.

**Which sessions.** One RedCompute does not know (not its own, not bound to a node) whose RedLeaf entity names a remote
node in `node_id` (RedLeaf re-tags the old zero's sessions to the adopted node at bind-pc), its native thread in
`external_session_id`, and `provider` `claude-code` or `codex`. The caller must be signed, the entity's `user_id`, and
the node's owner; for anyone else, or any other session, the route answers as before (`404 not_found`), so it reveals
nothing.

**What happens.** The controller picks the node's session workers (`ai-session.v1`, attach, running, listing
`ai-session.typed-start.v1`) that list `ai-session.resume-carried.v1`, and sends the new session-runtime operation
`AdoptCarried` (`POST /ai-session/v1/adopt-carried`, grant-signed like the others; NodeHub refuses it to a runtime without
the capability). The scope is the session's own id at generation 0 with the worker's scratch target (`typed-launch-v1`,
provider instance = the provider), the request names `carried {sessionId, nativeThreadId}`, and its request id is derived
from node, runtime, session and owner, so a retry replays it. The worker:

1. reads the session's row in the old data root it was provisioned with (`<root>/plugins/claude-code/claude.db` or
   `<root>/plugins/codex/codex.db`, read only, never written);
2. checks the native thread, the owner (a row without one is the owner's) and that the row's folder still exists;
3. writes its own row under a fresh runtime id: the old folder, native thread, model, effort, title, quality tier and
   developer instructions, the owner, and access `ask`/`ask` (the managed worker's cap, whatever the old session had);
4. resumes it there (Claude `--resume`, Codex `thread/resume`) and answers the thread.

The controller commits the binding as a start's, patches the entity (`status: Idle`, `stop_reason: null`, `node_id`,
`placement {nodeId, sessionRuntime {id, workspace, revision, providerInstanceId}}`) and answers the session. From then
on it is an ordinary remote session of the node: input, permissions, stop and resume go to the worker.

**Answers.**

| Status | `error` | Meaning |
|---|---|---|
| 200 | | the session, `nodeId` the node |
| 404 | `not_found` | not such a session for this caller (as before) |
| 404 | `session_not_found` | the old data root has no such row, or it is another person's |
| 409 | `node_offline` | the node is not eligible (offline, revoked, too old) |
| 409 | `provider_unavailable_on_node` | no session worker running there, or none serves the provider |
| 409 | `project_path_missing` | the row's folder is gone; put it back and resume again |
| 409 | `runtime_identity_mismatch` | the row names another native thread |
| 422 | `resume_not_supported` | another provider, no native id, or the worker does not take sessions over (an older worker, or one provisioned without the old data root) |
| 503 | `remote_resume_pending`, `remote_session_unavailable` | retry |

A refusal is not kept by the worker: once its cause is fixed, the same retry takes the session over under the same
runtime id.

**The worker.** The adoption (10.1) carries `sessions {dataRoot, executable, providers}` beside the runtimes: node zero's
data root, RedCompute's own executable (only when the process is `RedCompute`, not under `dotnet RedCompute.dll`), and its
session providers (`claude-code`, `codex`; the active one first). At the pairing the agent records the data root in
`<data>/node-zero.json` and provisions the worker `sessions` on the first free pair of ports from 18820, with
`CarriedDataRoot` in its config. With an executable the registration is `keepRunning` and leaf-node runs it
(`REDCOMPUTE_DATA_ROOT` set to the worker's own folder) and keeps it up as in 10.1; the server still sees an attach
runtime it never starts or stops (`runtime_not_managed`). Without one the owner runs it. `runtime provision ai-session.v1
--carried-data-root <folder>` (by default the recorded one) does the same by hand, and changes only that on an existing
worker. An owner's runtime named `sessions` is left as it is.

Not verified on a real machine: every RedCompute process takes the machine-wide `Global\RedCompute_SingleInstance`
admission, so the worker leaf-node starts runs only once the old RedCompute has ended (a fenced source's kernel refuses to
boot and no longer starts it; until then the worker exits and leaf-node restarts it with backoff, at most every 5
minutes); and a real Claude Code or Codex resume of a thread from the old data root.
