# `node-recipes.v1`: the manifest of the `build.v1` node runtime

A Leaf Node's owner provisions the `build.v1` runtime from one manifest file. The manifest names **recipes**: what the
server may ask this machine to run. The server sends only a recipe name, the recipe-repository commit it expects and typed
parameter values. It never sends a path, a program, an argument or free text, and it never edits the manifest.

The runtime, its protocol and the server routes are in `docs/build-runtime-v1.md`.

## Provisioning

```
leaf-node runtime provision build.v1 --recipes <absolute path of the manifest> \
    --repo <name>=<absolute path of a git checkout> [--repo ...] \
    [--settings <absolute path of a settings file>] [--id build] [--port 18830]
```

- Owner only, on that machine, and only with a pinned (encrypted) pairing (`not_pinned` otherwise). It is recorded in the
  node's audit log with the manifest's SHA-256.
- The node parses the manifest strictly, checks that every recipe's repository was given with `--repo` and that its script
  exists inside it, prints the recipe list, and stores the manifest's **SHA-256**, the repositories, the build root and the
  settings in `<data>/build/<id>.json`.
- **A changed manifest file is refused**: from the moment the file's SHA-256 differs from the recorded one (or the file is
  gone), the runtime reports itself stopped and refuses `Start` (`manifest_changed`, `manifest_missing`) until the owner runs
  `provision` again. Reading a finished run and cancelling a run in progress still work.
- `--repo` may be repeated; `name` is `a-z 0-9 . _ -` (at most 64). The path is the owner's, never shown to the server.
- `--port` is a **virtual** port (default 18830): nothing listens on it. The runtime runs inside Leaf Node; the port only lets
  the server's forward address it like any runtime.
- `leaf-node runtime remove <id>` forgets the provisioning (finished runs stay in the build root).

### Node settings file (`--settings`)

Node-side settings are the owner's, copied into the provisioning record when `provision` runs, never sent by the server:

```json
{
  "buildRoot": "D:\\LeafBuilds",
  "environment": { "RELEASE_SIGNING_KEY_PATH": "C:\\keys\\release.dpapi" }
}
```

- `buildRoot`: absolute folder holding the runs (default `<data>/build/work`). Keep it outside the recipe repositories (a
  repository with a run folder inside is not clean).
- `environment`: extra variables for every recipe process. Names are `A-Z 0-9 _`; `PATH`, `LD_PRELOAD`,
  `LD_LIBRARY_PATH`, `DOTNET_STARTUP_HOOKS`, `COMSPEC`, `PATHEXT` and `LEAF_BUILD_*` are refused. Values are at most 2000
  characters. Unknown members are refused.

## The manifest

```json
{
  "schema": "node-recipes.v1",
  "recipes": {
    "build-component": {
      "description": "Builds one component at an exact commit.",
      "repo": "release-manager",
      "executable": "pwsh",
      "arguments": ["-NoProfile", "-NonInteractive", "-File"],
      "script": "scripts/build-component.ps1",
      "timeoutMinutes": 120,
      "parameters": {
        "component": { "type": "id", "pattern": "^[a-z][a-z0-9-]{0,40}$", "argument": "-Component", "required": true },
        "commit":    { "type": "sha", "argument": "-Commit", "required": true },
        "run":       { "type": "guid", "argument": "-RunId" },
        "channel":   { "type": "enum", "values": ["nightly", "stable"], "argument": "-Channel" },
        "retries":   { "type": "int", "min": 0, "max": 3, "argument": "-Retries" }
      }
    }
  }
}
```

Top level: `schema` (exactly `node-recipes.v1`), `recipes` (1 to 64 named recipes), optional `description`. Unknown members,
duplicate names and a manifest over 256 KiB are refused. A recipe name is `a-z 0-9 -`, starting with a letter, at most 64.

### A recipe

