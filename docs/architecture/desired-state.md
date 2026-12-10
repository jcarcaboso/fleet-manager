# Desired-state model

## Purpose

The canonical source repository stores reviewable Skill content and the
declarations that decide which Nodes should receive it. Operators maintain
group directories, optional Node selections, and Target paths. They do not
maintain a second catalog of groups or Skills in YAML.

This document fixes the semantics. Exact YAML field names may change during
technical design if the meaning remains intact.

## Source layout

```text
fleet.yml
agents/
  personal/
    AGENTS.md
  work/
    AGENTS.md
skills/
  definitive/
    code-review/
      SKILL.md
      references/
    typescript/
      SKILL.md
  testing/
    new-reviewer/
      SKILL.md
  in-progress/
    experimental-agent/
      SKILL.md
```

The convention is:

```text
skills/<group-name>/<skill-name>/
agents/<source-name>/AGENTS.md
```

The Server discovers groups from the immediate directories below `skills/`.
Every immediate child directory of a discovered group is a Skill. A group may
contain one Skill when an Operator needs a narrowly assigned collection.
The `skills/` and `agents/` roots are independent and optional. If either root
is absent, the Server discovers no content of that type. A manifest still fails
when it explicitly selects a group or agent source that does not exist.
The legacy `groups/` source directory and top-level `groups` manifest field are
invalid. Move the directories and remove the field in one source commit.

Group, Skill, and agent source names use lowercase letters, numbers, and
hyphens. This avoids case collisions between common macOS and Linux
filesystems.

The Server discovers agent sources directly from the immediate directories
below `agents/`; `fleet.yml` does not declare a separate catalog. Each source
directory contains exactly one `AGENTS.md`. Fleet treats its bytes as opaque
and caps it at 1 MiB.

## Skill directory trees

A Skill is its complete directory tree, not only its root `SKILL.md`. The root
`SKILL.md` is mandatory. Fleet recursively includes nested regular files and
directories in the Skill's Bundle. File bytes are opaque and may be text or
binary. A change to any included path, entry type, file content, or executable
bit changes the Bundle digest.

Fleet does not classify content, scan for secrets, or decide whether a file
belongs in a Skill. The author controls the source tree and is responsible for
anything committed to it. Fleet still treats every entry as untrusted input and
never executes Bundle content.

For the POC, source validation and Agent extraction accept regular files and
directories. They reject symlinks, hard links, device files, sockets, named
pipes, absolute paths, parent traversal, and any entry that would escape its
Skill root. Every path must use portable UTF-8 names. Source validation also
rejects control characters (C0, DEL, C1, or the Unicode line and paragraph
separators) in every repository path, not only under `skills/` and `agents/`:
a repository an older Server accepted with such a name, such as a macOS
`Icon\r` file, now scans Invalid with `unsafe_path` until the file is renamed
or removed. Agent extraction rejects the same control characters in a Bundle
path (C0 including NUL, tab and newline, DEL, C1, U+2028 and U+2029), so an
older Server cannot deliver one either; it fails the Target with
`invalid_bundle_path`. Other non-ASCII names, such as accented letters, CJK,
emoji, zero-width joiners and no-break spaces, are accepted. The Agent checks
an installed Skill against the same rule before it replaces the Skill. An
owned Skill that an older Agent installed with such a name therefore fails its
Target with an `invalid_bundle_path` repair failure on every idle cycle, whose
message says the installed file must be deleted on the Node. The Agent leaves
the Skill on disk unchanged and keeps serving its other Targets. To fix it,
rename the file in the source, then delete the file or the whole Skill
directory on the Node. The Agent then repairs the Skill like any other drift.
Validation rejects paths that collide after Unicode normalization or
case-insensitive comparison so one Bundle cannot resolve differently on common
macOS and Linux filesystems. Limits cover tree depth, path length, entry count,
individual file size, and total uncompressed size.

