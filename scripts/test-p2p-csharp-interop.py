"""Interop regression check: C# client CLI -> C# relay -> runner.py, over TCP and QUIC.

Usage:
    python scripts/test-p2p-csharp-interop.py --python <venv-with-libp2p>/python
    python scripts/test-p2p-csharp-interop.py --board <board with a running runner>

Without --board the script starts the C# relay (p2p/relay, Debug build) on free 127.0.0.1 ports and
runner.py on a throwaway board, then stops both. With --board it uses the runner and relay that are
already running for that board and reads the pairing URI from <board>/.kanban-p2p/pairing.json.

Checks:
1. --runs consecutive one-shot `board` calls for each route set (all addresses, QUIC only, TCP only)
   must all succeed. Each call is a new process with the same client peer id, so the relay and the
   runner must accept a new connection while the previous one may still look alive.
2. A long-lived `watch` receives board.changed after a card file is edited on disk. The transport the
   watch process uses is reported from its sockets (Windows netstat).
3. After the watch process is killed without closing its connection, a new call with the same client
   key succeeds on the first try (QUIC only, then all addresses).

Build first: dotnet build p2p/relay/Kanban.P2P.Relay and p2p/cli/Kanban.P2P.Cli.
"""

from __future__ import annotations

import argparse
import json
import os
import random
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from urllib.parse import unquote

REPO = Path(__file__).resolve().parents[1]
DEFAULT_CLI = REPO / "p2p" / "cli" / "Kanban.P2P.Cli" / "bin" / "Debug" / "net10.0" / "Kanban.P2P.Cli.dll"
DEFAULT_RELAY = REPO / "p2p" / "relay" / "Kanban.P2P.Relay" / "bin" / "Debug" / "net10.0" / "Kanban.P2P.Relay.dll"
CARD_TEXT = "# Interop card\n\nCreated by test-p2p-csharp-interop.py.\n"


def free_port() -> int:
    for _ in range(200):
        port = random.randint(20000, 60000)
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as tcp, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            try:
                tcp.bind(("127.0.0.1", port))
                udp.bind(("127.0.0.1", port))
            except OSError:
                continue
            return port
    raise SystemExit("No free port pair found.")


def kill_tree(process: subprocess.Popen) -> None:
    if process.poll() is not None:
        return
    if os.name == "nt":
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True)
    else:
        process.kill()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        pass


