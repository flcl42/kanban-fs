import base64
import importlib.util
import json
import os
import socket
import sys
import tempfile
import threading
import time
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit


root = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("kanban_runner_p2p", root / "runner.py")
runner = importlib.util.module_from_spec(spec)
assert spec.loader is not None
sys.modules[spec.name] = runner
spec.loader.exec_module(runner)

RELAY_ID = "12D3KooWFQQ6UJJsCbU4hADBz5zBTh9kMwgRdqrmZQcGj5ZVVitu"
RELAY_TCP = f"/ip4/203.0.113.7/tcp/4001/p2p/{RELAY_ID}"
RELAY_QUIC = f"/ip4/203.0.113.7/udp/4001/quic-v1/p2p/{RELAY_ID}"


def write(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8", newline="\n")
    return path


# --- Ed25519 keys, peer ids, key files -------------------------------------------------------

rfc8032 = {
    "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60":
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
    "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb":
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
}
for secret, public in rfc8032.items():
    assert runner.ed25519_public_key(bytes.fromhex(secret)).hex() == public

seed = bytes(range(32))
public = runner.ed25519_public_key(seed)
# Reference values from py-libp2p 0.8.3 for the same seed.
assert public.hex() == "03a107bff3ce10be1d70dd18e74bc09967e4d6309ba50d5f1ddc8664125531b8"
assert runner.ed25519_peer_id(public) == "12D3KooWA4Xop1JaT3MHxwYMkCepYsv4iPVopMXwCz5iHYdBfeSB"
assert runner.base58_encode(b"\0\0\x01") == "112"

key_file = runner.encode_ed25519_private_key(seed)
assert key_file == b"\x08\x01\x12\x40" + seed + public, "PrivateKey{Type=Ed25519, Data=seed||public}"
assert runner.decode_ed25519_private_key(key_file) == seed
assert runner.decode_ed25519_private_key(b"\x08\x01\x12\x20" + seed) == seed, "32-byte seeds are accepted"
for bad in [b"", b"\x08\x00\x12\x40" + seed + public, b"\x08\x01\x12\x40" + seed + bytes(32), b"\x08\x01\x12\x10" + seed[:16]]:
    try:
        runner.decode_ed25519_private_key(bad)
    except ValueError:
        pass
    else:
        raise AssertionError(f"invalid key accepted: {bad!r}")

with tempfile.TemporaryDirectory() as temp_dir:
    store = runner.P2PKeyStore(os.path.join(temp_dir, ".kanban-p2p"))
    store.load()
    runner_key = Path(store.runner_key_path).read_bytes()
    client_key = Path(store.client_key_path).read_bytes()
    assert len(runner_key) == 68 and len(client_key) == 68
    assert store.runner_peer_id.startswith("12D3KooW") and store.client_peer_id.startswith("12D3KooW")
    assert store.runner_peer_id != store.client_peer_id
    assert store.client_key_bytes == client_key
    if os.name != "nt":
        assert Path(store.client_key_path).stat().st_mode & 0o777 == 0o600

    reloaded = runner.P2PKeyStore(store.directory)
    reloaded.load()
    assert reloaded.runner_peer_id == store.runner_peer_id, "runner.key keeps the peer id stable"
    assert reloaded.client_peer_id == store.client_peer_id

    assert store.refresh_client() is None, "unchanged client.key is not a rotation"
    old_client = store.client_peer_id
    os.remove(store.client_key_path)
    assert store.refresh_client() == old_client, "deleting client.key rotates the pairing"
    assert os.path.exists(store.client_key_path)
    assert store.client_peer_id != old_client
    replacement = runner.encode_ed25519_private_key(bytes(32))
    Path(store.client_key_path).write_bytes(replacement)
    os.utime(store.client_key_path, ns=(1, 1))
    previous = store.client_peer_id
    assert store.refresh_client() == previous, "a replaced client.key is picked up"
    assert store.client_key_bytes == replacement

    Path(store.runner_key_path).write_bytes(b"junk")
    try:
        runner.P2PKeyStore(store.directory).load()
    except ValueError as exc:
        assert "runner.key" in str(exc)
    else:
        raise AssertionError("a corrupt runner.key must not be replaced silently")


# --- Framing ---------------------------------------------------------------------------------

for value in [0, 1, 127, 128, 300, 2**32, 2**63]:
    encoded = runner.encode_uvarint(value)
    assert runner.decode_uvarint(encoded) == (value, len(encoded))
    assert runner.decode_uvarint(encoded[:-1]) is None
assert runner.encode_uvarint(300) == b"\xac\x02"
try:
    runner.decode_uvarint(b"\xff" * 11)
except ValueError:
    pass
else:
    raise AssertionError("overlong varints must fail")

messages = [{"id": 1, "method": "hello", "params": {"client": "t"}}, {"event": "board.changed", "data": {"revision": "ü"}}]
stream = b"".join(runner.encode_rpc_frame(message) for message in messages)
decoder = runner.RpcFrameDecoder()
received = []
for byte in stream:
    received.extend(decoder.feed(bytes([byte])))
assert received == messages, "frames reassemble from single bytes"
assert runner.RpcFrameDecoder().feed(stream) == messages
small = runner.RpcFrameDecoder(max_bytes=16)
try:
    small.feed(runner.encode_uvarint(17))
except runner.RpcFrameError:
    pass
else:
    raise AssertionError("oversized frames must be rejected before buffering")
try:
    runner.RpcFrameDecoder().feed(runner.encode_uvarint(3) + b"{x}")
except runner.RpcFrameError:
    pass
else:
    raise AssertionError("invalid JSON must be rejected")
assert runner.P2P_MAX_MESSAGE_BYTES == 8 * 1024 * 1024


# --- Pairing URI -----------------------------------------------------------------------------

runner_peer = runner.ed25519_peer_id(public)
circuits = [runner.p2p_circuit_address(relay, runner_peer) for relay in [RELAY_TCP, RELAY_QUIC]]
assert circuits[0] == f"{RELAY_TCP}/p2p-circuit/p2p/{runner_peer}"
uri = runner.build_pairing_uri("my board & co", runner_peer, circuits, key_file)
assert uri.startswith("aikanban://pair?v=1&n=my%20board%20%26%20co&p=12D3KooW")
assert "/" not in uri.split("?", 1)[1], "values are percent-encoded"
query = parse_qs(urlsplit(uri).query)
assert query["v"] == ["1"] and query["n"] == ["my board & co"] and query["p"] == [runner_peer]
assert query["a"] == circuits, "one a= per relay address in configured order"
k = query["k"][0]
assert "=" not in k and base64.urlsafe_b64decode(k + "=" * (-len(k) % 4)) == key_file
assert runner.relay_peer_id(RELAY_QUIC) == RELAY_ID
assert runner.relay_peer_id("/ip4/1.2.3.4/tcp/1") is None
assert runner.relay_peer_id("C:/Program Files/Git/ip4/1.2.3.4/tcp/1/p2p/" + RELAY_ID) is None


# --- YAML subset and .kanban config (matches the yaml package used by the extension) ---------

data = {
    "defaultModels": {"codex": "", "claude": "claude/sonnet/max"},
    "folders": {
        "new": "new",
        "backlog": {"priorities": ["a b.md", "c: d.md", "2026.md", "#x.md", "it's.md", 'q"x.md', "123", "null"]},
        "doing": {"title": "In progress"},
    },
    "top": ["backlog/a b.md"],
    "e": [],
    "o": {},
}
expected_yaml = """defaultModels:
  codex: ""
  claude: claude/sonnet/max
folders:
  new: new
  backlog:
    priorities:
      - a b.md
      - "c: d.md"
      - 2026.md
      - "#x.md"
      - it's.md
      - q"x.md
      - "123"
      - "null"
  doing:
    title: In progress
top:
  - backlog/a b.md
e: []
o: {}
"""
assert runner.dump_yaml_subset(data) == expected_yaml, runner.dump_yaml_subset(data)
assert runner.parse_yaml_subset(expected_yaml) == data
assert runner.yaml_format_string('say "hi"') == 'say "hi"'
assert runner.yaml_format_string('"quoted') == "'\"quoted'"
assert runner.yaml_format_string(": a") == '": a"'
assert runner.parse_yaml_subset("""# comment
folders:
- new
- id: backlog
  title: Back log
  priorities:
  - a.md
ignoreFolders: [projects, "x y"]
top: {a: 1}
n: ~
""") == {
    "folders": ["new", {"id": "backlog", "title": "Back log", "priorities": ["a.md"]}],
    "ignoreFolders": ["projects", "x y"],
    "top": {"a": 1},
    "n": None,
}
for invalid in ["a: |\n  text\n", "a: b: c\n", "a: &x 1\n", "a: 1\na: 2\n", "a:\n  - x\n y\n"]:
    try:
        runner.parse_yaml_subset(invalid)
    except runner.YamlSubsetError:
        pass
    else:
        raise AssertionError(f"unsupported YAML accepted: {invalid!r}")

config = runner.parse_board_config("""folders:
  backlog:
    priorities:
      b.md: 2
      a.md: 1
  doing: In progress
ignoreDirs:
  - Archive
pinned:
  - backlog/top.md
  - legacy.md
""")
assert config.valid and [folder.id for folder in config.folders] == ["backlog", "doing"]
assert config.folder_map["backlog"].priorities == ["a.md", "b.md"]
assert config.folder_map["doing"].title == "In progress"
assert config.is_ignored("archive") and not config.is_ignored("backlog")
assert config.is_top("backlog", "top.md") and config.is_top("done", "legacy.md") and not config.is_top("backlog", "a.md")
assert not runner.parse_board_config("a: [\n").valid
assert runner.build_folder_config_value("doing", "doing", "doing", []) == "doing"
assert runner.build_folder_config_value("doing", "In progress", "In progress", ["x.md"]) == {"title": "In progress", "priorities": ["x.md"]}
assert runner.build_folder_config_value("new", "new", {"title": "new", "priorities": ["a"]}, None) == "new"


# --- File names and templates (src/file-names.ts, src/new-card.ts) ---------------------------

assert runner.slugify_file_name("  Fix Login: now!  ") == "fix-login-now"
assert runner.slugify_file_name("Ünïcode Задача 42") == "ünïcode-задача-42"
assert runner.slugify_file_name("!!!") == ""
assert runner.make_unique_file_name("a.md", ["A.md", "a-2.md"]) == "a-3.md"
assert runner.make_unique_file_name("task-01.md", ["task-01.md"]) == "task-02.md"
assert runner.make_unique_file_name("b.md", ["a.md"]) == "b.md"
assert runner.build_new_card_content("Fix it", None) == "# Fix it\n\n"
assert runner.build_new_card_content("", "# {{TITLE}}\nProject: {{CURSOR}}\n") == "# New ticket\nProject: \n"
assert runner.build_new_card_content("Fix it", "#\nTags:\n") == "# Fix it\nTags:\n"
assert runner.build_new_card_content("Fix it", "Title:\n") == "# Title: Fix it\n"


# --- Settings ---------------------------------------------------------------------------------

with tempfile.TemporaryDirectory() as temp_dir, patch.dict(os.environ, {"APPDATA": os.path.join(temp_dir, "appdata")}):
    board = Path(temp_dir) / "board"
    write(board / ".vscode" / "settings.json", """{
  // relays from the extension settings
  "kanban.p2p.relays": ["%s", "  ", 7],
  "kanban.p2p.enabled": true,
}""" % RELAY_TCP)
    settings = runner.OrchestratorSettings.parse(["--root", str(board)], str(board))
    assert settings.p2p_enabled is True and settings.p2p_relays == (RELAY_TCP,)
    settings = runner.OrchestratorSettings.parse(
        ["--root", str(board), "--p2p-relay", RELAY_QUIC, "--p2p-relay", RELAY_TCP], str(board)
    )
    assert settings.p2p_relays == (RELAY_QUIC, RELAY_TCP), "--p2p-relay overrides settings and keeps order"
    assert runner.OrchestratorSettings.parse(["--root", str(board), "--no-p2p"], str(board)).p2p_enabled is False
    write(board / ".vscode" / "settings.json", '{"kanban.p2p.relays": "%s", "kanban.p2p.enabled": false}' % RELAY_TCP)
    settings = runner.OrchestratorSettings.parse(["--root", str(board)], str(board))
    assert settings.p2p_enabled is False and settings.p2p_relays == (RELAY_TCP,)
    write(board / ".vscode" / "settings.json", "{}")
    settings = runner.OrchestratorSettings.parse(["--root", str(board)], str(board))
    assert settings.p2p_enabled is True and settings.p2p_relays == ()
    # Worker requests serialize settings to JSON and rebuild them.
    rebuilt = runner.OrchestratorSettings(**json.loads(json.dumps({
        **vars(settings), "codex_mode": settings.codex_mode.value,
        "default_agent": runner.format_default_agent(settings.default_agent), "default_models": {},
    })) | {"codex_mode": settings.codex_mode, "default_agent": settings.default_agent})
    assert list(rebuilt.p2p_relays) == []

assert "projects/\ncache/\ntrash/\nlogs/\n.kanban-p2p/\n" == runner.BoardTemplates.default_gitignore_template()
with tempfile.TemporaryDirectory() as temp_dir:
    managed = write(Path(temp_dir) / "managed", "projects/\ncache/\ntrash/\nlogs/")
    assert runner.ensure_gitignore_entry(str(managed), ".kanban-p2p/")
    assert managed.read_text(encoding="utf-8") == "projects/\ncache/\ntrash/\nlogs/\n.kanban-p2p/\n"
    assert not runner.ensure_gitignore_entry(str(managed), ".kanban-p2p/"), "entry is added once"
    custom = write(Path(temp_dir) / "custom", "node_modules/\n")
    assert not runner.ensure_gitignore_entry(str(custom), ".kanban-p2p/"), "user-owned .gitignore files are left alone"
    assert not runner.ensure_gitignore_entry(str(Path(temp_dir) / "missing"), ".kanban-p2p/")


# --- Board service and RPC dispatch ---------------------------------------------------------

def make_board(temp_dir):
    board = Path(temp_dir) / "my-board"
    tasks = board / "tasks"
    write(tasks / ".kanban", """defaultModels:
  codex: ""
folders:
  new: new
  backlog:
    priorities:
      - second.md
      - first.md
  doing: In progress
  blocked: blocked
  done: done
  confirmed: confirmed
ignoreFolders:
  - projects
top:
  - backlog/pinned.md
""")
    write(tasks / "template.md", "# {{TITLE}}\n\nTags: \nProject: {{CURSOR}}\nModel: \n\n## Description\n\n\n")
    card = "# {title}\n\nTags: {tags}\nProject: nm\nModel: claude/sonnet/max\nAgent: {agent}\nRepo: C:/work/nm\n\n## Description\nDo {title}.\n\n## Comments\n{comments}\n### Report\nReported.\n"
    write(tasks / "backlog" / "first.md", card.format(title="First", tags="claude, ui", agent="", comments=""))
    write(tasks / "backlog" / "second.md", card.format(title="Second", tags="codex", agent="", comments=""))
    write(tasks / "backlog" / "zeta.md", card.format(title="Alpha unprioritized", tags="", agent="", comments=""))
    write(tasks / "backlog" / "pinned.md", card.format(title="Pinned", tags="", agent="", comments=""))
    write(tasks / "backlog" / "folder.md", "# Not a card\n")
    write(tasks / "doing" / "running.md", card.format(title="Running", tags="", agent="0b8e5a2c-1d2e-4f00-8a00-000000000000", comments=""))
    write(tasks / "blocked" / "waiting.md", card.format(title="Waiting", tags="claude", agent="0b8e5a2c-1d2e-4f00-8a00-000000000001", comments="> Which API?\n"))
    write(tasks / "done" / "finished.md", card.format(title="Finished", tags="", agent="", comments=""))
    for name in ["new", "confirmed"]:
        (tasks / name).mkdir(parents=True, exist_ok=True)
    (tasks / "projects").mkdir()
    (tasks / ".hidden").mkdir()
    (tasks / "extra").mkdir()
    (board / "logs" / "agents").mkdir(parents=True)
    return board


with tempfile.TemporaryDirectory() as temp_dir:
    board = make_board(temp_dir)
    tasks = board / "tasks"
    paths = runner.BoardPaths(str(board))
    log = runner.LogSink(str(board / "logs" / "runner.log"), echo=False)
    active = {runner.normalize_path(str(tasks / "doing" / "running.md"))}
    moves = []
    changes = []

    def move_file(source, destination):
        moves.append((source, destination))
        os.replace(source, destination)

    service = runner.KanbanBoardService(paths, threading.RLock(), lambda: set(active), move_file, log, lambda: changes.append(1))
    rpc = runner.KanbanRpcHandler(service, lambda: "12D3KooWRunner")

    def call(method, params=None, request_id=1):
        response = rpc.handle({"id": request_id, "method": method, "params": params or {}})
        assert response["id"] == request_id
        return response

    def ok(method, params=None):
        response = call(method, params)
        assert "result" in response, response
        return response["result"]

    def error(method, params=None):
        response = call(method, params)
        assert "error" in response, response
        return response["error"]["code"]

    hello = ok("hello", {"client": "test"})
    assert hello["protocolVersion"] == 1 and hello["boardName"] == "my-board" and hello["runnerPeerId"] == "12D3KooWRunner"
    assert hello["runnerVersion"].startswith("sha256:")

    snapshot = ok("board.get")
    assert snapshot["name"] == "my-board" and isinstance(snapshot["revision"], str)
    assert [column["id"] for column in snapshot["columns"]] == ["new", "backlog", "doing", "blocked", "done", "confirmed", "extra"]
    titles = {column["id"]: column["title"] for column in snapshot["columns"]}
    assert titles["doing"] == "In progress" and titles["backlog"] == "Backlog" and titles["extra"] == "Extra"
    backlog = next(column for column in snapshot["columns"] if column["id"] == "backlog")
    assert [card["fileName"] for card in backlog["cards"]] == ["pinned.md", "second.md", "first.md", "zeta.md"], \
        "top cards first, then priorities, then title"
    first = next(card for card in backlog["cards"] if card["fileName"] == "first.md")
    assert first["id"] == "backlog/first.md" and first["column"] == "backlog" and first["title"] == "First"
    assert first["tags"] == ["claude", "ui"] and first["project"] == "nm" and first["model"] == "claude/sonnet/max"
    assert first["agentKind"] == "claude" and first["repo"] == "C:/work/nm" and first["description"] == "Do First."
    assert first["report"] == "Reported." and first["comments"] == "" and first["active"] is False
    assert first["modifiedAtUtc"].endswith("Z") and "markdown" not in first
    doing = next(column for column in snapshot["columns"] if column["id"] == "doing")
    assert doing["cards"][0]["active"] is True and doing["cards"][0]["agentKind"] == "claude"

    card = ok("card.get", {"id": "blocked/waiting.md"})
    assert card["markdown"].startswith("# Waiting") and card["comments"] == "> Which API?"
    assert error("card.get", {"id": "blocked/missing.md"}) == "not_found"
    assert error("card.get", {"id": "../escape.md"}) in {"invalid_params", "not_found"}
    assert error("card.get", {"id": "projects/x.md"}) == "not_found", "ignored folders are not columns"
    assert error("card.get", {}) == "invalid_params"
    assert error("nope") == "unsupported"
    assert rpc.handle({"id": 9, "method": "board.get", "params": []})["error"]["code"] == "invalid_params"
    assert rpc.handle({"id": 9, "result": {}}) is None, "responses from the client are ignored"
    assert rpc.handle("junk") is None

    revision = service.revision()
    assert service.revision() == revision

    # Moving across columns writes both priorities lists like the VS Code board.
    moved = ok("card.move", {"id": "backlog/first.md", "toColumn": "done", "index": 0})
    assert moved["id"] == "done/first.md" and "markdown" in moved
    assert (tasks / "done" / "first.md").exists() and not (tasks / "backlog" / "first.md").exists()
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["folders"]["done"] == {"priorities": ["first.md", "finished.md"]}
    assert kanban["folders"]["backlog"] == {"priorities": ["pinned.md", "second.md", "zeta.md"]}
    assert kanban["folders"]["doing"] == "In progress" and kanban["folders"]["extra"] == "extra"
    assert kanban["ignoreFolders"] == ["projects"] and kanban["defaultModels"] == {"codex": ""}
    assert service.revision() != revision and changes
    assert [card["fileName"] for card in ok("board.get")["columns"][4]["cards"]] == ["first.md", "finished.md"]

    # Reorder inside a column; the end is the default index.
    ok("card.move", {"id": "done/first.md", "toColumn": "done"})
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["folders"]["done"] == {"priorities": ["finished.md", "first.md"]}

    # Name collisions get the extension's unique suffix; top flags follow the card.
    write(tasks / "done" / "pinned.md", "# Other pinned\n")
    moved = ok("card.move", {"id": "backlog/pinned.md", "toColumn": "done", "index": 1})
    assert moved["id"] == "done/pinned-2.md"
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["top"] == ["done/pinned-2.md"]
    assert kanban["folders"]["done"]["priorities"][1] == "pinned-2.md"

    assert error("card.move", {"id": "doing/running.md", "toColumn": "backlog"}) == "conflict"
    assert (tasks / "doing" / "running.md").exists()
    assert error("card.move", {"id": "backlog/second.md", "toColumn": "nowhere"}) == "not_found"
    assert error("card.move", {"id": "backlog/second.md", "toColumn": "done", "index": -1}) == "invalid_params"
    active.clear()
    assert ok("card.move", {"id": "doing/running.md", "toColumn": "blocked"})["id"] == "blocked/running.md"

    # card.create: template, slug, default column, top section and fields.
    created = ok("card.create", {"title": "Fix Login!", "description": "Line 1\nLine 2", "tags": ["claude", "ui"], "project": "nm", "model": "claude/opus"})
    assert created["id"] == "new/fix-login.md" and created["title"] == "Fix Login!"
    assert created["tags"] == ["claude", "ui"] and created["project"] == "nm" and created["model"] == "claude/opus"
    assert created["description"] == "Line 1\nLine 2" and "{{" not in created["markdown"]
    again = ok("card.create", {"title": "fix login", "column": "new"})
    assert again["id"] == "new/fix-login-2.md" and again["project"] == ""
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["folders"]["new"] == {"priorities": ["fix-login-2.md", "fix-login.md"]}, "new cards go first like the extension"
    ok("card.create", {"title": "Last", "column": "backlog", "index": 99})
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["folders"]["backlog"]["priorities"][-1] == "last.md"
    assert error("card.create", {"title": 5}) == "invalid_params"
    assert error("card.create", {"title": "x", "column": "missing"}) == "not_found"
    assert error("card.create", {"title": "x", "tags": {"a": 1}}) == "invalid_params"

    updated = ok("card.update", {"id": "new/fix-login.md", "title": "Fix login flow", "tags": "codex", "description": "New body"})
    assert updated["title"] == "Fix login flow" and updated["tags"] == ["codex"] and updated["description"] == "New body"
    assert updated["markdown"].count("# Fix login flow") == 1 and updated["id"] == "new/fix-login.md"

    # card.comment: blocked moves to backlog so the agent session resumes; done stays for the requeue rule.
    commented = ok("card.comment", {"id": "blocked/waiting.md", "text": "Use the v2 API.\n## not a heading"})
    assert commented["id"] == "backlog/waiting.md" and commented["column"] == "backlog"
    assert commented["comments"].startswith("> Which API?\n\n### Reply (mobile, ")
    assert commented["comments"].endswith(" UTC)\nUse the v2 API.\n\\## not a heading")
    assert commented["report"] == "Reported." and commented["agent"].endswith("0001")
    kanban = runner.parse_yaml_subset((tasks / ".kanban").read_text(encoding="utf-8"))
    assert kanban["folders"]["backlog"]["priorities"][-1] == "waiting.md"
    done_comment = ok("card.comment", {"id": "done/finished.md", "text": "One more thing", "author": "phone"})
    assert done_comment["column"] == "done" and "### Reply (phone, " in done_comment["comments"]
    finished = runner.TaskCard.load(str(tasks / "done" / "finished.md"), runner.TaskStep.DONE, paths)
    assert finished.has_meaningful_comments, "the done-with-comments rule will requeue it"
    assert error("card.comment", {"id": "done/finished.md", "text": "  "}) == "invalid_params"

    # card.log returns the newest worker log for the card.
    assert ok("card.log", {"id": "backlog/waiting.md"}) == {"text": "", "path": ""}
    old_log = write(board / "logs" / "agents" / "waiting-abcd1234.log", "old\n")
    os.utime(old_log, (time.time() - 60, time.time() - 60))
    write(board / "logs" / "agents" / "waiting-zz99yy88.log", "line one\nline two\nline three\n")
    write(board / "logs" / "agents" / "waiting-longer-abcd1234.log", "other card\n")
    log_result = ok("card.log", {"id": "backlog/waiting.md"})
    assert log_result == {"text": "line one\nline two\nline three\n", "path": "logs/agents/waiting-zz99yy88.log"}
    assert ok("card.log", {"id": "backlog/waiting.md", "maxBytes": 12})["text"] == "line three\n"
    assert error("card.log", {"id": "backlog/waiting.md", "maxBytes": 0}) == "invalid_params"

    # card.chat combines every run's structured output with the card's comments.
    first_path = tasks / "done" / "first.md"
    first_content = first_path.read_text(encoding="utf-8")
    comments = "Question from desktop.\n\n### Reply (mobile, 2026-12-04 10:00 UTC)\nUse the new API.\n\n### Agent question\nFinal unanswered question?"
    first_path.write_text(runner.set_section_body(first_content, "Comments", comments), encoding="utf-8", newline="\n")
    claude_log = write(board / "logs" / "agents" / "first-claude01.log", "\n".join([
        '[2026-12-04 09:00:00] INFO Starting Claude: claude --model opus --effort high',
        '[2026-12-04 09:01:00] INFO Claude stdout: ' + json.dumps({"type": "assistant", "message": {"id": "m1", "content": [{"type": "text", "text": "I will inspect the project."}, {"type": "tool_use", "id": "tool1", "name": "Bash", "input": {"command": "cd C:/work && git status"}}]}}),
        '[2026-12-04 09:02:00] INFO Claude stdout: ' + json.dumps({"type": "user", "message": {"content": [{"type": "tool_result", "tool_use_id": "tool1", "is_error": True, "content": "failed"}]}}),
        '[2026-12-04 09:03:00] INFO Claude stdout: ' + json.dumps({"type": "result", "duration_ms": 245000, "is_error": False, "result": "done"}),
        '[2026-12-04 09:04:00] INFO Task blocked: waiting for input',
        '[2026-12-04 09:05:00] ERROR agent crashed',
    ]) + "\n")
    os.utime(claude_log, (time.time() - 10, time.time() - 10))
    chat = ok("card.chat", {"id": "done/first.md"})
    assert chat["unchanged"] is False and chat["truncated"] is False
    kinds = [item["kind"] for item in chat["items"]]
    assert "run" in kinds and "agent" in kinds and "tool" in kinds and "status" in kinds and "error" in kinds
    run_item = next(item for item in chat["items"] if item["kind"] == "run")
    assert run_item["text"] == "Claude · opus · high"
    tool_item = next(item for item in chat["items"] if item["kind"] == "tool")
    assert tool_item["text"] == "Ran git status" and tool_item["detail"] == "cd C:/work && git status" and tool_item["ok"] is False
    assert any(item["text"] == "Finished in 4 min" for item in chat["items"])
    assert any(item["text"] == "Moved to blocked" for item in chat["items"])
    chat_texts = [item["text"] for item in chat["items"]]
    assert chat_texts.index("Question from desktop.") < chat_texts.index("Use the new API.")
    assert chat_texts[-1].endswith("Final unanswered question?"), "trailing untimed question belongs last"
    assert ok("card.chat", {"id": "done/first.md", "since": chat["cursor"]}) == {
        "cursor": chat["cursor"], "unchanged": True, "items": [], "truncated": False,
    }
    original_stat = first_path.stat()
    os.utime(first_path, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns + 1000000000))
    changed_chat = ok("card.chat", {"id": "done/first.md", "since": chat["cursor"]})
    assert changed_chat["unchanged"] is False and changed_chat["cursor"] != chat["cursor"]
    assert ok("card.chat", {"id": "done/first.md", "maxItems": 2})["truncated"] is True
    assert len(ok("card.chat", {"id": "done/first.md", "maxItems": 2})["items"]) == 2
    assert len(ok("card.chat", {"id": "done/first.md", "maxItems": 0})["items"]) == 1
    assert error("card.chat", {"id": "done/first.md", "maxItems": -1}) == "invalid_params"
    assert error("card.chat", {"id": "done/first.md", "maxItems": True}) == "invalid_params"
    assert error("card.chat", {"id": "done/first.md", "since": 5}) == "invalid_params"
    assert error("card.chat", {"id": "backlog/missing.md"}) == "not_found"

    codex_log = write(board / "logs" / "agents" / "second-codex001.log", "\n".join([
        '[2026-12-04 09:00:00] INFO Starting Codex: codex --model gpt-6 --json',
        '[2026-12-04 09:01:00] INFO Codex stdout: ' + json.dumps({"type": "item.completed", "item": {"type": "command_execution", "command": '"C:\\Program Files\\PowerShell\\7\\pwsh.exe" -Command "git status"', "exit_code": 0}}),
        '[2026-12-04 09:02:00] INFO Codex stdout: ' + json.dumps({"type": "item.completed", "item": {"type": "file_change", "changes": [{"path": "README.md"}]}}),
        '[2026-12-04 09:03:00] INFO Codex stdout: ' + json.dumps({"type": "item.completed", "item": {"type": "agent_message", "text": "Updated the docs.\nORCHESTRATOR_STATUS: DONE\nORCHESTRATOR_SUMMARY: Finished the documentation."}}),
        '[2026-12-04 09:04:00] INFO Codex stdout: ' + json.dumps({"type": "turn.completed"}),
    ]) + "\n")
    codex_chat = ok("card.chat", {"id": "backlog/second.md"})
    assert any(item["text"] == "Ran git status" and item["ok"] is True for item in codex_chat["items"])
    assert any(item["text"] == "Edited README.md" for item in codex_chat["items"])
    assert any(item["text"] == "Turn finished" for item in codex_chat["items"])
    assert any(item["text"] == "Done: Finished the documentation." for item in codex_chat["items"])

    # An unparsable .kanban is never rewritten.
    write(tasks / ".kanban", "folders: [\n")
    ok("card.move", {"id": "backlog/second.md", "toColumn": "done"})
    assert (tasks / ".kanban").read_text(encoding="utf-8") == "folders: [\n"