Agents also check every Target path themselves. The Skills Target `path` must
be plain printable ASCII names ending in a directory named `skills`, so a Skill
name can never complete a directory such as `~/.cargo/bin` or
`~/.vim/plugin`. It may not be at, under or above a protected location: `.ssh`,
`.gnupg`, the
`containers`, `systemd`, `autostart`, `environment.d`, `fish`, `nvim` and
`vim` directories under `.config`, `.vim`, `.local/share/nvim`,
`Library/LaunchAgents`, `.local/bin`, `bin`, shell start-up files, or the
Agent's state directory. Vim and Neovim run every package below
`pack/*/start`, so `.vim/pack/skills` is refused. Names are compared without
regard to case. So `.config` and `.config/systemd/skills` are refused and
`.config/skills` is accepted. Any other directory named `skills` below home is
accepted. The Claude and Antigravity Skills Targets and the managed agent
files are accepted only at their fixed paths. An Agent reports a refused
Target as a failed Attempt with `invalid_assignment`.

The Server applies the same rule when it scans the source. A `skills.path`
that Agents refuse does not block publication, because older Agents still
accept it, but the accepted revision records a `refused_skills_path` warning
that names each affected Node and its path.

A Target an older Agent installed at a path a newer Agent refuses is reported
as an `invalid_assignment` repair failure on every idle cycle; the Agent leaves
it alone and serves its other Targets. Because the Server and the Agent both
refuse to move an installed Target, changing `skills.path` first makes
publication of the whole revision fail with `target_relocation_not_supported`.
For a deployment with a `refused_skills_path` warning, or with a Target path
that an older Server accepted but that now fails with `invalid_target_path`
(for example one containing a tab), upgrade in this order:

1. delete every Node the warning names (by alias) from `fleet.yml`, then run
   `fleet source rescan` and check that the warning or diagnostic is gone;
2. remove those Nodes with `fleet nodes remove`;
3. enroll each machine again with an empty Agent state directory (see the
   [Agent install guide](../../deploy/agent/README.md)); and
4. add the Nodes back to `fleet.yml` with an accepted `skills.path`, then run
   `fleet source rescan`.

The Skills at the old path are left in place; delete them by hand if they are
no longer wanted.

Bundle construction orders and encodes entries deterministically so the same
tree produces the same digest on macOS and Linux. It preserves only the regular
file executable bit. Timestamps, owners, groups, and other host metadata do not
belong to a Bundle. Git cannot represent empty directories, so Fleet does not
create or preserve them. Authors can add a regular placeholder file when an
empty directory matters. The exact Bundle encoding and numeric limits remain
protocol decisions.

## Conceptual YAML