def read_pairing(board: Path) -> dict:
    try:
        return json.loads((board / ".kanban-p2p" / "pairing.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def wait_for_reservation(board: Path, timeout: float) -> dict:
    deadline = time.monotonic() + timeout
    pairing: dict = {}
    while time.monotonic() < deadline:
        pairing = read_pairing(board)
        if pairing.get("state") == "reserved" and pairing.get("pairingUri"):
            return pairing
        time.sleep(0.5)
    raise SystemExit(f"The runner did not reach the reserved state: {pairing.get('state')} {pairing.get('error')}")


def route_uri(uri: str, keep: str) -> str:
    """Keep only the circuit addresses for one transport ('quic' or 'tcp') in a pairing URI."""
    head, _, query = uri.partition("?")
    parts = []
    for part in query.split("&"):
        if part.startswith("a="):
            address = unquote(part[2:])
            is_quic = "/quic-v1/" in address
            if (keep == "quic") != is_quic:
                continue
        parts.append(part)
    if not any(part.startswith("a=") for part in parts):
        raise SystemExit(f"The pairing URI has no {keep} circuit address.")
    return head + "?" + "&".join(parts)


class Cli:
    def __init__(self, dll: Path) -> None:
        self.dll = dll

    def command(self, *args: str) -> list[str]:
        return ["dotnet", str(self.dll), *args]

    def run(self, *args: str, timeout: float = 60) -> tuple[bool, str]:
        result = subprocess.run(self.command(*args), capture_output=True, text=True, encoding="utf-8",
                                errors="replace", timeout=timeout)
        output = (result.stdout + result.stderr).strip()
        return result.returncode == 0, output


def board_ok(cli: Cli, uri: str) -> tuple[bool, str]:
    ok, output = cli.run("board", uri)
    if ok:
        try:
            ok = "columns" in json.loads(output)
        except ValueError:
            ok = False
    return ok, output.splitlines()[0][:160] if output else ""


def process_transport(pid: int, relay_port: int) -> str:
    if os.name != "nt":
        return "unknown (socket inspection is implemented for Windows netstat only)"
    output = subprocess.run(["netstat", "-ano"], capture_output=True, text=True, errors="replace").stdout
    tcp = udp = False
    for line in output.splitlines():
        fields = line.split()
        if not fields or fields[-1] != str(pid):
            continue
        if fields[0] == "TCP" and len(fields) >= 3 and fields[2].endswith(f":{relay_port}"):
            tcp = True
        elif fields[0] == "UDP":
            udp = True
    if tcp:
        return "tcp (the CLI holds a TCP connection to the relay port)"
    if udp:
        return "quic (the CLI holds a UDP socket and no TCP connection to the relay)"
    return "unknown (no socket found for the CLI process)"


def relay_port_of(uri: str) -> int:
    for part in uri.split("?", 1)[1].split("&"):
        if part.startswith("a="):
            fields = unquote(part[2:]).split("/")
            for index, name in enumerate(fields):
                if name in ("tcp", "udp"):
                    return int(fields[index + 1])
    raise SystemExit("No relay port in the pairing URI.")


def check_consecutive(cli: Cli, uri: str, runs: int) -> list[str]:
    failures = []
    for label, variant in (("all addresses", uri), ("quic only", route_uri(uri, "quic")), ("tcp only", route_uri(uri, "tcp"))):
        succeeded = 0
        for run in range(1, runs + 1):
            started = time.monotonic()
            ok, line = board_ok(cli, variant)
            elapsed = time.monotonic() - started
            if ok:
                succeeded += 1
            else:
                print(f"  {label} call {run} failed after {elapsed:.1f}s: {line}")
        print(f"consecutive one-shot calls, {label}: {succeeded}/{runs}")
        if succeeded != runs:
            failures.append(f"{label}: {succeeded}/{runs}")
    return failures


def check_watch_and_unclean_reconnect(cli: Cli, uri: str, card: Path) -> list[str]:
    failures = []
    out_path = Path(tempfile.mkstemp(prefix="kanban-watch-", suffix=".out")[1])
    with out_path.open("w", encoding="utf-8") as out:
        watch = subprocess.Popen(cli.command("watch", uri), stdout=out, stderr=subprocess.STDOUT)
    try:
        time.sleep(4)
        if watch.poll() is not None:
            failures.append(f"watch exited early: {out_path.read_text(encoding='utf-8', errors='replace')[:300]}")
            return failures
        print(f"watch transport: {process_transport(watch.pid, relay_port_of(uri))}")

        with card.open("a", encoding="utf-8") as handle:
            handle.write(f"\nEdited on disk at {time.time():.0f}.\n")
        deadline = time.monotonic() + 15
        event = None
        while time.monotonic() < deadline and event is None:
            for line in out_path.read_text(encoding="utf-8", errors="replace").splitlines():
                if '"board.changed"' in line:
                    event = line
            time.sleep(0.25)
        if event:
            print(f"watch received after editing {card.name}: {event}")
        else:
            failures.append("watch did not receive board.changed within 15 s of a card edit")
            print(f"  watch output: {out_path.read_text(encoding='utf-8', errors='replace')[:300]}")
    finally:
        # Kill without letting the client close its connection, like a phone losing its network.
        kill_tree(watch)
    for label, variant in (("quic only", route_uri(uri, "quic")), ("all addresses", uri)):
        started = time.monotonic()
        ok, line = board_ok(cli, variant)
        print(f"first call after killing the watch, {label}: {'ok' if ok else 'FAILED'} in {time.monotonic() - started:.1f}s"
              + ("" if ok else f": {line}"))
        if not ok:
            failures.append(f"reconnect after unclean exit ({label}) failed: {line}")
    try:
        out_path.unlink()
    except OSError:
        pass
    return failures


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--board", type=Path, help="Use the runner and relay already running for this board.")
    parser.add_argument("--python", default=sys.executable, help="Python with libp2p==0.8.3 for runner.py.")
    parser.add_argument("--cli", type=Path, default=DEFAULT_CLI)
    parser.add_argument("--relay", type=Path, default=DEFAULT_RELAY)
    parser.add_argument("--runs", type=int, default=10)
    parser.add_argument("--keep", action="store_true", help="Keep the throwaway board.")
    args = parser.parse_args()

    if shutil.which("dotnet") is None:
        print("dotnet is not on PATH.")
        return 1
    if not args.cli.is_file():
        print(f"Build the CLI first: {args.cli}")
        return 1
    cli = Cli(args.cli)
    processes: list[subprocess.Popen] = []
    temp_dir: Path | None = None
    try:
        if args.board:
            board = args.board.resolve()
            pairing = wait_for_reservation(board, 10)
        else:
            if not args.relay.is_file():
                print(f"Build the relay first: {args.relay}")
                return 1
            temp_dir = Path(tempfile.mkdtemp(prefix="kanban-interop-"))
            board = temp_dir / "board"
            (board / "tasks" / "backlog").mkdir(parents=True)
            (board / "tasks" / "backlog" / "interop-card.md").write_text(CARD_TEXT, encoding="utf-8")
            port = free_port()
            relay_log = (temp_dir / "relay.log").open("w", encoding="utf-8")
            relay = subprocess.Popen(["dotnet", str(args.relay), "--listen", f"/ip4/127.0.0.1/tcp/{port}",
                                      "--listen", f"/ip4/127.0.0.1/udp/{port}/quic-v1",
                                      "--key-file", str(temp_dir / "relay.key")],
                                     stdout=relay_log, stderr=subprocess.STDOUT)
            processes.append(relay)
            relay_addresses: list[str] = []
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline and len(relay_addresses) < 2:
                if relay.poll() is not None:
                    raise SystemExit(f"The relay exited: {(temp_dir / 'relay.log').read_text(encoding='utf-8')}")
                relay_addresses = [line.strip() for line in (temp_dir / "relay.log").read_text(encoding="utf-8").splitlines()
                                   if line.startswith("/ip4/")]
                time.sleep(0.25)
            if len(relay_addresses) < 2:
                raise SystemExit("The relay did not print its TCP and QUIC addresses.")
            print(f"relay: {' '.join(relay_addresses)}")
            runner_args = [args.python, str(REPO / "runner.py"), "--root", str(board), "--default-agent", "manual",
                           "--poll-seconds", "2"]
            for address in relay_addresses:
                runner_args += ["--p2p-relay", address]
            runner_log = (temp_dir / "runner.log").open("w", encoding="utf-8")
            processes.append(subprocess.Popen(runner_args, cwd=str(board), stdout=runner_log, stderr=subprocess.STDOUT))
            pairing = wait_for_reservation(board, 60)
        uri = pairing["pairingUri"]
        cards = sorted((board / "tasks").glob("*/*.md"))
        if not cards:
            print("The board has no card to edit for the watch check.")
            return 1

        failures = check_consecutive(cli, uri, args.runs)
        failures += check_watch_and_unclean_reconnect(cli, uri, cards[0])
        if failures:
            print("FAILED: " + "; ".join(failures))
            return 1
        print("test-p2p-csharp-interop passed")
        return 0
    finally:
        for process in reversed(processes):
            kill_tree(process)
        if temp_dir is not None:
            if args.keep:
                print(f"kept {temp_dir}")
            else:
                shutil.rmtree(temp_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
