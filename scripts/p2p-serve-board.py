"""Serve a board over mobile P2P without running any agents (UI development and demos).

Runs only the runner's board service and libp2p peer: no dispatcher, no agent processes, no workspace moves.
Point it at a copy of a board when you want to click around freely.

    python scripts/p2p-serve-board.py --root C:/tmp/demo-board --relay <relay multiaddr> [--relay ...]
        [--active <card id> ...] [--copy-from C:/base]

--copy-from copies tasks/, logs/agents/ and the board files from an existing board into --root first
(only when --root has no tasks yet). --active marks cards as having a running agent.
The pairing URI is printed and stays in <root>/.kanban-p2p/pairing.json.
"""

import argparse
import importlib.util
import json
import shutil
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def load_runner():
    spec = importlib.util.spec_from_file_location("kanban_runner", ROOT / "runner.py")
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def copy_board(source: Path, target: Path) -> None:
    if (target / "tasks").exists():
        return
    shutil.copytree(source / "tasks", target / "tasks")
    if (source / "logs" / "agents").exists():
        shutil.copytree(source / "logs" / "agents", target / "logs" / "agents")
    for name in ["context.md", "projects.md", ".gitignore"]:
        if (source / name).exists():
            shutil.copy2(source / name, target / name)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", required=True)
    parser.add_argument("--relay", action="append", default=[], required=True)
    parser.add_argument("--active", action="append", default=[])
    parser.add_argument("--copy-from")
    args = parser.parse_args()

    root = Path(args.root).resolve()
    root.mkdir(parents=True, exist_ok=True)
    if args.copy_from:
        copy_board(Path(args.copy_from).resolve(), root)

    runner = load_runner()
    paths = runner.BoardPaths(str(root))
    (root / "logs").mkdir(exist_ok=True)
    log = runner.LogSink(str(root / "logs" / "p2p-serve.log"), echo=True)
    active_ids = set(args.active)

    def active_paths() -> set[str]:
        return {runner.normalize_path(str(Path(paths.tasks_root) / card_id)) for card_id in active_ids}

    def move_file(source: str, destination: str) -> None:
        Path(destination).parent.mkdir(parents=True, exist_ok=True)
        shutil.move(source, destination)

    settings = runner.OrchestratorSettings(
        root_path=str(root), invocation_directory=str(root), max_agents=1, poll_interval_seconds=1,
        run_once=False, codex_mode=runner.CodexMode.DANGEROUS, default_agent=runner.AgentKind.CODEX,
        default_models={}, codex_executable="codex", claude_executable="claude", kimi_executable="kimi",
        deepseek_executable="deepcode", opencode_executable="opencode", devin_executable="devin",
        p2p_enabled=True, p2p_relays=tuple(args.relay),
    )
    board = runner.KanbanBoardService(paths, threading.RLock(), active_paths, move_file, log)
    p2p = runner.P2PService(settings, board, log)
    p2p.start()
    printed = None
    try:
        while True:
            pairing = root / ".kanban-p2p" / "pairing.json"
            if pairing.exists():
                data = json.loads(pairing.read_text(encoding="utf-8"))
                line = f"{data.get('state')} {data.get('pairingUri')}"
                if line != printed:
                    print(f"P2P {line}", flush=True)
                    printed = line
            time.sleep(2)
    except KeyboardInterrupt:
        pass
    finally:
        p2p.stop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