# --- P2P service status, pairing.json, status endpoint ---------------------------------------

def make_settings(board, relays, enabled=True):
    return runner.OrchestratorSettings(
        root_path=str(board), invocation_directory=str(board), max_agents=1, poll_interval_seconds=1,
        run_once=False, codex_mode=runner.CodexMode.DANGEROUS, default_agent=runner.AgentKind.CODEX,
        default_models={}, codex_executable="codex", claude_executable="claude", kimi_executable="kimi",
        deepseek_executable="deepcode", opencode_executable="opencode", devin_executable="devin",
        p2p_enabled=enabled, p2p_relays=tuple(relays),
    )


with tempfile.TemporaryDirectory() as temp_dir:
    board = make_board(temp_dir)
    write(board / ".gitignore", "projects/\ncache/\ntrash/\nlogs/\n")
    paths = runner.BoardPaths(str(board))
    log = runner.LogSink(str(board / "logs" / "runner.log"), echo=False)

    def service_for(relays, enabled=True):
        board_service = runner.KanbanBoardService(paths, threading.RLock(), set, lambda a, b: None, log)
        return runner.P2PService(make_settings(board, relays, enabled), board_service, log)

    disabled = service_for([])
    disabled.start()
    status = disabled.status()
    assert status["enabled"] is False and status["state"] == "disabled" and status["pairingUri"] is None
    assert not (board / ".kanban-p2p").exists(), "disabled P2P creates no files"
    turned_off = service_for([RELAY_TCP], enabled=False)
    turned_off.start()
    assert turned_off.status()["state"] == "disabled"

    with patch.object(runner.importlib.util, "find_spec", lambda name: None):
        missing = service_for([RELAY_TCP])
        missing.start()
    status = missing.status()
    assert status["enabled"] is True and status["state"] == "unavailable" and "pip install libp2p" in status["error"]
    assert status["pairingUri"] is None and not (board / ".kanban-p2p").exists()

    unusable = service_for([RELAY_QUIC, "/ip4/1.2.3.4/tcp/1"])
    with patch.object(runner.importlib.util, "find_spec", lambda name: object()):
        unusable.start()
    assert unusable.status()["state"] == "error", "relays need /p2p/<id> and a TCP address"

    started = []
    service = service_for([RELAY_TCP, RELAY_QUIC])
    service._thread_main = lambda: started.append(True)
    with patch.object(runner.importlib.util, "find_spec", lambda name: object()):
        service.start()
    service.stop()
    assert started == [True], "the network thread starts when libp2p is importable"
    assert service.relay_groups() == {RELAY_ID: ["/ip4/203.0.113.7/tcp/4001"]}, "the runner dials relays over TCP"
    status = service.status()
    assert status["state"] == "connecting" and status["error"] is None
    assert status["relays"] == [RELAY_TCP, RELAY_QUIC]
    peer = service.keys.runner_peer_id
    assert status["peerId"] == peer
    assert status["circuitAddrs"] == [f"{RELAY_TCP}/p2p-circuit/p2p/{peer}", f"{RELAY_QUIC}/p2p-circuit/p2p/{peer}"]
    assert status["pairingAvailable"] is True and status["connectedClients"] == 0
    pairing = parse_qs(urlsplit(status["pairingUri"]).query)
    assert pairing["n"] == ["my-board"] and pairing["p"] == [peer] and pairing["a"] == status["circuitAddrs"]
    key = pairing["k"][0]
    assert base64.urlsafe_b64decode(key + "=" * (-len(key) % 4)) == (board / ".kanban-p2p" / "client.key").read_bytes()
    pairing_file = json.loads((board / ".kanban-p2p" / "pairing.json").read_text(encoding="utf-8"))
    assert pairing_file == status, "pairing.json carries the full status object"
    assert set(pairing_file) == {
        "enabled", "state", "error", "peerId", "relays", "circuitAddrs", "pairingAvailable", "pairingUri",
        "connectedClients", "updatedAtUtc",
    }
    if os.name != "nt":
        assert (board / ".kanban-p2p" / "pairing.json").stat().st_mode & 0o777 == 0o600
    assert ".kanban-p2p/" in (board / ".gitignore").read_text(encoding="utf-8").splitlines()

    public_status = service.public_status()
    assert "pairingUri" not in public_status and public_status["pairingAvailable"] is True
    assert key not in json.dumps(public_status), "the status endpoint never exposes client.key"

    service._set_relay_state(RELAY_ID, "reserved", None)
    assert service.status()["state"] == "reserved"
    service._set_relay_state(RELAY_ID, "error", "relay connection closed")
    assert service.status()["state"] == "error" and service.status()["error"] == "relay connection closed"
    assert json.loads((board / ".kanban-p2p" / "pairing.json").read_text(encoding="utf-8"))["state"] == "error"

    status_server = runner.RunnerStatusServer(str(board), str(board / "tasks"), log, lambda: 0, service.public_status)
    assert status_server.check_or_start(listen=True)
    try:
        with socket.create_connection(("127.0.0.1", status_server.port), timeout=2) as client:
            line = client.makefile("rb").readline().decode("utf-8")
    finally:
        status_server.stop()
    endpoint = json.loads(line)
    assert endpoint["kind"] == "kanban-runner-status" and endpoint["p2p"]["peerId"] == peer
    assert "pairingUri" not in endpoint["p2p"] and endpoint["p2p"]["pairingAvailable"] is True
    assert key not in line

    plain_server = runner.RunnerStatusServer(str(board / "other"), str(board / "tasks"), log, lambda: 0)
    assert plain_server.check_or_start(listen=True)
    try:
        with socket.create_connection(("127.0.0.1", plain_server.port), timeout=2) as client:
            assert "p2p" not in json.loads(client.makefile("rb").readline().decode("utf-8"))
    finally:
        plain_server.stop()

    # Rotation republishes the pairing with the new client key.
    old_uri = service.status()["pairingUri"]
    os.remove(board / ".kanban-p2p" / "client.key")
    assert service.keys.refresh_client() is not None
    service._publish(**service._pairing_fields())
    assert service.status()["pairingUri"] != old_uri

print("Runner P2P checks passed")