Manifest versions are independent strict contracts. `fleet/v1` supports Skills
and Agent instruction files. `fleet/v2` retains those fields and adds AI client
connections. `fleet/v3` keeps the same fields but declares them once as
fleet-wide defaults that each Node may override; see
[Fleet-wide defaults](#fleet-wide-defaults-in-fleetv3). All versions normalize
to the same internal desired-state model; unknown fields are rejected according
to the declared version.

```yaml
schema: fleet/v1

targets:
  skills:
    base: home
    path: .agents/skills

nodes:
  joan-macbook:
    targets:
      skills:
        groups:
          - definitive
          - testing
      agents:
        - source: personal
          clients:
            - codex
            - opencode
        - source: work
          clients:
            - claude

  linux-workstation:
    targets:
      skills:
        path: .codex/skills
        groups:
          - definitive
      agents:
        - source: work
```

The YAML lists groups only when a Node needs a subset or a specific precedence
order. The Server discovers the group and Skill catalogs from directories at
the exact source revision. An omitted or empty `groups` array selects every
discovered group.

Each entry in `targets.agents` maps one discovered source to one or more known
AI clients. The destination adapter supplies the client-specific directory and
filename:

| AI client | Destination relative to home |
|---|---|
| Codex | `.codex/AGENTS.md` |
| OpenCode | `.config/opencode/AGENTS.md` |
| Claude Code | `.claude/CLAUDE.md` |
| Antigravity | `.gemini/GEMINI.md` |

Every Node also receives its resolved Skills at
`~/.claude/skills/<skill-name>/SKILL.md` and
`~/.gemini/config/skills/<skill-name>/SKILL.md`, through separate
`skills/claude` and `skills/antigravity` Targets. These do not require `agents`
or `ai-clients` configuration. In every manifest version,
`targets.skills.excludeClaude` and `targets.skills.excludeAntigravity` are
booleans that default to `false`. A Node's value overrides the top-level
default; an omitted Node value inherits it. Set either to `true` to publish an
empty Skills map for that client. The Agent removes Skills recorded in its
ownership receipt and preserves personal Skills and other unowned content,
including existing `synced/` content. Setting it back to `false` restores the
Node's resolved Skills. The configured shared `skills` Target remains unchanged
for other clients. If it already points at `.claude/skills` or
`.gemini/config/skills`, no second Target is created for that destination, and
the same exclusion rule empties that Target instead. An empty `agents: []` only
clears instruction files and does not disable the duplicate Skills Targets.
Removing a Skill from an accepted source revision or a Node's resolved selection
also removes its installed copy from each managed destination. This includes
removing the last Skill or the optional `skills/` source root when no missing
groups are explicitly selected. Invalid revisions leave the previous desired
state active.
The Server delivers `skills/claude` only to Agents announcing the
`claude-skills` capability and `skills/antigravity` only to Agents announcing
the `antigravity` capability. Older Agents keep receiving their existing
Targets; the duplicate Skills Targets remain pending until the Agent is upgraded.
Existing accepted Desired revisions are not rewritten. The duplicate Skills
Targets are added when a new source revision is published.

For example, `source: personal` resolves exactly
`agents/personal/AGENTS.md`. Omitting `clients` selects every AI client in the
Server's [registry](../../server/Fleet.Core/Coordination/AiClientRegistry.cs):
Codex, OpenCode, Claude Code, and Antigravity. When `clients` is present, the source applies only to those
clients. A Node may use several sources as long as no client occurs in more
than one entry. Overlapping client mappings, unknown clients, and unknown
sources invalidate the source revision. An entry-level `clients: []` is also
invalid; use a Node-level `agents: []` to clear every supported client file.

Missing `targets.agents` means Fleet publishes no Managed-file Targets for that
Node and leaves any earlier assignments untouched. An explicit `agents: []`
publishes empty content for all supported clients, creating each instruction
file if needed. A nonempty list publishes only the selected clients and leaves
unselected client files untouched. The Agent reports an ownership conflict
instead of replacing a non-empty pre-existing file that Fleet does not own; an
empty pre-existing file may be claimed safely.

Deleting a referenced source makes the repository invalid and leaves the last
accepted desired revision active. To retire a source, first update every Node
that references it. Use `agents: []` and wait for that Rollout when all of its
supported client files should be cleared.

`fleet/v2` can additionally select how Codex, OpenCode, Claude Code, and
Antigravity connect:

```yaml
schema: fleet/v2
cliproxy:
  base-url: https://proxy.example/v1
targets:
  skills:
    base: home
    path: .agents/skills
nodes:
  homelab-mini:
    targets:
      skills:
        groups: []
      ai-clients:
        codex:
          mode: cliproxy
        opencode:
          mode: native
```

An AI client omitted before Fleet has managed it is unmanaged. Removing a
previously proxy-managed client publishes a native restoration Assignment;
after it succeeds, later publications do not reapply it. `cliproxy` publishes
the normalized Workspace endpoint and optional default model but never the
API key. `native` instructs the Agent to remove Fleet-owned proxy settings
without handling OAuth. The
operator signs in locally through the AI client's normal flow. The Server reads
the proxy API key from the optional `Fleet:CliProxyApiKey` setting and
serves it only to Nodes with a current `cliproxy` Assignment.

### Fleet-wide defaults in fleet/v3

`fleet/v3` accepts `skills`, `agents`, and `ai-clients` under the top-level
`targets` and applies them to every Node listed under `nodes`. A Node with no
value receives the defaults unchanged. A Node's own `targets` override them.
As in `fleet/v2`, the top-level `targets.skills` must itself set `base: home`
and a valid `path`. Each Node's resolved Targets are then validated and
published exactly as if they had been written out in `fleet/v2`:

```yaml
schema: fleet/v3

cliproxy:
  base-url: https://proxy.example/v1

targets:
  skills:
    base: home
    path: .agents/skills
    groups:
      - production
      - testing
  agents:
    - source: personal
  ai-clients:
    codex:
      mode: cliproxy
    claude:
      mode: cliproxy

nodes:
  homelab-mini:

  laptop:
    targets:
      skills:
        groups:
          - testing
      agents:
        - source: personal
          clients:
            - claude
      ai-clients:
        claude:
          mode: native
        codex: ~
```

Override rules:

| Field | Node override |
|---|---|
| `skills` | Each field the Node sets (`base`, `path`, `groups`, `excludeClaude`) replaces the default field. `groups` replaces the whole list; `groups: []` selects every group. |
| `agents` | Setting the key replaces the default list. `agents: []` clears every client file as in `fleet/v2`; `agents: ~` leaves the Node's agent files unmanaged. |
| `ai-clients` | Entries merge by client name. A Node entry replaces that client's default entry, including its `model`. `<client>: ~` drops one default client and `ai-clients: ~` drops all of them. |

In the example, `homelab-mini` receives both groups, `personal` for every
client, and proxied Codex and Claude Code. `laptop` receives only `testing`,
`personal` for Claude Code only, and a native Claude Code connection; Codex is
not managed for it. A Node listed under `nodes` is required for any default to
apply, so an enrolled Node missing from the YAML still receives nothing.
Invalid defaults are reported once for each Node that inherits them.

The Server owns the enrolled Node registry. Keys under `nodes` are unique Node
aliases, resolved by the Server to stable internal Node IDs. The alias is the
exact, case-sensitive name supplied at enrollment. The YAML supplies desired
configuration without an `id` field:

- an enrolled Node missing from the YAML remains registered; previously
  proxy-managed AI clients receive native restoration Assignments;
- an unknown Node alias makes source validation fail;
- aliases remain reserved after revocation and cannot identify a replacement
  Node; and
- credentials, enrollment tokens, and mutable Node metadata never enter Git.

An authenticated Node may change its alias to a free name. The old alias becomes
available again. Update its YAML key and commit the change before reusing that
old alias for a different Node. Previously published Assignments retain their
resolved Node IDs; an alias change does not rewrite an accepted revision.
Existing UUID-based manifests must remove each `id` field and use the enrolled
Node's current name as the mapping key. Certificate identities do not change.

For a `cliproxy` Assignment, the Agent retrieves the credential over its
existing mTLS session and stores it only in its private state directory. The
Server discovers models and advertised reasoning efforts from CLIProxy and
serves the catalog only to Nodes with a current proxy Assignment. Discovery
covers the declared `cliproxy.base-url` even before a Node uses it, so Operators
can select models first. Discovery runs
on a separate configurable Server schedule, weekly by default, with a manual
refresh action. It does not publish a new desired revision or require Git changes.
Agents fetch
it during reconciliation; no model list or effort list belongs in YAML. Without
an explicit `model`, the client keeps its selected advertised model or uses the
first model in the catalog. The last valid non-empty catalog for the same
endpoint is retained across transient failures. See the
[operations guide](../technical-design/cliproxy-operations.md) for refresh and
upgrade behavior. Codex receives a
command-backed provider that reads the key file; OpenCode receives a file
reference. Neither adapter reads or changes the client's OAuth store. A
Fleet-owned receipt permits restart and native restoration while preserving
unrelated TOML or JSONC settings and comments.

The assignment wins over local changes to the Fleet-owned settings (for Codex:
`model`, `model_provider`, `model_catalog_json` and
`[model_providers.fleet-cliproxy]`). If something outside Fleet changes or
removes them, or deletes the file, the next reconciliation writes them again,
keeps the original settings recorded in the receipt, and reports the file as
drift. Codex's own `/model` command writes `model`, so with an explicit model
the assignment's model returns on the next cycle; without one, the user's
choice among the advertised models is kept. Native mode restores the recorded
originals and removes whatever is left of the Fleet settings, even when they
were changed, partly removed or the file is gone; a file that is gone is only
recreated when the originals hold something. When Fleet finds its settings
without a receipt (the state directory was wiped and the Node enrolled again),
it takes them over but never records its own leftover values (the
`fleet-cliproxy` provider, a model selected for it, Fleet's catalog or key
helper) as the originals, so native mode removes them and keeps the user's
own. Symbolic links and hard links to a client configuration are still
refused.

## Target resolution

The Target named `skills` has one default descriptor:

```text
base = home
path = .agents/skills
```

A Node may override the relative path. The Agent, not the Server or Fleet CLI,
resolves `home` through operating-system APIs on that Node.

For the POC:

- `home` is the only allowed base;
- the path must be relative and non-empty;
- the path must not contain control characters: C0 (including tab and
  newline), DEL, C1, or the Unicode line and paragraph separators U+2028 and
  U+2029. A YAML block scalar such as `path: |` ends in a newline, so write the
  path as a plain or quoted scalar. The Server rejects such a path with
  `invalid_target_path` instead of trimming it, and Agents refuse it with
  `invalid_assignment`;
- absolute paths and `..` segments are invalid;
- the resolved path must remain under the user's home after symlink-aware
  validation; and
- the Agent mutates only named Skill directories below the resolved Target.

An initial per-Node override is supported. Changing the path of an already
active Target is not an implicit move in the POC. The Server rejects that change
until a later explicit Target-relocation flow defines how to install at the new
path and clean up the old path safely.

## Group resolution

Groups are source organization and assignment policy. Agents never see them.

For each Node and Target, the Server:

1. uses the Node's nonempty `groups` array as its ordered selection;
2. otherwise selects every discovered group in group-name order;
3. discovers the Skills in each selected directory;
4. resolves each Skill to immutable Bundle content; and
5. produces one flat map of Skill name to Bundle digest.

For the example above:

```text
joan-macbook:
  code-review  -> <digest>
  typescript   -> <digest>
  new-reviewer -> <digest>

linux-workstation:
  code-review -> <digest>
  typescript  -> <digest>
```

The actual contents depend on the group directories. The Agent receives only
the flat map and its Target descriptor.

## Duplicate Skill names

A Skill should exist in exactly one group. Duplicates are accepted with warnings
in the POC so one mistake does not halt every unrelated update.

Resolution is deterministic for each Node Target:

1. consider the Node's selected groups, or every discovered group when its
   selection is omitted or empty;
2. process an explicit selection in array order, or the default selection in
   group-name order;
3. keep the first occurrence of a Skill name; and
4. skip later occurrences with the same name.

The accepted desired revision records a structured `duplicate_skill_name`
warning containing the Skill name, every source location in group-name order, and
the effective winner for each affected Node Target. Server logs also include the
warning, and Fleet CLI status must show it.

Filesystem traversal order never decides the winner. Put `definitive` before
`testing` in a Node's `groups` array when that Node needs `definitive` to win.
For Nodes that select every group by default, the lexicographically first group
name has the highest precedence.

## Source polling and publication

The POC Git adapter reads only `main`:

1. scan immediately when the Server starts;
2. poll the remote on a configurable interval, initially 30 minutes;
3. compare the exact tip identity with the last observed source revision;
4. load the complete source tree for a new tip;
5. validate the complete YAML and every complete discovered Skill tree;
6. build or reuse Bundles by content digest;
7. resolve the effective flat Skill map for every configured Node Target;
8. compare those maps with the last accepted desired revision; and
9. atomically accept the desired revision and create Assignments for affected
   Node Targets.

If several commits arrive between scans, the Server may accept only the latest
tip. Desired state is complete, so intermediate source revisions are not needed
for correctness.

If the new tip is invalid, the Server records an ingestion failure and keeps the
previous desired revision current. It never accepts a partial repository state.

A source revision that changes only documentation or other unmanaged files may
be observed without creating a Rollout. The decision depends on the resolved
desired state, not on whether the commit ID changed.

## Semantic comparison, not patch delivery

The Server may use Git diffs to avoid re-reading unchanged files, but it must
validate and resolve a complete desired snapshot before publication. Git text
diffs are not delivered to Agents.

For each Node Target, correctness comes from comparing maps:

```text
previous desired state: Skill name -> Bundle digest
new desired state:      Skill name -> Bundle digest
```

Only Node Targets whose effective map or Target descriptor changed need a new
Assignment. Unchanged Bundles retain their digest, so Agents download only
missing content even though the Assignment describes the complete desired set.

## Removal semantics

The Assignment is the complete Fleet-owned desired state for one Target:

- a desired Skill absent locally is created;
- a desired Skill with a different digest is updated;
- a Fleet-owned local Skill absent from desired state is removed; and
- an unowned local Skill is left untouched.

Removing a Skill directory, removing a group subscription, or moving a Skill to
a group that the Node does not receive can therefore remove Fleet-owned content.

Removing a Node from YAML stops new assignment. It does not implicitly erase
content from that Node in the POC. Decommissioning and remote uninstall require
an explicit future design because a removed Node may remain offline forever.