| Member | Meaning |
|---|---|
| `repo` | Required. A `--repo` name given at provisioning. |
| `executable` | Required. A bare program name resolved on the node's `PATH`, or an absolute path. |
| `arguments` | Fixed leading arguments (at most 16 strings of 1-200 characters, no control characters). |
| `script` | Required. A relative path of plain segments inside the repository (no root, drive, `\`, `..`, empty or `.` segment). It must exist at provisioning and at every run, and no part of it may be a link. |
| `timeoutMinutes` | 1 to 1440 (default 240). The tree is killed at the limit and the run ends `failed` with `errorCode: run_timed_out` and a final `state` event saying so. |
| `parameters` | The typed parameters below (at most 24). |
| `description` | At most 400 characters. |

The process is started as **`executable`, `arguments...`, the script's absolute path, then, for each parameter the server
supplied, in manifest order, its `argument` and its value as two separate arguments**. There is no shell and no string
building: a value can never become part of another argument.

### Parameters

Every parameter has a `type`, an `argument` (the fixed option the value follows: `-Name` or `--name`) and optional
`required` (default false). A name is a letter followed by letters or digits (at most 32). The server's parameter object
may hold only declared names, each once; a missing required one, an unknown one or a mistyped one refuses the start
(`invalid_parameter`, 400) before anything runs. Strings are 1 to 128 characters (`maxLength`, up to 256) with no control
character.

| `type` | Accepts | Extra members |
|---|---|---|
| `sha` | a lower-case 40-hex commit SHA | none |
| `guid` | a lower-case GUID in `D` format | none |
| `id` | a string matching `pattern`, never starting with `-` | `pattern` (required; anchored with `^` and `$`, at most 200 characters; compiled non-backtracking, so no look-around or back-reference), `maxLength` |
| `enum` | one of `values` | `values` (1-64 distinct strings of 1-128 characters, none starting with `-`) |
| `int` | a JSON integer between `min` and `max` | `min` and `max` (required) |

There is no `path`, `string` or `text` type, on purpose.

## What a recipe sees

Working directory: the recipe repository. Environment: the node's, plus the owner's `environment` settings, plus:

| Variable | Value |
|---|---|
| `LEAF_BUILD_RUN_ID` | the run id (32 lower-case hex) |
| `LEAF_BUILD_RECIPE` | the recipe's name |
| `LEAF_BUILD_EXPECTED_COMMIT` | the recipe-repository commit the run was started at |
| `LEAF_BUILD_ROOT` | the build root |
| `LEAF_BUILD_WORK_DIR` | `<root>/<run id>/work`, scratch for the run |
| `LEAF_BUILD_OUTPUT_DIR` | `<root>/<run id>/output` |
| `LEAF_BUILD_ARTIFACT_DIR` | `<root>/<run id>/output/artifacts`: **files written here are the run's artefacts** |
| `LEAF_BUILD_RESULT_PATH` | `<root>/<run id>/output/result.json`: an optional JSON result (at most 1 MiB), returned by `Inspect` |

- Standard input is closed. Standard output and error become the run's events, line by line (each cut at 2000 characters;
  at most 200,000 events per run, then one notice and the rest dropped).
- A stdout line `##leaf-step: <name>` (the name at most 100 characters) sets the run's `step` and is recorded as a `step`
  event instead of an output line.
- Artefacts are **flat files** directly in the artefact folder: a name of `A-Z a-z 0-9 . _ + -` (starting with a letter or
  digit, at most 128, no `..`), at most 256 files of at most 16 GiB each. Links and other names are ignored. Their sizes and
  SHA-256 are computed when the run ends.
- The exit code decides the state: `0` is `succeeded`, anything else `failed`; a cancel is `cancelled`; the time limit is `failed` with
  `errorCode: run_timed_out`.

## The recipe commit rule

A run names the commit it expects, `expectedCommit`. The node starts it only if, at that moment, for the recipe's repository:

1. `git status --porcelain --untracked-files=normal` is empty (`recipe_repo_dirty`);
2. `HEAD` is exactly `expectedCommit` (`recipe_commit_mismatch`);
3. `expectedCommit` is an ancestor of (or equal to) the local remote-tracking ref `refs/remotes/origin/main`
   (`recipe_commit_not_on_main`; `recipe_origin_main_unknown` when the ref does not exist).

**The check is fetch-free**: it reads the local remote-tracking ref (`git merge-base --is-ancestor`) and never contacts the
network. A checkout whose `origin/main` is stale refuses a newer commit, which is the safe direction. Whatever keeps the
recipe repository current on that machine (the owner, or an earlier recipe) fetches it. The check is evaluated when the run
starts; a checkout that changes later in the run is the recipe's own business.

## One run at a time

A node runs one build at a time (`build_busy`, 409): an in-process check plus a file lock `machine.lock` in the build root,
held until the run is finished and its outputs collected. Starting again with the **same request id** is the same run, not
a busy refusal.
