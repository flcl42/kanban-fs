import os
import shlex
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SESSION_ID = "11111111-1111-7111-8111-111111111111"
WINDOWS = os.name == "nt"
PROCESS_FLAGS = subprocess.CREATE_NO_WINDOW if WINDOWS else 0


def wait_for(predicate, description):
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.05)
    raise AssertionError(f"Timed out waiting for {description}")


def write_launchers(board):
    launcher = board / "watcher.py"
    launcher.write_text(
        f"""import os
import signal
import sys
import threading
import time
from pathlib import Path

sys.path.insert(0, {str(ROOT)!r})
import runner
runner.__file__ = __file__
runner.NotificationService.show = lambda *args: None

def interrupt_when_requested():
    request = Path(__file__).with_name("interrupt")
    while not request.exists():
        time.sleep(0.02)
    signal.raise_signal(signal.SIGINT)

if os.name == "nt" and "--agent-worker" not in sys.argv and "--once" not in sys.argv:
    threading.Thread(target=interrupt_when_requested, daemon=True).start()
raise SystemExit(runner.main(sys.argv[1:]))
""",
        encoding="utf-8",
    )
    agent = board / "stub agent.py"
    agent.write_text(
        f"""import json
import os
import sys
import time
from pathlib import Path

if os.name == "nt":
    import ctypes
    from ctypes import wintypes

    ctypes.windll.kernel32.GetConsoleWindow.restype = wintypes.HWND
    ctypes.windll.user32.IsWindowVisible.argtypes = [wintypes.HWND]
    console = ctypes.windll.kernel32.GetConsoleWindow()
    assert not console or not ctypes.windll.user32.IsWindowVisible(console), "Agent opened a console window"

assert "BEGIN TASK FILE" in sys.stdin.read()
print(json.dumps({{"type": "thread.started", "thread_id": {SESSION_ID!r}}}), flush=True)
finish = Path(__file__).with_name("finish")
deadline = time.monotonic() + 25
while not finish.exists() and time.monotonic() < deadline:
    time.sleep(0.02)
assert finish.exists(), "Test never released the agent"
Path("completed.txt").write_text("Agent finished", encoding="utf-8")
print(json.dumps({{
    "type": "item.completed",
    "item": {{"type": "agent_message", "text": "ORCHESTRATOR_STATUS: DONE"}},
}}))
""",
        encoding="utf-8",
    )
    if WINDOWS:
        executable = board / "stub codex.cmd"
        executable.write_text(f'@"{sys.executable}" "{agent}"\n', encoding="utf-8")
    else:
        executable = board / "stub codex"
        executable.write_text(
            f"#!/bin/sh\nexec {shlex.quote(sys.executable)} {shlex.quote(str(agent))}\n",
            encoding="utf-8",
        )
        executable.chmod(0o700)
    return launcher, executable


def verify_background_work(stop_method):
    with tempfile.TemporaryDirectory(prefix="kanban runner ") as directory:
        board = Path(directory)
        launcher, executable = write_launchers(board)
        args = [
            sys.executable, str(launcher), "--root", str(board), "--poll-seconds", "1",
            "--default-agent", "codex", "--codex-executable", str(executable),
        ]
        backlog = board / "tasks" / "backlog"
        backlog.mkdir(parents=True)
        (backlog / "first.md").write_text("# First\nProject: -\n", encoding="utf-8")
        doing = board / "tasks" / "doing" / "first.md"
        done = board / "tasks" / "done" / doing.name
        requests = board / "logs" / "agents"
        workspace = board / "projects" / "blank" / "first"
        finish = board / "finish"
        watcher = subprocess.Popen(
            [*args, "--max-agents", "1"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
            creationflags=PROCESS_FLAGS, start_new_session=not WINDOWS,
        )
        try:
            wait_for(
                lambda: doing.exists() and SESSION_ID in doing.read_text(encoding="utf-8"),
                "the agent session to be recorded",
            )
            if stop_method == "interrupt":
                if WINDOWS:
                    (board / "interrupt").touch()
                else:
                    os.killpg(watcher.pid, signal.SIGINT)
                assert watcher.wait(timeout=5) == 0
            else:
                watcher.kill()
                watcher.wait(timeout=5)
            assert doing.is_file(), "The active card must stay in doing when the watcher exits"

            # An in-flight worker may be much older than the startup reservation.
            (request,) = requests.glob("*.json")
            old = time.time() - 120
            os.utime(request, (old, old))
            queued = backlog / "second.md"
            queued.write_text("# Second\nProject: -\n", encoding="utf-8")
            subprocess.run(
                [*args, "--max-agents", "1", "--once"], check=True, timeout=5,
                stdout=subprocess.DEVNULL, creationflags=PROCESS_FLAGS,
            )
            assert queued.is_file(), "A restarted watcher must count existing workers"
            queued.write_text(f"# Second\nProject: -\nRepo: {workspace}\n", encoding="utf-8")
            subprocess.run(
                [*args, "--max-agents", "2", "--once"], check=True, timeout=5,
                stdout=subprocess.DEVNULL, creationflags=PROCESS_FLAGS,
            )
            assert queued.is_file(), "A restarted watcher must protect an active checkout"

            finish.touch()
            wait_for(done.is_file, "the detached worker to complete the card")
            wait_for(lambda: not list(requests.glob("*.json")), "the worker reservation to be released")
            assert (workspace / "completed.txt").is_file()
            assert SESSION_ID in done.read_text(encoding="utf-8")

            subprocess.run(
                [*args, "--max-agents", "1", "--once"], check=True, timeout=8,
                stdout=subprocess.DEVNULL, creationflags=PROCESS_FLAGS,
            )
            assert done.with_name(queued.name).is_file(), "--once should wait for its own workers"
        finally:
            finish.touch()
            if watcher.poll() is None:
                watcher.kill()
                watcher.wait(timeout=5)
            wait_for(lambda: not list(requests.glob("*.json")), "test workers to exit")


if __name__ == "__main__":
    verify_background_work("interrupt")
    verify_background_work("abrupt shutdown")
    print("Runner lifecycle checks passed")
