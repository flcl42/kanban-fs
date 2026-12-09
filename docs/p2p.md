# Mobile access over libp2p (circuit relay v2)

This is the shared contract between the four P2P components. Treat it as normative; change it only
together with every component that depends on the changed part.

| Component | Location | Language |
| --- | --- | --- |
| Runner peer | `runner.py` (single file, optional `libp2p` import) | Python, py-libp2p 0.8.x |
| VS Code extension | `src/`, `package.json` | TypeScript |
| Relay peer | `p2p/relay/Kanban.P2P.Relay` | C#, dotnet-libp2p |
| Client library + CLI | `p2p/client/Kanban.P2P.Client`, `p2p/cli/Kanban.P2P.Cli` | C#, dotnet-libp2p |
| Mobile app | `p2p/mobile/Kanban.Mobile` | C#, .NET MAUI (Android) |

## End-to-end flow

1. The user runs `Kanban.P2P.Relay` on a reachable host. It prints its multiaddrs, for example
   `/ip4/203.0.113.7/tcp/4001/p2p/12D3KooW...` and `/ip4/203.0.113.7/udp/4001/quic-v1/p2p/12D3KooW...`.
2. The user puts those into the VS Code setting `kanban.p2p.relays`.
3. The runner starts, reads the relays, dials one over TCP, and makes a circuit relay v2 reservation
   (`/libp2p/circuit/relay/0.2.0/hop`, `RESERVE`). It refreshes the reservation before it expires and
   reconnects when the relay connection drops.
4. The user runs **AI Kanban: Show Mobile Pairing QR Code**. The extension reads the pairing URI from the
   runner status endpoint and shows it as a QR code.
5. The phone camera scans the code; Android opens the app through its `aikanban://` intent filter (the app
   also has its own scanner). The app connects to the relay (QUIC when the platform supports it, otherwise
   TCP), opens a hop stream with `CONNECT` to the runner peer id, upgrades the relayed stream with
   Noise + Yamux, and opens the RPC protocol stream.
6. The app loads the board, can drag cards between columns, create cards, and post replies. Replies are
   appended to the card's `## Comments`; the runner then resumes the card's agent session (see `card.comment`).

## Libp2p stacks

- Identity keys: Ed25519.
- Relay listens on TCP and QUIC (`/quic-v1`). Runner dials the relay over TCP (QUIC optional).
  Mobile prefers QUIC and falls back to TCP; dotnet QUIC is unavailable on some platforms
  (`QuicConnection.IsSupported == false`), and that must fall back silently.
- TCP connections: multistream-select 1.0 → Noise (`/noise`) → Yamux (`/yamux/1.0.0`).
- Relayed connections (client ⇄ runner through the relay): the same Noise + Yamux upgrade, run over the
  relayed stream.
- Relay protocols: `/libp2p/circuit/relay/0.2.0/hop`, `/libp2p/circuit/relay/0.2.0/stop`
  ([spec](https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md)), plus `/ipfs/id/1.0.0` and
  `/ipfs/ping/1.0.0`.
- The relay must actually bridge the hop and stop streams (copy bytes both ways until either side closes).
  By default the relay grants reservations and circuits **without** duration or data limits (omit the
  `limit` field), because a board session is long-lived and can move megabytes. Both limits are
  configurable on the relay command line.

## Pairing

The runner keeps its state in `<root>/.kanban-p2p/` (added to `.gitignore`):

- `runner.key` — the runner's libp2p identity, created on first start. Keeps the peer id stable.
- `client.key` — the single authorized client identity. Created when missing. Deleting it rotates the
  pairing: the runner notices within a few seconds, generates a new one, drops connections from the old
  client peer id, and publishes a new pairing URI.
- `pairing.json` — the same object as the status endpoint's `p2p` field, rewritten whenever it changes.

Key file format: the libp2p protobuf `PrivateKey` message (`Type = Ed25519 (1)`,
`Data = 32-byte seed ‖ 32-byte public key`), raw bytes.

The runner accepts the RPC protocol only from the peer id derived from `client.key`. Any other peer gets
the stream reset.

### Pairing URI (QR payload)

```
aikanban://pair?v=1&n=<board name>&p=<runner peer id>&a=<circuit multiaddr>[&a=<circuit multiaddr>...]&k=<client key>
```

- `v` — format version, `1`.
- `n` — board name: the board root folder name.
- `p` — runner peer id (base58 `12D3KooW...`).
- `a` — one per relay address, in the configured order:
  `<relay multiaddr incl. /p2p/<relay id>>/p2p-circuit/p2p/<runner peer id>`.
- `k` — `client.key` bytes, base64url without padding.
- Every value is percent-encoded (`encodeURIComponent` / `urllib.parse.quote(safe="")`).

## Runner status endpoint

The existing localhost status line gains a `p2p` object. The status port is unauthenticated, so this object
never contains the pairing URI or anything derived from `client.key`:

```json
"p2p": {
  "enabled": true,
  "state": "reserved",
  "error": null,
  "peerId": "12D3KooW...",
  "relays": ["/ip4/203.0.113.7/tcp/4001/p2p/12D3KooWRelay..."],
  "circuitAddrs": ["/ip4/203.0.113.7/tcp/4001/p2p/12D3KooWRelay.../p2p-circuit/p2p/12D3KooW..."],
  "pairingAvailable": true,
  "connectedClients": 0,
  "updatedAtUtc": "2026-12-04T10:00:00Z"
}
```

`.kanban-p2p/pairing.json` holds the same object plus `"pairingUri": "aikanban://pair?v=1&..."`. It is
written atomically and readable only by the current user (mode 0600 on POSIX), like the key files. The
extension reads the pairing URI only from that file.

`state` is one of:

| state | meaning |
| --- | --- |
| `disabled` | no relays configured or `kanban.p2p.enabled` is false |
| `unavailable` | relays configured but the `libp2p` Python package is missing; `error` says `pip install libp2p` |
| `connecting` | dialing a relay / waiting for a reservation |
| `reserved` | at least one reservation is active; `pairingUri` is usable |
| `error` | the last attempt failed; `error` explains, the runner keeps retrying with backoff |

`pairingUri` (in `pairing.json`) and `circuitAddrs` are filled whenever relays and keys are known, even before the reservation
succeeds, so the user can scan early.

## Configuration

VS Code settings (read by the runner through its existing settings loader, and passed by the extension when
it starts the runner):

- `kanban.p2p.relays` — `string[]`, relay multiaddrs including `/p2p/<relay peer id>`. Empty disables P2P.
- `kanban.p2p.enabled` — `boolean`, default `true`. `false` disables P2P even when relays are set.

Runner command line (overrides settings):

- `--p2p-relay <multiaddr>` — repeatable.
- `--no-p2p` — disable.

## RPC protocol `/ai-kanban/rpc/1.0.0`

One long-lived stream per client, opened by the client. Each message is an unsigned-varint (LEB128) length
prefix followed by that many bytes of UTF-8 JSON. Maximum message size 8 MiB. Either side may send at any
time; requests are matched to responses by `id` and may be answered out of order.

```json
// request (client → runner)
{"id": 7, "method": "card.move", "params": {"id": "backlog/fix-login.md", "toColumn": "doing", "index": 0}}
// success
{"id": 7, "result": { ... }}
// failure
{"id": 7, "error": {"code": "not_found", "message": "No card backlog/fix-login.md"}}
// event (runner → client, no id)
{"event": "board.changed", "data": {"revision": "a1b2c3"}}
```

Error codes: `invalid_params`, `not_found`, `conflict`, `unauthorized`, `unsupported`, `internal`.

The runner watches the board (poll ≤ 1 s while a client is connected) and sends `board.changed` whenever the
revision changes, including after its own mutations. `revision` is an opaque string derived from the
column/file names, sizes, mtimes, and the `.kanban` mtime.

### Data types

```jsonc
// Board
{
  "name": "my-board",
  "revision": "a1b2c3",
  "columns": [Column, ...]           // in .kanban folder order
}
// Column
{
  "id": "backlog",                   // the .kanban folders key
  "title": "Backlog",                // display title (the key, title-cased, unless .kanban gives one)
  "cards": [Card, ...]               // in board order (the order the VS Code board shows)
}
// Card
{
  "id": "backlog/fix-login.md",      // path relative to the task root, forward slashes
  "column": "backlog",
  "fileName": "fix-login.md",
  "title": "Fix login",              // first "# " heading, else file name without .md
  "tags": ["claude"],                // Tags: split on commas/whitespace
  "project": "nm",                   // Project:, "" when absent
  "model": "claude/sonnet/max",      // Model:
  "agent": "0b8e...",                // Agent: (session id)
  "agentKind": "claude",             // inferred agent kind, or null
  "repo": "C:/work/nm",              // Repo:
  "description": "...",              // body of ## Description
  "comments": "...",                 // body of ## Comments, excluding ### Report
  "report": "...",                   // body of ### Report
  "active": false,                   // an agent is running on it now
  "modifiedAtUtc": "2026-12-04T10:00:00Z",
  "markdown": "..."                  // full file text; only in card.get and mutation results
}
```

### Methods

| method | params | result |
| --- | --- | --- |
| `hello` | `{"client": "kanban-mobile/1.0"}` | `{"protocolVersion": 1, "boardName", "runnerPeerId", "runnerVersion"}` |
| `board.get` | `{}` | `Board` (cards without `markdown`) |
| `card.get` | `{"id"}` | `Card` with `markdown` |
| `card.move` | `{"id", "toColumn", "index"?}` | `Card` (new `id`) |
| `card.create` | `{"column", "title", "description"?, "tags"?, "project"?, "model"?, "index"?}` | `Card` |
| `card.update` | `{"id", "title"?, "description"?, "tags"?, "project"?, "model"?}` | `Card` |
| `card.comment` | `{"id", "text", "author"?}` | `Card` |
| `card.log` | `{"id", "maxBytes"?}` (default 65536) | `{"text": "...", "path": "logs/agents/..."}` (empty text when none) |
| `card.chat` | `{"id", "maxItems"?, "since"?}` | `Chat` (see below) |

Semantics:

- `card.move` moves the file to the target column folder and writes the column order the same way the VS Code
  board does (`.kanban` `folders.<column>.priorities`), inserting at `index` (end when omitted). Moving a card
  whose agent is `active` out of `doing` is rejected with `conflict`. Moving within the same column reorders.
- `card.create` builds the card from the board's `template.md` (same as the extension's new-card flow), with
  a file name derived from the title the same way the extension does, unique within the column. Default
  column when omitted: `new` if it exists, else `backlog`. `index` defaults to `0` (top of the column), matching the board's new-card flow.
- `card.comment` appends a reply to `## Comments`:

  ```md
  ### Reply (mobile, 2026-12-04 10:00 UTC)
  <text>
  ```

  Then, so the agent named by the card (its `Agent:` session, `Tags:` or `Model:`) picks the reply up:
  a card in `blocked` moves to `backlog`; a card in `done` is requeued by the runner's existing
  done-with-comments rule; a card in `doing` just keeps the comment (the agent reads it on its next turn).
- Mutations are serialized with the runner's own card writes so they never race the dispatcher.

### `card.chat`: the card's conversation with its agent

The mobile chat view shows the tail of what the agent said and did, so the user knows the context before
replying. The runner builds it from the card's agent logs (`logs/agents/<card stem, sanitized, ≤40 chars>-<8
chars>.log`, every run, oldest first) and from the card's `## Comments` section.

Params: `id`; `maxItems` (default 80, clamped to 1…400): only the newest items are returned; `since`: a
`cursor` from an earlier response. When nothing changed since then, the result is
`{"cursor": <same>, "unchanged": true, "items": [], "truncated": false}`.

```jsonc
// Chat
{
  "cursor": "9f2c…",        // opaque; changes whenever a log file or the card file changes
  "unchanged": false,
  "truncated": true,         // older items were dropped by maxItems
  "items": [ChatItem, ...]   // oldest first
}
// ChatItem
{
  "kind": "run",             // run | agent | tool | user | comment | status | error
  "time": "2026-12-04T20:59:29Z", // UTC, null when unknown
  "text": "Claude · opus · xhigh",
  "tool": null,              // tool items: tool name, e.g. "Bash", "Edit", "Shell", "Read"
  "detail": null,            // tool items: the command / path / pattern (≤ 600 chars, single line preferred)
  "ok": null                 // tool items: false when the tool reported an error / non-zero exit, else true; null when unknown
}
```

Kinds and how they are derived (log lines look like `[YYYY-MM-DD HH:MM:SS] LEVEL message`, local time;
convert to UTC):

| kind | source | text |
| --- | --- | --- |
| `run` | `Starting <Agent>: <command line>` | `<Agent>` plus `--model` value and reasoning effort when present (`model_reasoning_effort="…"` / `--effort …`), joined by ` · ` |
| `agent` | Claude `{"type":"assistant"}` `text` content; Codex `item.completed` / `agent_message`; plain (non-JSON) `<Agent> stdout:` lines of other agents, consecutive lines merged | the message markdown, ≤ 8000 chars; `ORCHESTRATOR_STATUS:` / `ORCHESTRATOR_SUMMARY:` lines removed (they become a `status` item) |
| `tool` | Claude `tool_use` (its `tool_result` sets `ok` from `is_error`); Codex `item.completed` `command_execution` (`ok` = exit code 0) and `file_change` | short human summary, e.g. `Ran git status`, `Edited README.md`, `Read runner.py`, `Searched "foo"` |
| `status` | `ORCHESTRATOR_STATUS` + `ORCHESTRATOR_SUMMARY`; runner lines `Task blocked:` / `Task completed:` / `Moved task: a -> b`; Claude `result` / Codex `turn.completed` | e.g. `Blocked: The card has no description…`, `Moved to done`, `Finished in 23 s` |
| `error` | `WARN` / `ERROR` runner lines, Codex `error` / `turn.failed` events, Claude `result` with `is_error` | the message |
| `user` | `## Comments` blocks headed `### Reply (<author>, YYYY-MM-DD HH:MM UTC)` | the reply body; `time` from the heading |
| `comment` | any other `## Comments` text (agent questions, replies typed on the desktop), split into blocks at `### ` headings and blank-line-separated blockquotes | the block markdown |

Thinking, reasoning, rate-limit, `system` and `item.started` events are skipped. Repeated Claude assistant
events with the same message id are merged.

Ordering: log items keep log order. Comment-section items keep their document order and are merged into the
timeline by `time`; a block without a time takes the time of the next timed block after it in the section,
and blocks with no timed block after them go last. This puts an unanswered agent question directly above the
composer.

## Client library contract (C#)

`p2p/client/Kanban.P2P.Client` exposes `IKanbanBoardClient`, the DTO records and `PairingInfo` (see the source
files there). The mobile app depends only on that interface; `LibP2PKanbanBoardClient` is the real
implementation, and the app ships a fake for offline UI work.
