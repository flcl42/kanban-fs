#!/usr/bin/env python3
from __future__ import annotations

import argparse
import base64
import datetime as dt
import enum
import errno
import hashlib
import json
import ntpath
import os
import re
import shutil
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time
from collections import deque
from contextlib import contextmanager, nullcontext
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Callable, Iterable, Literal, Sequence
from urllib.parse import quote


IS_WINDOWS = os.name == "nt"
ENCODING = "utf-8"
# surrogateescape maps only undecodable bytes 0x80..0xff to U+DC80..U+DCFF.
CARD_BYTE_FALLBACK = dict(enumerate(bytes(range(128, 256)).decode("cp1252", errors="replace"), 0xDC80))
REPOSITORY_SWEEP_INTERVAL_SECONDS = 5 * 60
GIT_COMMAND_TIMEOUT_SECONDS = 12 * 60
OUTPUT_TAIL_LINES = 10
OUTPUT_LINE_CHARS = 4096
MODEL_EFFORT_LEVELS = {"minimal", "low", "medium", "high", "xhigh", "max", "ultra"}
MANUAL_AGENT_VALUE: Literal["manual"] = "manual"


class ShutdownRequested(RuntimeError):
    pass


class RunnerShutdown:
    def __init__(self) -> None:
        self.requests = 0

    def is_set(self) -> bool:
        return self.requests > 0

    def check_force(self) -> None:
        if self.requests >= 2:
            raise ShutdownRequested("interrupted by a second shutdown request")


@contextmanager
def owned_agent_process(shutdown: RunnerShutdown, args: list[str], **options):
    shutdown.check_force()
    # Suspend Windows launches until their job owns the process and its future descendants.
    flags = subprocess.CREATE_NEW_PROCESS_GROUP | 0x4 if IS_WINDOWS else 0
    with subprocess.Popen(args, start_new_session=not IS_WINDOWS, creationflags=flags, **options) as process:
        tree = windows_agent_job(process) if IS_WINDOWS else nullcontext(lambda: terminate_process_tree(process.pid))
        with tree as kill_tree:
            try:
                shutdown.check_force()
                yield process, kill_tree
            except BaseException:
                kill_tree()
                raise


class TaskStep(enum.Enum):
    BACKLOG = "backlog"
    DOING = "doing"
    BLOCKED = "blocked"
    DONE = "done"
    CONFIRMED = "confirmed"


class AgentKind(enum.Enum):
    CLAUDE = "claude"
    CODEX = "codex"
    KIMI = "kimi"
    DEEPSEEK = "deepseek"
    OPENCODE = "opencode"
    DEVIN = "devin"


DefaultAgentSelection = AgentKind | Literal["manual"] | None


class CodexMode(enum.Enum):
    DANGEROUS = "dangerous"
    FULL_AUTO = "fullauto"


class AgentRunMode(enum.Enum):
    NEW = "new"
    RESUME = "resume"


class AgentOutcome(enum.Enum):
    UNKNOWN = "unknown"
    BLOCKED = "blocked"
    DONE = "done"


@dataclass(frozen=True)
class KanbanFolder:
    name: str
    path: str


@dataclass(frozen=True)
class ActiveAgent:
    task_path: str
    repo_path: str
    agent_id: str
    agent_kind: AgentKind


@dataclass(frozen=True)
class ProjectAssignment:
    workspace_alias: str
    repo_url: str | None
    uses_blank_workspace: bool

    @staticmethod
    def blank() -> "ProjectAssignment":
        return ProjectAssignment(ProjectAliases.BLANK_WORKSPACE_ALIAS, None, True)

    @staticmethod
    def repository(alias: str, repo_url: str) -> "ProjectAssignment":
        return ProjectAssignment(alias, repo_url, False)


@dataclass(frozen=True)
class TaskRepositoryReference:
    task_path: str
    repo_path: str
    is_confirmed: bool
    managed_card: "TaskCard | None"


@dataclass(frozen=True)
class AgentRunResult:
    exit_code: int
    session_id: str
    final_agent_message: str
    stdout_lines: list[str]
    stderr_lines: list[str]
    failure_detail: str = ""


@dataclass(frozen=True)
class ModelSpec:
    raw: str
    agent_kind: AgentKind | None
    model: str
    effort: str | None


@dataclass(frozen=True)
class OrchestratorSettings:
    root_path: str
    invocation_directory: str
    max_agents: int
    poll_interval_seconds: int
    run_once: bool
    codex_mode: CodexMode
    default_agent: DefaultAgentSelection
    default_models: dict[AgentKind, ModelSpec]
    codex_executable: str
    claude_executable: str
    kimi_executable: str
    deepseek_executable: str
    opencode_executable: str
    devin_executable: str

    @staticmethod
    def parse(argv: Sequence[str], default_root: str) -> "OrchestratorSettings":
        parser = argparse.ArgumentParser(
            prog="runner.py",
            description="Run AI agents for an ai-kanban board.",
        )
        parser.add_argument("--root", default=default_root)
        parser.add_argument("--max-agents", type=int, default=5)
        parser.add_argument("--poll-seconds", type=int, default=10)
        parser.add_argument("--once", action="store_true", help="Run one reconciliation pass and wait for its agents.")
        parser.add_argument(
            "--codex-mode",
            default="Dangerous",
            choices=["Dangerous", "FullAuto", "dangerous", "fullauto"],
        )
        parser.add_argument(
            "--default-agent",
            default=None,
            help="Default agent kind: auto, claude, codex, opencode, kimi, deepseek, devin, or manual.",
        )
        parser.add_argument("--codex-executable", default=None)
        parser.add_argument("--claude-executable", default=None)
        parser.add_argument("--kimi-executable", default=None)
        parser.add_argument("--deepseek-executable", default=None)
        parser.add_argument("--opencode-executable", default=None)
        parser.add_argument("--devin-executable", default=None)
        args = parser.parse_args(argv)

        if args.max_agents < 1:
            raise ValueError("Max agents must be at least 1.")
        if args.poll_seconds < 1:
            raise ValueError("Poll interval must be at least 1 second.")

        root_path = os.path.abspath(args.root)
        invocation_directory = os.path.abspath(default_root)
        vscode_settings = load_vscode_kanban_settings(root_path, invocation_directory)
        default_agent_value = args.default_agent
        if default_agent_value is None:
            default_agent_value = settings_string(vscode_settings, "kanban.defaultAgent")
        codex_executable = (
            args.codex_executable
            or settings_string(vscode_settings, "kanban.codexExecutable")
            or "codex"
        )
        claude_executable = (
            args.claude_executable
            or settings_string(vscode_settings, "kanban.claudeExecutable")
            or "claude"
        )
        kimi_executable = (
            args.kimi_executable
            or settings_string(vscode_settings, "kanban.kimiExecutable")
            or "kimi"
        )
        deepseek_executable = (
            args.deepseek_executable
            or settings_string(vscode_settings, "kanban.deepseekExecutable")
            or "deepcode"
        )
        opencode_executable = (
            args.opencode_executable
            or settings_string(vscode_settings, "kanban.opencodeExecutable")
            or "opencode"
        )
        devin_executable = (
            args.devin_executable
            or settings_string(vscode_settings, "kanban.devinExecutable")
            or "devin"
        )
        default_models = parse_default_model_settings(
            settings_object(vscode_settings, "kanban.defaultModels"),
            "kanban.defaultModels",
        )
        default_models.update(read_board_default_models(root_path))

        return OrchestratorSettings(
            root_path=root_path,
            invocation_directory=invocation_directory,
            max_agents=args.max_agents,
            poll_interval_seconds=args.poll_seconds,
            run_once=bool(args.once),
            codex_mode=parse_codex_mode(args.codex_mode),
            default_agent=parse_default_agent(default_agent_value),
            default_models=default_models,
            codex_executable=codex_executable.strip() or "codex",
            claude_executable=claude_executable.strip() or "claude",
            kimi_executable=kimi_executable.strip() or "kimi",
            deepseek_executable=deepseek_executable.strip() or "deepcode",
            opencode_executable=opencode_executable.strip() or "opencode",
            devin_executable=devin_executable.strip() or "devin",
        )


def load_vscode_kanban_settings(root_path: str, invocation_directory: str) -> dict[str, object]:
    merged: dict[str, object] = {}
    for settings_path in vscode_settings_paths(root_path, invocation_directory):
        data = read_jsonc_object(settings_path)
        if not data:
            continue
        for key in [
            "kanban.defaultAgent",
            "kanban.defaultModels",
            "kanban.codexExecutable",
            "kanban.claudeExecutable",
            "kanban.kimiExecutable",
            "kanban.deepseekExecutable",
            "kanban.opencodeExecutable",
            "kanban.devinExecutable",
        ]:
            if key in data:
                merged[key] = data[key]
    return merged


def vscode_settings_paths(root_path: str, invocation_directory: str) -> list[str]:
    candidates: list[str] = []
    appdata = os.environ.get("APPDATA")
    if appdata:
        for product in ["Code", "Code - Insiders", "VSCodium"]:
            candidates.append(os.path.join(appdata, product, "User", "settings.json"))
    for folder in [invocation_directory, root_path]:
        candidates.append(os.path.join(folder, ".vscode", "settings.json"))

    result: list[str] = []
    seen: set[str] = set()
    for candidate in candidates:
        normalized = normalize_path(candidate)
        if normalized in seen:
            continue
        seen.add(normalized)
        result.append(candidate)
    return result


def read_jsonc_object(path: str) -> dict[str, object] | None:
    try:
        with open(path, "r", encoding=ENCODING) as handle:
            text = handle.read()
    except OSError:
        return None
    try:
        data = json.loads(remove_json_trailing_commas(strip_jsonc_comments(text)))
    except json.JSONDecodeError:
        return None
    return data if isinstance(data, dict) else None


def strip_jsonc_comments(text: str) -> str:
    result: list[str] = []
    in_string = False
    escaped = False
    index = 0
    while index < len(text):
        char = text[index]
        if in_string:
            result.append(char)
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                in_string = False
            index += 1
            continue
        if char == '"':
            in_string = True
            result.append(char)
            index += 1
            continue
        if char == "/" and index + 1 < len(text):
            next_char = text[index + 1]
            if next_char == "/":
                result.extend("  ")
                index += 2
                while index < len(text) and text[index] not in "\r\n":
                    result.append(" ")
                    index += 1
                continue
            if next_char == "*":
                result.extend("  ")
                index += 2
                while index + 1 < len(text) and not (
                    text[index] == "*" and text[index + 1] == "/"
                ):
                    result.append(text[index] if text[index] in "\r\n" else " ")
                    index += 1
                if index + 1 < len(text):
                    result.extend("  ")
                    index += 2
                continue
        result.append(char)
        index += 1
    return "".join(result)


def remove_json_trailing_commas(text: str) -> str:
    result: list[str] = []
    in_string = False
    escaped = False
    index = 0
    while index < len(text):
        char = text[index]
        if in_string:
            result.append(char)
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                in_string = False
            index += 1
            continue
        if char == '"':
            in_string = True
            result.append(char)
            index += 1
            continue
        if char == ",":
            lookahead = index + 1
            while lookahead < len(text) and text[lookahead].isspace():
                lookahead += 1
            if lookahead < len(text) and text[lookahead] in "}]":
                index += 1
                continue
        result.append(char)
        index += 1
    return "".join(result)


def settings_string(settings: dict[str, object], key: str) -> str | None:
    value = settings.get(key)
    if not isinstance(value, str):
        return None
    stripped = value.strip()
    return stripped if stripped else None


def settings_object(settings: dict[str, object], key: str) -> dict[str, object] | None:
    value = settings.get(key)
    return value if isinstance(value, dict) else None


class BoardPaths:
    def __init__(self, root: str) -> None:
        self.root = os.path.abspath(root)
        root_kanban_marker = os.path.join(self.root, ".kanban")
        nested_tasks_root = os.path.join(self.root, "tasks")
        nested_kanban_marker = os.path.join(nested_tasks_root, ".kanban")
        self.uses_root_board = os.path.exists(root_kanban_marker)
        self.tasks_root = self.root if self.uses_root_board else nested_tasks_root
        self.projects_root = os.path.join(self.root, "projects")
        self.cache_root = os.path.join(self.root, "cache")
        self.trash_root = os.path.join(self.root, "trash")
        self.logs_root = os.path.join(self.root, "logs")
        self.gitignore_path = os.path.join(self.root, ".gitignore")
        self.context_path = os.path.join(self.root, "context.md")
        self.knowledge_root = os.path.join(self.root, "knowledge")
        self.knowledge_readme_path = os.path.join(self.knowledge_root, "README.md")
        self.projects_map_path = os.path.join(self.root, "projects.md")
        self.kanban_marker_path = root_kanban_marker if self.uses_root_board else nested_kanban_marker
        self.task_template_path = os.path.join(self.tasks_root, "template.md")
        self.kanban_folders = [
            KanbanFolder("new", os.path.join(self.tasks_root, "new")),
            KanbanFolder("backlog", os.path.join(self.tasks_root, "backlog")),
            KanbanFolder("doing", os.path.join(self.tasks_root, "doing")),
            KanbanFolder("blocked", os.path.join(self.tasks_root, "blocked")),
            KanbanFolder("done", os.path.join(self.tasks_root, "done")),
            KanbanFolder("confirmed", os.path.join(self.tasks_root, "confirmed")),
        ]
        self.step_directories = {
            TaskStep.BACKLOG: os.path.join(self.tasks_root, "backlog"),
            TaskStep.DOING: os.path.join(self.tasks_root, "doing"),
            TaskStep.BLOCKED: os.path.join(self.tasks_root, "blocked"),
            TaskStep.DONE: os.path.join(self.tasks_root, "done"),
            TaskStep.CONFIRMED: os.path.join(self.tasks_root, "confirmed"),
        }
        self.required_directories = [
            self.tasks_root,
            self.projects_root,
            self.cache_root,
            self.trash_root,
            self.logs_root,
            *[folder.path for folder in self.kanban_folders],
        ]


class LogSink:
    def __init__(self, path: str) -> None:
        self.path = path
        self._lock = threading.Lock()
        os.makedirs(os.path.dirname(path), exist_ok=True)

    def info(self, message: str) -> None:
        self._write("INFO", message)

    def warn(self, message: str) -> None:
        self._write("WARN", message)

    def error(self, message: str) -> None:
        self._write("ERROR", message)

    def _write(self, level: str, message: str) -> None:
        timestamp = dt.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        line = f"[{timestamp}] {level} {message}"
        with self._lock:
            try:
                print(line, flush=True)
            except UnicodeEncodeError:
                encoding = getattr(sys.stdout, "encoding", None) or ENCODING
                try:
                    sys.stdout.buffer.write(
                        (line + "\n").encode(encoding, errors="replace")
                    )
                    sys.stdout.flush()
                except Exception:
                    pass
            with open(self.path, "a", encoding=ENCODING, newline="") as handle:
                handle.write(line + "\n")


class TaskOrchestrator:
    def __init__(self, settings: OrchestratorSettings) -> None:
        self.settings = settings
        self.paths = BoardPaths(settings.root_path)
        self.log = LogSink(os.path.join(self.paths.logs_root, "runner.log"))
        self.notifications = NotificationService(self.log)
        self.workspace_mover = WorkspaceMoveBridge(self.paths.root, self.log)
        self.active_agents: dict[str, ActiveAgent] = {}
        self.active_agents_lock = threading.Lock()
        self.status_server = RunnerStatusServer(
            self.paths.root, self.paths.tasks_root, self.log, self._active_count
        )
        self.reconcile_lock = threading.Lock()
        self.stop_event = RunnerShutdown()
        self.signal_event = threading.Event()
        self.last_repository_sweep = 0.0
        self.requeued_done_comment_fingerprints: dict[str, str] = {}
        self.agent_resolver = AgentResolver(settings, self.log)
        self.agent_threads: list[threading.Thread] = []

    def run(self) -> None:
        # Keep the file in place. Unlinking it could let another runner lock a different inode.
        with open(os.path.join(self.paths.logs_root, "runner.lock"), "a+b") as lock:
            try:
                if IS_WINDOWS:
                    import msvcrt
                    lock.seek(0)
                    msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError as exc:
                if exc.errno not in (errno.EACCES, errno.EAGAIN):
                    raise
                self.log.warn(f"Another runner owns {self.paths.root}; exiting.")
                return
            self._run_board()

    def _run_board(self) -> None:
        previous_sigint = signal.getsignal(signal.SIGINT)
        signal.signal(signal.SIGINT, self._handle_signal)
        if hasattr(signal, "SIGTERM"):
            previous_sigterm = signal.getsignal(signal.SIGTERM)
            signal.signal(signal.SIGTERM, self._handle_signal)
        else:
            previous_sigterm = None

        try:
            if not self.status_server.check_or_start(listen=not self.settings.run_once):
                return
            self.ensure_board_scaffold()
            self.notifications.initialize()
            self.log.info(f"Board root: {self.paths.root}")
            self.log.info(f"Codex mode: {self.settings.codex_mode.value}")
            self.log.info(
                f"Default agent: {format_default_agent(self.settings.default_agent)}"
            )
            self.log.info(f"Codex executable: {self.settings.codex_executable}")
            self.log.info(f"Claude executable: {self.settings.claude_executable}")
            self.log.info(f"Kimi executable: {self.settings.kimi_executable}")
            self.log.info(f"DeepSeek executable: {self.settings.deepseek_executable}")
            self.log.info(f"opencode executable: {self.settings.opencode_executable}")
            self.log.info(f"Devin executable: {self.settings.devin_executable}")
            if self.settings.default_models:
                self.log.info(
                    "Default models: "
                    + ", ".join(
                        f"{kind.value}={model.raw}"
                        for kind, model in sorted(
                            self.settings.default_models.items(),
                            key=lambda item: item[0].value,
                        )
                    )
                )
            self.log.info(f"Max agents: {self.settings.max_agents}")
            for existing_task in self.enumerate_step_tasks(TaskStep.DOING):
                self.log.warn(
                    f"Already in doing at startup: {existing_task}. "
                    "If its agent has stopped, return the card to backlog to resume."
                )

            if self.settings.run_once:
                self.reconcile()
                return

            self.signal_scan()
            self.log.info("Watching for task and project map changes. Press Ctrl+C to stop.")
            self.scan_loop()
        finally:
            self._join_agent_threads()
            self.status_server.stop()
            signal.signal(signal.SIGINT, previous_sigint)
            if previous_sigterm is not None and hasattr(signal, "SIGTERM"):
                signal.signal(signal.SIGTERM, previous_sigterm)

    def _handle_signal(self, signum: int, _frame: object) -> None:
        self.stop_event.requests += 1

    def scan_loop(self) -> None:
        next_scan = time.monotonic() + self.settings.poll_interval_seconds
        while not self.stop_event.is_set():
            remaining = next_scan - time.monotonic()
            if remaining > 0 and not self.signal_event.wait(min(remaining, 0.2)):
                continue
            self.signal_event.clear()
            if self.stop_event.is_set():
                break
            try:
                self.reconcile()
            except Exception as exc:
                self.log.error(f"Unexpected scan loop failure: {exc}")
            next_scan = time.monotonic() + self.settings.poll_interval_seconds

    def signal_scan(self) -> None:
        self.signal_event.set()

    def reconcile(self) -> None:
        if not self.reconcile_lock.acquire(blocking=False):
            return
        try:
            self.ensure_board_scaffold()
            project_map = ProjectMap.load(self.paths.projects_map_path, self.log)
            self.reactivate_done_cards()
            self.sweep_repositories(self.settings.run_once)

            if self._active_count() >= self.settings.max_agents:
                return

            for task_path in self.enumerate_step_tasks(TaskStep.BACKLOG):
                if self._active_count() >= self.settings.max_agents:
                    break
                if self.stop_event.is_set():
                    break
                try:
                    self.dispatch_backlog_card(task_path, project_map)
                except OSError as exc:
                    self.log.warn(f"Could not dispatch `{task_path}`: {exc}")
        finally:
            self.reconcile_lock.release()

    def dispatch_backlog_card(self, task_path: str, project_map: "ProjectMap") -> None:
        card = TaskCard.load(task_path, TaskStep.BACKLOG, self.paths)
        if card.repo_path and any(
            paths_overlap(card.repo_path, active) for active in self.get_active_repository_paths()
        ):
            return
        try:
            if self.agent_resolver.should_manage_manually(card):
                return
        except ValueError as exc:
            self.block_task_for_issue(card, str(exc))
            return

        if not card.project_alias.strip():
            card = card.with_updated_project_alias(ProjectAliases.BLANK_WORKSPACE_ALIAS)
            self.log.info(f"Defaulted missing Project to `{card.project_alias}` for task: {card.path}")
        repo_url = ProjectAliases.github_repo_url(card.project_alias)
        if repo_url or card.project_alias in project_map:
            assignment = ProjectAssignment.repository(card.project_alias, repo_url or project_map[card.project_alias])
        elif ProjectAliases.is_blank(card.project_alias):
            assignment = ProjectAssignment.blank()
        else:
            self.block_task_for_issue(
                card,
                f"Unknown project alias `{card.project_alias}` in projects.md. Use an alias from projects.md, "
                "a GitHub repo like `owner/repo`, or `Project: -` for an empty workspace.",
            )
            return
        self.start_or_resume_task(card, assignment)

    def ensure_board_scaffold(self) -> None:
        os.makedirs(self.paths.root, exist_ok=True)
        os.makedirs(self.paths.tasks_root, exist_ok=True)
        os.makedirs(self.paths.knowledge_root, exist_ok=True)
        should_seed_kanban = self.should_seed_kanban_config(self.paths.kanban_marker_path)
        for directory in self.paths.required_directories:
            os.makedirs(directory, exist_ok=True)

        template = Path(self.paths.task_template_path).relative_to(self.paths.root).as_posix()
        self.ensure_file_exists(
            os.path.join(self.paths.root, "README.md"),
            f"# Kanban board\n\nSee context.md for board rules and {template} for the card format.\n",
        )
        self.ensure_kanban_config(
            self.paths.kanban_marker_path,
            BoardTemplates.create_kanban_config(self.paths.kanban_folders),
            should_seed_kanban,
        )
        self.ensure_file_exists(
            self.paths.gitignore_path,
            BoardTemplates.resolve_gitignore_template(self.settings.invocation_directory),
        )
        self.ensure_file_exists(self.paths.projects_map_path, BoardTemplates.projects_template())
        self.ensure_file_exists(
            self.paths.context_path,
            BoardTemplates.resolve_context_template(self.settings.invocation_directory),
        )
        self.ensure_file_exists(
            self.paths.knowledge_readme_path,
            BoardTemplates.resolve_knowledge_readme_template(self.settings.invocation_directory),
        )
        self.ensure_file_exists(
            self.paths.task_template_path,
            BoardTemplates.resolve_task_template(self.settings.invocation_directory),
        )

    @staticmethod
    def should_seed_kanban_config(path: str) -> bool:
        if not os.path.exists(path):
            return True
        return not read_text(path).lstrip("\ufeff").strip()

    @staticmethod
    def ensure_kanban_config(path: str, content: str, should_seed: bool) -> None:
        if not should_seed and os.path.exists(path):
            return
        write_text(path, content)

    @staticmethod
    def ensure_file_exists(path: str, content: str) -> None:
        if not os.path.exists(path):
            write_text(path, content)

    def sweep_repositories(self, force: bool) -> None:
        now = time.monotonic()
        if not force and now - self.last_repository_sweep < REPOSITORY_SWEEP_INTERVAL_SECONDS:
            return
        self.last_repository_sweep = now
        active_paths = self.get_active_repository_paths()
        try:
            references = self.load_task_repository_references()
        except OSError as exc:
            self.log.warn(f"Deferred repository sweep because task references could not be read: {exc}")
            return

        # Snapshot candidates before relocating any. A checkout moved to cache in this
        # pass must not be reconsidered as an orphan under its new name.
        roots = (self.paths.projects_root, self.paths.cache_root)
        candidates = [(root, path) for root in roots for path in self.enumerate_managed_repositories(root)]
        by_path: dict[str, list[TaskRepositoryReference]] = {}
        for reference in references:
            by_path.setdefault(normalize_path(reference.repo_path), []).append(reference)

        used = active_paths.union(by_path)
        parents_of_used = {normalize_path(parent) for key in used for parent in Path(key).parents}
        for root, path in candidates:
            key = normalize_path(path)
            if key in active_paths or key in parents_of_used:
                continue
            if any(normalize_path(parent) in used for parent in Path(key).parents):
                continue
            if has_linked_git_worktrees(path):
                continue
            owners = by_path.get(key, [])
            if owners and (root == self.paths.cache_root or any(not owner.is_confirmed for owner in owners)):
                continue
            alias = os.path.basename(os.path.dirname(path))
            keep_for_reuse = owners and not ProjectAliases.is_blank(alias)
            destination_root = self.paths.cache_root if keep_for_reuse else self.paths.trash_root
            try:
                parent = self.managed_alias_directory(destination_root, alias)
                destination = make_unique_directory_path(parent, os.path.basename(path))
                self.relocate_workspace(path, destination, [owner.managed_card for owner in owners if owner.managed_card])
            except (OSError, shutil.Error, ValueError) as exc:
                self.log.warn(f"Deferred relocation of workspace `{path}`: {exc}")

    def relocate_workspace(self, source: str, destination: str, cards: list["TaskCard"]) -> None:
        self.workspace_mover.move_directory(source, destination)
        updated: list[TaskCard] = []
        try:
            for card in cards:
                card.with_updated_repo_path(destination)
                updated.append(card)
        except OSError:
            self.workspace_mover.move_directory(destination, source)
            for card in updated:
                card.with_updated_repo_path(card.repo_path or "")
            raise

    @staticmethod
    def managed_alias_directory(root: str, alias: str) -> str:
        name = sanitize_file_name(alias)
        if not name.strip(". "):
            raise ValueError(f"Invalid workspace alias: {alias!r}")
        path = os.path.join(root, name)
        if is_directory_link(path):
            raise OSError(f"Managed workspace alias is a directory link: {path}")
        return path

    def reactivate_done_cards(self) -> None:
        for task_path in self.enumerate_step_tasks(TaskStep.DONE):
            card = self.try_load_task_card(task_path, TaskStep.DONE)
            if not card or not card.has_meaningful_comments:
                continue
            normalized_task_path = normalize_path(task_path)
            comments_fingerprint = card.comments_fingerprint
            if (
                self.requeued_done_comment_fingerprints.get(normalized_task_path)
                == comments_fingerprint
            ):
                self.log.info(
                    f"Done task still has unchanged Comments after requeue, leaving it done: {task_path}"
                )
                continue
            try:
                backlog_path = self.move_task(card, TaskStep.BACKLOG)
            except OSError as exc:
                self.log.warn(f"Could not requeue `{task_path}`: {exc}")
                continue
            self.requeued_done_comment_fingerprints[normalized_task_path] = comments_fingerprint
            self.log.info(f"Requeued done task because Comments is non-empty: {backlog_path}")
            self.signal_scan()

    def try_load_task_card(self, task_path: str, expected_step: TaskStep) -> "TaskCard | None":
        try:
            return TaskCard.load(task_path, expected_step, self.paths)
        except Exception as exc:
            self.log.warn(f"Skipping unreadable task `{task_path}`: {exc}")
            return None

    def start_or_resume_task(
        self, backlog_card: "TaskCard", assignment: ProjectAssignment
    ) -> None:
        if self.stop_event.is_set():
            return
        try:
            self.log.info(
                f"Provisioning repository for task before moving it to doing: {backlog_card.path}"
            )
            repo_path = self.ensure_working_repository(backlog_card, assignment)
        except ShutdownRequested:
            self.log.info(
                f"Shutdown requested; leaving task in backlog after interrupted provisioning: {backlog_card.path}"
            )
            return
        except Exception as exc:
            self.log.error(f"Repository provisioning failed for `{backlog_card.path}`: {exc}")
            self.block_task_for_issue(backlog_card, f"Repository provisioning failed: {exc}")
            return

        if self.stop_event.is_set():
            self.log.info(
                f"Shutdown requested; leaving task in backlog after repository provisioning: {backlog_card.path}"
            )
            return

        doing_path = self.move_task(backlog_card, TaskStep.DOING)
        doing_card = TaskCard.load(doing_path, TaskStep.DOING, self.paths)
        if self.stop_event.is_set():
            restored_path = self.move_task(doing_card, TaskStep.BACKLOG)
            self.log.info(
                f"Shutdown requested after moving task to doing; restored task to backlog: {restored_path}"
            )
            return

        try:
            agent_kind = self.agent_resolver.select_agent_kind(doing_card)
        except Exception as exc:
            self.block_task_for_issue(doing_card, str(exc))
            return

        active_agent = ActiveAgent(
            doing_card.path, repo_path, doing_card.agent_id or "", agent_kind
        )
        with self.active_agents_lock:
            if doing_card.path in self.active_agents:
                self.log.warn(f"Task is already active, skipping duplicate start: {doing_card.path}")
                return
            self.active_agents[doing_card.path] = active_agent

        def record_session(session_id: str) -> None:
            nonlocal doing_card
            if session_id and session_id != doing_card.agent_id:
                doing_card = doing_card.with_updated_agent_id(session_id, agent_kind)

        def run_agent() -> None:
            try:
                if self.stop_event.is_set():
                    raise ShutdownRequested("shutdown before the agent started")
                run_mode = AgentRunMode.RESUME if doing_card.agent_id else AgentRunMode.NEW
                prompt = PromptFactory.build(
                    self.paths.root, doing_card.path, repo_path, run_mode, agent_kind
                )
                runner = AgentRunner.create(agent_kind, self.settings, self.paths, self.log)
                runner.shutdown = self.stop_event
                result = runner.run(
                    doing_card,
                    repo_path,
                    prompt,
                    record_session,
                )
                record_session(result.session_id)
                self.stop_event.check_force()
                self.handle_agent_completion(doing_card, result, agent_kind)
            except Exception as exc:
                if isinstance(exc, ShutdownRequested) or self.stop_event.requests >= 2:
                    restored = self.move_task(doing_card, TaskStep.BACKLOG)
                    self.log.info(f"Interrupted task returned to backlog: {restored}")
                else:
                    self.log.error(f"Agent failure for `{doing_card.path}`: {exc}")
                    self.block_task_for_issue(
                        doing_card,
                        f"runner.py failure while running {agent_kind.value}: {exc}",
                    )
            finally:
                with self.active_agents_lock:
                    self.active_agents.pop(doing_card.path, None)
                self.signal_scan()

        thread = threading.Thread(target=run_agent, name=f"kanban-{agent_kind.value}", daemon=False)
        try:
            thread.start()
        except RuntimeError as exc:
            with self.active_agents_lock:
                self.active_agents.pop(doing_card.path, None)
            self.block_task_for_issue(doing_card, f"Could not start worker: {exc}")
            return
        self.agent_threads = [worker for worker in self.agent_threads if worker.is_alive()]
        self.agent_threads.append(thread)

    def ensure_working_repository(
        self, card: "TaskCard", assignment: ProjectAssignment
    ) -> str:
        repo_base_dir = self.managed_alias_directory(self.paths.projects_root, assignment.workspace_alias)
        preferred_name = sanitize_file_name(os.path.splitext(card.file_name)[0]).rstrip(". ") or "item"
        active = self.get_active_repository_paths()

        if card.repo_path and os.path.isdir(card.repo_path):
            recorded_path = os.path.abspath(card.repo_path)
            if any(paths_overlap(recorded_path, other) for other in active):
                raise RuntimeError(f"Workspace is in use by another running task: {recorded_path}")
            if (
                not assignment.uses_blank_workspace
                and path_startswith(recorded_path, self.paths.cache_root)
                and not has_linked_git_worktrees(recorded_path)
            ):
                cache_parent = os.path.dirname(recorded_path)
                if (
                    not path_equals(os.path.dirname(cache_parent), self.paths.cache_root)
                    or is_directory_link(cache_parent)
                    or is_directory_link(recorded_path)
                ):
                    raise ValueError(f"Recorded cache path is not a managed checkout: {recorded_path}")
                owners = self.load_task_repository_references()
                cards = self.cache_cards_for_restore(recorded_path, card, owners)
                if cards is not None:
                    restored = make_unique_directory_path(repo_base_dir, preferred_name)
                    self.relocate_workspace(recorded_path, restored, cards)
                    recorded_path = restored
            if not assignment.uses_blank_workspace:
                GitCli.refresh(recorded_path, self.log, self.stop_event)
            return recorded_path

        workspace = make_unique_directory_path(repo_base_dir, preferred_name)
        if assignment.uses_blank_workspace:
            os.mkdir(workspace)
            card.with_updated_repo_path(workspace)
            return workspace

        cache_parent = self.managed_alias_directory(self.paths.cache_root, assignment.workspace_alias)
        candidates = self.enumerate_reusable_cache_repositories(cache_parent) if os.path.isdir(cache_parent) else []
        references = []
        if candidates:
            try:
                references = self.load_task_repository_references()
            except OSError as exc:
                self.log.warn(f"Skipping cache reuse because task references could not be read: {exc}")
                candidates = []
        for cached in candidates:
            if any(paths_overlap(cached, other) for other in active):
                continue
            cards = self.cache_cards_for_restore(cached, card, references)
            if cards is None:
                continue
            try:
                self.relocate_workspace(cached, workspace, cards)
            except (OSError, shutil.Error) as exc:
                if os.path.lexists(workspace):
                    raise
                self.log.warn(f"Could not restore cached checkout `{cached}`: {exc}")
                continue
            GitCli.refresh(workspace, self.log, self.stop_event)
            return workspace

        self.log.info(f"Cloning fresh repository for task `{card.path}` into `{workspace}`.")
        GitCli.clone(assignment.repo_url or "", workspace, self.log, self.stop_event)
        card.with_updated_repo_path(workspace)
        return workspace

    @staticmethod
    def cache_cards_for_restore(
        path: str, card: "TaskCard", references: list[TaskRepositoryReference]
    ) -> list["TaskCard"] | None:
        cards = [card]
        for reference in references:
            if path_equals(reference.task_path, card.path) or not paths_overlap(reference.repo_path, path):
                continue
            if not reference.is_confirmed or not path_equals(reference.repo_path, path):
                return None
            if reference.managed_card:
                cards.append(reference.managed_card)
        return cards

    def enumerate_reusable_cache_repositories(self, cache_project_dir: str) -> list[str]:
        try:
            names = os.listdir(cache_project_dir)
        except OSError as exc:
            self.log.warn(f"Skipped cache directory because it is inaccessible: {cache_project_dir}. {exc}")
            return []

        candidates: list[tuple[float, str]] = []
        for name in names:
            path = os.path.join(cache_project_dir, name)
            try:
                if is_directory_link(path) or not os.path.isdir(os.path.join(path, ".git")):
                    continue
                if not has_linked_git_worktrees(path):
                    candidates.append((os.path.getmtime(path), path))
            except OSError as exc:
                self.log.warn(f"Skipped cached repo metadata because it is inaccessible: {path}. {exc}")

        candidates.sort(key=lambda item: item[0], reverse=True)
        return [path for _, path in candidates]

    def handle_agent_completion(
        self, card: "TaskCard", result: AgentRunResult, agent_kind: AgentKind
    ) -> None:
        if result.exit_code != 0:
            detail = result.failure_detail
            self.block_task_for_issue(
                card,
                f"{agent_kind.value} exited with code {result.exit_code}."
                + (f" {detail}" if detail else " Check logs for details."),
            )
            return

        status = PromptFactory.parse_status(result.final_agent_message)
        if status == AgentOutcome.DONE:
            done_path = self.move_task(card, TaskStep.DONE)
            self.log.info(f"Task completed: {done_path}")
            self.notifications.show("Task complete", os.path.basename(done_path), done_path)
            return

        if status == AgentOutcome.BLOCKED:
            blocked_summary = PromptFactory.parse_summary(result.final_agent_message)
            if blocked_summary:
                reloaded = TaskCard.load(card.path, TaskStep.DOING, self.paths)
                if not reloaded.has_meaningful_comments:
                    card = reloaded.append_comment_topic(
                        f"[{agent_kind.value}] {blocked_summary}"
                    )
            blocked_path = self.move_task(card, TaskStep.BLOCKED)
            self.log.info(f"Task blocked: {blocked_path}")
            self.notifications.show("Task blocked", os.path.basename(blocked_path), blocked_path)
            return

        reloaded = TaskCard.load(card.path, TaskStep.DOING, self.paths)
        if reloaded.has_meaningful_comments:
            inferred_blocked_path = self.move_task(card, TaskStep.BLOCKED)
            self.log.warn(
                f"No explicit status; inferred blocked from non-empty Comments: {inferred_blocked_path}"
            )
            self.notifications.show(
                "Task blocked", os.path.basename(inferred_blocked_path), inferred_blocked_path
            )
            return

        self.block_task_for_issue(
            card, "Agent finished without a parseable `ORCHESTRATOR_STATUS:` line."
        )

    def block_task_for_issue(self, card: "TaskCard", issue: str) -> None:
        try:
            updated_card = card.append_comment_topic(f"[runner.py] {issue}")
            blocked_path = self.move_task(updated_card, TaskStep.BLOCKED)
        except OSError as exc:
            self.log.error(f"Could not record a blocker for `{card.path}`: {exc}. Reason: {issue}")
            return
        self.log.warn(f"Moved task to blocked: {blocked_path}. Reason: {issue}")
        self.notifications.show("Task blocked", os.path.basename(blocked_path), blocked_path)

    def move_task(self, card: "TaskCard", destination_step: TaskStep) -> str:
        if card.step == destination_step:
            return card.path

        source_step_dir = self.paths.step_directories[card.step]
        relative = os.path.relpath(card.path, source_step_dir)
        destination_path = os.path.join(self.paths.step_directories[destination_step], relative)
        os.makedirs(os.path.dirname(destination_path), exist_ok=True)

        if os.path.exists(destination_path):
            destination_path = make_unique_file_path(destination_path)

        self.workspace_mover.move_file(card.path, destination_path)
        self.log.info(f"Moved task: {card.path} -> {destination_path}")
        return destination_path

    def enumerate_step_tasks(self, step: TaskStep) -> list[str]:
        root = self.paths.step_directories[step]
        if not os.path.isdir(root):
            return []
        result: list[str] = []
        for current_root, _dirs, files in os.walk(root):
            for file_name in files:
                if file_name.lower().endswith(".md"):
                    result.append(os.path.join(current_root, file_name))
        result.sort(key=os.path.normcase)
        if step == TaskStep.BACKLOG and len(result) > 1:
            try:
                priorities = backlog_priorities(read_text(self.paths.kanban_marker_path))
            except OSError as exc:
                self.log.warn(f"Could not read backlog priorities: {exc}")
            else:
                result.sort(key=lambda path: priorities.get(
                    os.path.normcase(os.path.relpath(path, root)), len(priorities)
                ))
        return result

    def load_task_repository_references(self) -> list[TaskRepositoryReference]:
        references: list[TaskRepositoryReference] = []

        def raise_walk_error(exc: OSError) -> None:
            raise exc

        infrastructure = {"projects", "cache", "trash", "logs", "knowledge", "__pycache__"}
        for current_root, dirs, files in os.walk(self.paths.tasks_root, onerror=raise_walk_error):
            if self.paths.uses_root_board and current_root == self.paths.tasks_root:
                dirs[:] = [name for name in dirs if not name.startswith(".") and name.lower() not in infrastructure]
            for file_name in sorted(files):
                if not file_name.lower().endswith(".md"):
                    continue
                task_path = os.path.join(current_root, file_name)
                if self.is_task_template_path(task_path):
                    continue
                content = read_board_markdown(task_path)
                repo_path = TaskCard.read_metadata_value(content, "Repo")
                if not repo_path:
                    continue
                step = self.try_infer_managed_task_step(task_path)
                card = TaskCard(task_path, step, self.paths, content) if step else None
                references.append(TaskRepositoryReference(
                    task_path, os.path.abspath(repo_path), step == TaskStep.CONFIRMED, card,
                ))
        return references

    def try_infer_managed_task_step(self, task_path: str) -> TaskStep | None:
        for step, directory in self.paths.step_directories.items():
            if path_startswith(task_path, directory):
                return step
        return None

    @staticmethod
    def is_task_template_path(task_path: str) -> bool:
        file_name = os.path.basename(task_path).lower()
        return file_name in {"template.md", "template-human.md"}

    def get_active_repository_paths(self) -> set[str]:
        with self.active_agents_lock:
            return {
                normalize_path(agent.repo_path)
                for agent in self.active_agents.values()
            }

    def _active_count(self) -> int:
        with self.active_agents_lock:
            return len(self.active_agents)

    def enumerate_managed_repositories(self, root: str) -> list[str]:
        if not os.path.isdir(root):
            return []
        result: list[str] = []
        try:
            alias_names = sorted(os.listdir(root), key=str.lower if IS_WINDOWS else None)
        except OSError as exc:
            self.log.warn(f"Skipped managed repository root because it is inaccessible: {root}. {exc}")
            return []

        for alias_name in alias_names:
            alias_dir = os.path.join(root, alias_name)
            try:
                if is_directory_link(alias_dir) or not os.path.isdir(alias_dir):
                    continue
                repo_names = sorted(os.listdir(alias_dir), key=str.lower if IS_WINDOWS else None)
            except OSError as exc:
                self.log.warn(f"Skipped managed repository alias because it is inaccessible: {alias_dir}. {exc}")
                continue

            for repo_name in repo_names:
                repo_dir = os.path.join(alias_dir, repo_name)
                try:
                    if not is_directory_link(repo_dir) and os.path.isdir(repo_dir):
                        result.append(os.path.abspath(repo_dir))
                except OSError as exc:
                    self.log.warn(f"Skipped managed repository because it is inaccessible: {repo_dir}. {exc}")
        return result

    def _join_agent_threads(self) -> None:
        announced = 0
        for thread in list(self.agent_threads):
            while thread.is_alive():
                if self.stop_event.requests > announced:
                    announced = self.stop_event.requests
                    if announced == 1:
                        self.log.info("Waiting for active agents. Press Ctrl+C again to stop them and return their cards to backlog.")
                    else:
                        self.log.info("Stopping active agents and returning interrupted cards to backlog.")
                thread.join(timeout=0.2)


class WorkspaceMoveBridge:
    def __init__(self, board_root: str, log: LogSink) -> None:
        self.board_root = os.path.abspath(board_root)
        self.log = log

    def move_file(self, source_path: str, destination_path: str) -> None:
        self._move_entry(source_path, destination_path, "file", os.path.isfile)

    def move_directory(self, source_path: str, destination_path: str) -> None:
        if path_equals(source_path, destination_path):
            return
        os.makedirs(os.path.dirname(destination_path), exist_ok=True)
        os.rename(source_path, destination_path)
        self.log.info(
            f"Moved directory via direct filesystem rename: `{source_path}` -> `{destination_path}`"
        )

    def _move_entry(
        self,
        source_path: str,
        destination_path: str,
        entry_type: str,
        exists: Callable[[str], bool],
    ) -> None:
        if path_equals(source_path, destination_path):
            return

        result = self._try_move_via_extension(source_path, destination_path, entry_type)
        if result == "moved":
            self.log.info(
                f"Moved {entry_type} via VS Code extension: `{source_path}` -> `{destination_path}`"
            )
            return
        if result == "asked" and self._wait_for_move_completion(
            source_path, destination_path, exists
        ):
            self.log.info(
                f"Moved {entry_type} via VS Code extension (verified): `{source_path}` -> `{destination_path}`"
            )
            return

        os.makedirs(os.path.dirname(destination_path), exist_ok=True)
        try:
            shutil.move(source_path, destination_path)
        except (OSError, shutil.Error):
            if result == "asked" and not exists(source_path) and exists(destination_path):
                self.log.info(
                    f"Moved {entry_type} via VS Code extension (late verified): `{source_path}` -> `{destination_path}`"
                )
                return
            raise
        fallback_reason = "extension asked, no successful response" if result == "asked" else "extension not reached"
        self.log.info(
            f"Moved {entry_type} via direct filesystem move ({fallback_reason}): `{source_path}` -> `{destination_path}`"
        )

    def _wait_for_move_completion(
        self,
        source_path: str,
        destination_path: str,
        exists: Callable[[str], bool],
    ) -> bool:
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            if not exists(source_path) and exists(destination_path):
                return True
            time.sleep(0.05)
        return not exists(source_path) and exists(destination_path)

    def _try_move_via_extension(
        self, source_path: str, destination_path: str, entry_type: str
    ) -> str:
        if not IS_WINDOWS:
            return "unavailable"

        result_box: dict[str, str] = {}

        def worker() -> None:
            result_box["result"] = self._try_move_via_extension_blocking(
                source_path, destination_path, entry_type
            )

        thread = threading.Thread(target=worker, daemon=True)
        thread.start()
        thread.join(1.25)
        if thread.is_alive():
            return "asked"
        return result_box.get("result", "unavailable")

    def _try_move_via_extension_blocking(
        self, source_path: str, destination_path: str, entry_type: str
    ) -> str:
        pipe_path = rf"\\.\pipe\{workspace_move_pipe_name(self.board_root)}"
        request = {
            "version": 1,
            "command": "move",
            "boardRoot": self.board_root,
            "sourcePath": os.path.abspath(source_path),
            "destinationPath": os.path.abspath(destination_path),
            "entryType": entry_type,
        }
        request_line = json.dumps(request, separators=(",", ":")) + "\n"
        try:
            with open(pipe_path, "r+b", buffering=0) as pipe:
                pipe.write(request_line.encode(ENCODING))
                chunks: list[bytes] = []
                started = time.monotonic()
                while time.monotonic() - started < 1.0:
                    chunk = pipe.read(1)
                    if not chunk:
                        break
                    if chunk == b"\n":
                        break
                    chunks.append(chunk)
                if not chunks:
                    return "asked"
                response = json.loads(b"".join(chunks).decode(ENCODING, errors="replace"))
                if response.get("ok") is True:
                    return "moved"
                if response.get("error"):
                    self.log.warn(
                        f"VS Code move bridge rejected {entry_type} move `{source_path}` -> `{destination_path}`: {response.get('error')}"
                    )
                return "asked"
        except Exception:
            return "unavailable"


class RunnerStatusServer:
    def __init__(
        self,
        root_path: str,
        kanban_path: str,
        log: LogSink,
        active_agent_count: Callable[[], int],
    ) -> None:
        self.root_path = os.path.abspath(root_path)
        self.normalized_root_path = normalize_path(self.root_path)
        self.kanban_path = os.path.abspath(kanban_path)
        self.log = log
        self.active_agent_count = active_agent_count
        self.process_id = os.getpid()
        self.started_at_utc = utc_now_iso()
        self.stop_event = threading.Event()
        self.socket: socket.socket | None = None
        self.thread: threading.Thread | None = None
        self.port = 0

    def check_or_start(self, *, listen: bool) -> bool:
        if self.socket is not None:
            return True
        self.stop_event.clear()
        for port in candidate_status_ports(self.root_path):
            listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                    listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                else:
                    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                listener.bind(("127.0.0.1", port))
                if not listen:
                    # Older watch processes advertise ownership only through a status endpoint.
                    listener.close()
                    continue
                listener.listen()
                listener.settimeout(0.5)
                self.socket = listener
                self.port = port
                self.thread = threading.Thread(target=self._accept_loop, daemon=True)
                self.thread.start()
                self.log.info(f"Runner status endpoint listening on 127.0.0.1:{port}")
                return True
            except OSError:
                listener.close()
                existing = self._read_existing_status(port)
                if (
                    existing
                    and existing.get("kind") == "kanban-runner-status"
                    and existing.get("normalizedRootPath") == self.normalized_root_path
                ):
                    existing_pid = existing.get("processId")
                    self.log.warn(
                        f"Runner for `{self.root_path}` is already listening on 127.0.0.1:{port}"
                        + (f" (pid {existing_pid})" if existing_pid else "")
                        + "; exiting duplicate runner."
                    )
                    return False
        if listen:
            self.log.warn("Failed to start runner status endpoint; all candidate localhost ports are in use.")
        return True

    def _read_existing_status(self, port: int) -> dict[str, object] | None:
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.25) as client:
                client.settimeout(0.5)
                with client.makefile("rb") as stream:
                    data = stream.readline(8192).decode(ENCODING, "replace").strip()
        except OSError:
            return None
        if not data:
            return None
        line = data.splitlines()[0]
        try:
            payload = json.loads(line)
        except json.JSONDecodeError:
            return None
        return payload if isinstance(payload, dict) else None

    def stop(self) -> None:
        self.stop_event.set()
        if self.socket is not None:
            try:
                self.socket.close()
            except OSError:
                pass
        if self.thread is not None:
            self.thread.join(timeout=1.0)
        self.socket = None
        self.thread = None

    def _accept_loop(self) -> None:
        while not self.stop_event.is_set() and self.socket is not None:
            try:
                client, _addr = self.socket.accept()
            except TimeoutError:
                continue
            except OSError:
                break
            client.settimeout(0.5)
            self._write_status(client)

    def _write_status(self, client: socket.socket) -> None:
        with client:
            payload = {
                "version": 1,
                "kind": "kanban-runner-status",
                "rootPath": self.root_path,
                "normalizedRootPath": self.normalized_root_path,
                "kanbanPath": self.kanban_path,
                "processId": self.process_id,
                "startedAtUtc": self.started_at_utc,
                "updatedAtUtc": utc_now_iso(),
                "port": self.port,
                "activeAgentCount": self.active_agent_count(),
            }
            try:
                client.sendall((json.dumps(payload) + "\n").encode(ENCODING))
            except OSError:
                pass


class AgentResolver:
    def __init__(self, settings: OrchestratorSettings, log: LogSink) -> None:
        self.settings = settings
        self.log = log
        self._auto_agent: AgentKind | None = None

    def should_manage_manually(self, card: "TaskCard") -> bool:
        if has_manual_agent_tag(card.tags):
            return True
        if self.settings.default_agent != MANUAL_AGENT_VALUE:
            return False
        if card.agent_id:
            return False
        if agent_kind_from_value(card.agent_kind_value):
            return False
        if agent_kind_from_tags(card.tags):
            return False
        model_spec = card.model_spec
        return not bool(model_spec and model_spec.agent_kind)

    def select_agent_kind(self, card: "TaskCard") -> AgentKind:
        if has_manual_agent_tag(card.tags):
            raise ValueError(
                "Task is tagged manual/human, so it is user-managed and should not be assigned to an agent."
            )
        stored_agent = agent_kind_from_value(card.agent_kind_value)
        id_agent = agent_kind_from_agent_id(card.agent_id)
        if card.agent_id:
            if id_agent in {AgentKind.CODEX, AgentKind.KIMI, AgentKind.OPENCODE, AgentKind.DEVIN}:
                resume_agent = id_agent
            elif stored_agent:
                resume_agent = stored_agent
            elif (
                id_agent == AgentKind.CLAUDE
                and card.repo_path
                and DeepCodeSessions.session_file(card.repo_path, card.agent_id)
            ):
                resume_agent = AgentKind.DEEPSEEK
            else:
                resume_agent = id_agent
            if resume_agent:
                self.ensure_agent_available(resume_agent)
                return resume_agent

        model_spec = card.model_spec
        tagged_agent = agent_kind_from_tags(card.tags)
        if tagged_agent:
            self.ensure_model_matches_agent(model_spec, tagged_agent, "Tags")
            self.ensure_agent_available(tagged_agent)
            self.log.info(f"Task `{card.path}` selected agent from tag: {tagged_agent.value}")
            return tagged_agent
        if stored_agent:
            self.ensure_model_matches_agent(model_spec, stored_agent, "Agent Kind")
            self.ensure_agent_available(stored_agent)
            return stored_agent
        if model_spec and model_spec.agent_kind:
            self.ensure_agent_available(model_spec.agent_kind)
            self.log.info(
                f"Task `{card.path}` selected agent from Model: {model_spec.agent_kind.value}"
            )
            return model_spec.agent_kind
        if self.settings.default_agent == MANUAL_AGENT_VALUE:
            raise ValueError(
                "Default agent is manual. Add an agent tag or an agent-prefixed Model: value to let the runner manage this task."
            )
        if self.settings.default_agent:
            self.ensure_agent_available(self.settings.default_agent)
            return self.settings.default_agent
        return self.detect_default_agent()

    def ensure_model_matches_agent(
        self,
        model_spec: ModelSpec | None,
        agent_kind: AgentKind,
        source: str,
    ) -> None:
        if model_spec and model_spec.agent_kind and model_spec.agent_kind != agent_kind:
            raise ValueError(
                f"`Model: {model_spec.raw}` requests `{model_spec.agent_kind.value}`, "
                f"but `{source}` selects `{agent_kind.value}`."
            )

    def detect_default_agent(self) -> AgentKind:
        if self._auto_agent:
            return self._auto_agent
        for kind in [
            AgentKind.CLAUDE,
            AgentKind.CODEX,
            AgentKind.OPENCODE,
            AgentKind.KIMI,
            AgentKind.DEEPSEEK,
            AgentKind.DEVIN,
        ]:
            if self.is_agent_available(kind):
                self._auto_agent = kind
                self.log.info(f"Auto-detected default agent: {kind.value}")
                return kind
        raise FileNotFoundError(
            "No supported agent executable was found. Install Claude Code, Codex, opencode, Kimi CLI, Deep Code, or Devin CLI, or configure `kanban.defaultAgent` and the matching executable setting."
        )

    def ensure_agent_available(self, kind: AgentKind) -> None:
        if not self.is_agent_available(kind):
            executable = self.executable_for(kind)
            raise FileNotFoundError(
                f"Task requested `{kind.value}`, but `{executable}` was not found. Install it or update the matching executable setting."
            )

    def is_agent_available(self, kind: AgentKind) -> bool:
        try:
            ToolPaths.resolve_executable(self.executable_for(kind), kind)
            return True
        except FileNotFoundError:
            return False

    def executable_for(self, kind: AgentKind) -> str:
        if kind == AgentKind.CLAUDE:
            return self.settings.claude_executable
        if kind == AgentKind.KIMI:
            return self.settings.kimi_executable
        if kind == AgentKind.DEEPSEEK:
            return self.settings.deepseek_executable
        if kind == AgentKind.OPENCODE:
            return self.settings.opencode_executable
        if kind == AgentKind.DEVIN:
            return self.settings.devin_executable
        return self.settings.codex_executable


class AgentRunner:
    def __init__(self, settings: OrchestratorSettings, paths: BoardPaths, log: LogSink) -> None:
        self.settings = settings
        self.paths = paths
        self.log = log
        self.shutdown = RunnerShutdown()

    @staticmethod
    def create(
        kind: AgentKind, settings: OrchestratorSettings, paths: BoardPaths, log: LogSink
    ) -> "AgentRunner":
        if kind == AgentKind.CLAUDE:
            return ClaudeRunner(settings, paths, log)
        if kind == AgentKind.KIMI:
            return KimiRunner(settings, paths, log)
        if kind == AgentKind.DEEPSEEK:
            return DeepSeekRunner(settings, paths, log)
        if kind == AgentKind.OPENCODE:
            return OpencodeRunner(settings, paths, log)
        if kind == AgentKind.DEVIN:
            return DevinRunner(settings, paths, log)
        return CodexRunner(settings, paths, log)

    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        raise NotImplementedError

    def model_spec_for(self, card: "TaskCard", agent_kind: AgentKind) -> ModelSpec | None:
        if card.agent_id:
            return None
        return card.model_spec or self.settings.default_models.get(agent_kind)

    def _run_process(
        self,
        args: list[str],
        repo_path: str,
        prompt: str,
        parse_line: Callable[[str, dict[str, str]], None],
        label: str,
        on_session_started: Callable[[str], None] | None,
        write_prompt_to_stdin: bool = True,
        redacted_arg_indexes: set[int] | None = None,
        discover_session_id: Callable[[], str | None] | None = None,
        session_discovery_timeout_seconds: float = 30.0,
        env_overrides: dict[str, str] | None = None,
    ) -> AgentRunResult:
        redacted = redacted_arg_indexes or set()
        log_args = [
            "<prompt>" if index in redacted else arg
            for index, arg in enumerate(args)
        ]
        self.log.info(f"Starting {label}: {' '.join(quote_arg(arg) for arg in log_args)}")
        with owned_agent_process(
            self.shutdown,
            args,
            cwd=repo_path,
            env={**os.environ, **env_overrides} if env_overrides else None,
            stdin=subprocess.PIPE if write_prompt_to_stdin else subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding=ENCODING,
            errors="replace",
        ) as (process, kill_tree):
            return self._communicate(
                process, kill_tree, prompt, parse_line, label, on_session_started,
                discover_session_id, session_discovery_timeout_seconds,
            )

    def _communicate(
        self, process: subprocess.Popen, kill_tree: Callable[[], None],
        prompt: str, parse_line: Callable[[str, dict[str, str]], None], label: str,
        on_session_started: Callable[[str], None] | None,
        discover_session_id: Callable[[], str | None] | None,
        session_discovery_timeout_seconds: float,
    ) -> AgentRunResult:
        stdout_lines: deque[str] = deque(maxlen=OUTPUT_TAIL_LINES)
        stderr_lines: deque[str] = deque(maxlen=OUTPUT_TAIL_LINES)
        state = {"session_id": "", "final_agent_message": ""}
        reported_session_id = ""
        session_lock = threading.Lock()
        discovery_stop = threading.Event()
        worker_errors: list[Exception] = []

        def report_session_id(session_id: str) -> None:
            nonlocal reported_session_id
            if not session_id:
                return
            with session_lock:
                if reported_session_id:
                    return
                reported_session_id = session_id
                discovery_stop.set()
            if on_session_started:
                on_session_started(session_id)

        assert process.stdout is not None
        assert process.stderr is not None

        def read_stdout() -> None:
            for raw_line in process.stdout:
                line = raw_line.rstrip("\r\n")
                stdout_lines.append(output_excerpt(line))
                parse_line(line, state)
                report_session_id(state.get("session_id", ""))

        def read_stderr() -> None:
            for raw_line in process.stderr:
                line = raw_line.rstrip("\r\n")
                stderr_lines.append(output_excerpt(line))
                self.log.warn(f"{label} stderr: {line}")

        def discover_session() -> None:
            assert discover_session_id is not None
            deadline = time.monotonic() + session_discovery_timeout_seconds
            while not discovery_stop.is_set() and time.monotonic() < deadline:
                session_id = discover_session_id()
                if session_id:
                    report_session_id(session_id)
                    return
                discovery_stop.wait(max(0, min(0.5, deadline - time.monotonic())))
            if not discovery_stop.is_set() and process.poll() is None:
                self.log.warn(
                    f"{label} did not report a session id within "
                    f"{session_discovery_timeout_seconds:g} seconds; terminating it so the task can be retried."
                )
                kill_tree()

        def run_worker(work: Callable[[], None]) -> None:
            try:
                work()
            except Exception as exc:
                worker_errors.append(exc)
                kill_tree()

        def write_prompt() -> None:
            if process.stdin is not None:
                try:
                    with process.stdin:
                        process.stdin.write(prompt)
                except OSError as exc:
                    # Windows can report EINVAL when the child closes its stdin.
                    if not isinstance(exc, BrokenPipeError) and not (IS_WINDOWS and exc.errno == errno.EINVAL):
                        raise

        workers = [read_stdout, read_stderr]
        if process.stdin is not None:
            workers.append(write_prompt)
        if discover_session_id:
            workers.append(discover_session)
        threads: list[threading.Thread] = []
        try:
            for work in workers:
                thread = threading.Thread(target=run_worker, args=(work,), name=f"{label}-{work.__name__}")
                thread.start()
                threads.append(thread)
            while process.poll() is None:
                self.shutdown.check_force()
                try:
                    process.wait(timeout=0.2)
                except subprocess.TimeoutExpired:
                    pass
        finally:
            discovery_stop.set()
            if process.poll() is None:
                kill_tree()
            exit_code = process.wait()
            killed = False
            for thread in threads:
                while thread.is_alive():
                    if self.shutdown.requests >= 2 and not killed:
                        kill_tree()  # A descendant can hold a pipe after the leader has exited.
                        killed = True
                    thread.join(timeout=0.2)
            for stream in (process.stdin, process.stdout, process.stderr):
                if stream is not None and not stream.closed:
                    stream.close()
        self.shutdown.check_force()
        if worker_errors:
            raise worker_errors[0]

        for line in stdout_lines:
            self.log.info(f"{label} stdout: {line}")

        return AgentRunResult(
            exit_code,
            reported_session_id,
            state.get("final_agent_message", ""),
            list(stdout_lines),
            list(stderr_lines),
            state.get("failure_detail", ""),
        )


class CodexRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.codex_executable, AgentKind.CODEX
        )
        model_spec = self.model_spec_for(card, AgentKind.CODEX)
        if card.agent_id:
            args = [
                executable,
                "exec",
                "resume",
                card.agent_id,
                "--json",
                *codex_mode_arguments(self.settings.codex_mode),
                "-",
            ]
        else:
            args = [
                executable,
                "exec",
                *codex_model_arguments(model_spec),
                "--json",
                "-C",
                repo_path,
                "--add-dir",
                self.paths.root,
                *codex_mode_arguments(self.settings.codex_mode),
                "-",
            ]
        return self._run_process(
            args, repo_path, prompt, parse_codex_json_line, "Codex", on_session_started
        )


class ClaudeRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.claude_executable, AgentKind.CLAUDE
        )
        model_spec = self.model_spec_for(card, AgentKind.CLAUDE)
        if model_spec and model_spec.effort == "ultra":
            self.log.warn(
                "Claude does not support `ultra` effort; using `max` for "
                f"`Model: {model_spec.raw}`."
            )
        args = [
            executable,
            "--print",
            "--verbose",
            "--output-format",
            "stream-json",
            "--input-format",
            "text",
            "--add-dir",
            self.paths.root,
            *claude_model_arguments(model_spec),
            *claude_permission_arguments(self.settings.codex_mode),
        ]
        if card.agent_id:
            args.extend(["--resume", card.agent_id])
        return self._run_process(
            args, repo_path, prompt, parse_claude_json_line, "Claude", on_session_started
        )


class KimiRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.kimi_executable, AgentKind.KIMI
        )
        model_spec = self.model_spec_for(card, AgentKind.KIMI)
        existing_session_ids = KimiSessions.session_ids_for_workdir(repo_path)
        self.ensure_kimi_workspace_trusted(repo_path)
        self.ensure_kimi_workspace_trusted(self.paths.root)
        args = [
            executable,
            *kimi_model_arguments(model_spec),
            "-p",
            prompt,
            "--output-format",
            "stream-json",
            "--add-dir",
            self.paths.root,
        ]
        if card.agent_id:
            args.extend(["--session", card.agent_id])
        return self._run_process(
            args,
            repo_path,
            prompt,
            parse_kimi_json_line,
            "Kimi",
            on_session_started,
            write_prompt_to_stdin=False,
            redacted_arg_indexes={args.index(prompt)},
            discover_session_id=(
                None
                if card.agent_id
                else lambda: KimiSessions.find_new_session_id_for_workdir(
                    repo_path, existing_session_ids
                )
            ),
            env_overrides=kimi_environment(model_spec),
        )

    def ensure_kimi_workspace_trusted(self, work_dir: str) -> None:
        try:
            trust_kimi_workspace(work_dir)
        except OSError as exc:
            self.log.warn(f"Could not pre-trust Kimi workspace `{work_dir}`: {exc}")


class OpencodeRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.opencode_executable, AgentKind.OPENCODE
        )
        model_spec = card.model_spec or (
            None if card.agent_id else self.settings.default_models.get(AgentKind.OPENCODE)
        )
        sessions = OpencodeSessions(executable, self.shutdown)
        existing_session_ids = sessions.session_ids_for_workdir(repo_path) if not card.agent_id else set()
        prompt_file = os.path.join(
            repo_path, f".kanban-runner-prompt-{hash_path(card.path)}.md"
        )
        write_text(prompt_file, prompt)
        exclude_local_git_path(repo_path, ".kanban-runner-prompt-*.md")
        prompt_arg = (
            f"Read and follow the attached runner prompt file `{prompt_file}`. "
            "It contains the kanban task file content, board root, repository path, README, and context. "
            "Do not ask what the task is or where runner.py, the board, task file, or repository are; read that file first. "
            "Do not modify the prompt file."
        )
        args = [
            executable,
            "run",
            "--format",
            "json",
            "--dir",
            repo_path,
            "-f",
            prompt_file,
            *opencode_model_arguments(model_spec),
            *opencode_permission_arguments(self.settings.codex_mode),
        ]
        if card.agent_id:
            args.extend(["--session", card.agent_id])
        else:
            args.extend(["--title", task_title(card)])
        args.append(prompt_arg)
        result = self._run_process(
            args,
            repo_path,
            prompt_arg,
            parse_opencode_json_line,
            "opencode",
            on_session_started,
            write_prompt_to_stdin=False,
            redacted_arg_indexes={args.index(prompt_arg)},
            discover_session_id=(
                None
                if card.agent_id
                else lambda: sessions.find_new_session_id_for_workdir(
                    repo_path, existing_session_ids
                )
            ),
        )
        if not result.final_agent_message:
            session_id = result.session_id or card.agent_id
            final_message = sessions.final_assistant_message(session_id)
            if final_message:
                result = replace(result, final_agent_message=final_message)

        # Keep the attachment for failed or blocked sessions resumed in OpenCode.
        if result.exit_code == 0 and PromptFactory.parse_status(result.final_agent_message) == AgentOutcome.DONE:
            try:
                os.remove(prompt_file)
            except OSError:
                pass
        return result


class DevinRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.devin_executable, AgentKind.DEVIN
        )
        model_spec = self.model_spec_for(card, AgentKind.DEVIN)
        prompt_file = os.path.join(
            repo_path, f".kanban-runner-prompt-{hash_path(card.path)}.md"
        )
        export_file = os.path.join(
            repo_path, f".kanban-runner-devin-{hash_path(card.path)}.json"
        )
        write_text(prompt_file, prompt)
        exclude_local_git_path(repo_path, ".kanban-runner-prompt-*.md")
        exclude_local_git_path(repo_path, ".kanban-runner-devin-*.json")
        args = [
            executable,
            "--print",
            "--prompt-file",
            prompt_file,
            "--export",
            export_file,
            "--respect-workspace-trust",
            "false",
            *devin_model_arguments(model_spec),
            *devin_permission_arguments(self.settings.codex_mode),
        ]
        if card.agent_id:
            args.extend(["--resume", devin_cli_session_id(card.agent_id)])
        try:
            result = self._run_process(
                args,
                repo_path,
                "",
                parse_devin_line,
                "Devin",
                on_session_started,
                write_prompt_to_stdin=False,
                redacted_arg_indexes={args.index(prompt_file)},
            )
            final_message = result.final_agent_message or devin_final_message_from_export(
                export_file
            )
            session_id = (
                result.session_id
                or card.agent_id
                or devin_session_id_from_export(export_file)
            )
            if final_message or session_id != result.session_id:
                return replace(result, session_id=session_id, final_agent_message=final_message)
            return result
        finally:
            for temporary_file in [prompt_file, export_file]:
                try:
                    os.remove(temporary_file)
                except OSError:
                    pass


class DeepSeekRunner(AgentRunner):
    def run(
        self,
        card: "TaskCard",
        repo_path: str,
        prompt: str,
        on_session_started: Callable[[str], None] | None,
    ) -> AgentRunResult:
        executable = ToolPaths.resolve_executable(
            self.settings.deepseek_executable, AgentKind.DEEPSEEK
        )
        model_spec = self.model_spec_for(card, AgentKind.DEEPSEEK)
        existing_session_ids = DeepCodeSessions.session_ids_for_workdir(repo_path)
        prompt_file = os.path.join(
            repo_path, f".kanban-runner-prompt-{hash_path(card.path)}.md"
        )
        write_text(prompt_file, prompt)
        exclude_local_git_path(repo_path, ".kanban-runner-prompt-*.md")
        prompt_arg = (
            f"Read and follow the full runner prompt in `{prompt_file}`. "
            "It contains the kanban task file content, board root, repository path, README, and context. "
            "Do not ask what the task is or where runner.py, the board, task file, or repository are; read that file first. "
            "Do not modify the prompt file."
        )
        if card.agent_id:
            args = [executable, "--resume", card.agent_id, "-p", prompt_arg]
        else:
            args = [executable, "-p", prompt_arg]
        try:
            return self._run_deepcode_pty_process(
                args,
                repo_path,
                "DeepSeek",
                on_session_started,
                redacted_arg_indexes={args.index(prompt_arg)},
                discover_session_id=(
                    None
                    if card.agent_id
                    else lambda: DeepCodeSessions.find_new_session_id_for_workdir(
                        repo_path, existing_session_ids
                    )
                ),
                env_overrides=deepseek_model_environment(model_spec),
                initial_session_id=card.agent_id or "",
            )
        finally:
            try:
                os.remove(prompt_file)
            except OSError:
                pass

    def _run_deepcode_pty_process(
        self,
        args: list[str],
        repo_path: str,
        label: str,
        on_session_started: Callable[[str], None] | None,
        redacted_arg_indexes: set[int] | None = None,
        discover_session_id: Callable[[], str | None] | None = None,
        env_overrides: dict[str, str] | None = None,
        initial_session_id: str = "",
    ) -> AgentRunResult:
        if not IS_WINDOWS:
            raise RuntimeError("Deep Code runner support currently requires Windows pywinpty.")
        try:
            from winpty import PtyProcess
        except ImportError as exc:
            raise RuntimeError(
                "Deep Code requires a TTY. Install pywinpty for runner support: python -m pip install pywinpty"
            ) from exc

        redacted = redacted_arg_indexes or set()
        log_args = [
            "<prompt>" if index in redacted else arg
            for index, arg in enumerate(args)
        ]
        self.log.info(f"Starting {label}: {' '.join(quote_arg(arg) for arg in log_args)}")
        env = os.environ.copy()
        if env_overrides:
            env.update(env_overrides)

        turn = DeepCodeTurn(repo_path, initial_session_id, resumed=True) if initial_session_id else None
        self.shutdown.check_force()
        process = PtyProcess.spawn(args, cwd=repo_path, env=env, dimensions=(40, 140))
        stdout_lines: deque[str] = deque(maxlen=OUTPUT_TAIL_LINES)
        stderr_lines: deque[str] = deque(maxlen=OUTPUT_TAIL_LINES)
        final_message = ""
        output_lock = threading.Lock()
        stop_reader = threading.Event()

        def read_pty_output() -> None:
            pending = ""
            while process.isalive() and not stop_reader.is_set():
                try:
                    chunk = process.read(4096)
                except Exception as exc:
                    if process.isalive() and not stop_reader.is_set():
                        stderr_lines.append(str(exc))
                    break
                if not chunk:
                    continue
                text = strip_ansi(chunk).replace("\r", "\n")
                pending += text
                parts = pending.split("\n")
                pending = output_excerpt(parts.pop())
                with output_lock:
                    for raw_line in parts:
                        line = raw_line.strip()
                        if not line:
                            continue
                        stdout_lines.append(output_excerpt(line))
            if pending.strip():
                line = pending.strip()
                with output_lock:
                    stdout_lines.append(output_excerpt(line))

        output_thread = threading.Thread(
            target=read_pty_output,
            name=f"{label}-pty-output",
            daemon=True,
        )
        output_thread.start()

        completed = False
        completed_with_status = False
        terminated_for_completion = False
        failed = False
        try:
            if turn and on_session_started:
                on_session_started(turn.session_id)
            while True:
                alive = process.isalive()
                if not turn and discover_session_id:
                    session_id = discover_session_id()
                    if session_id:
                        turn = DeepCodeTurn(repo_path, session_id, resumed=False)
                        if on_session_started:
                            on_session_started(session_id)
                if self.shutdown.requests >= 2:
                    break
                if turn:
                    turn.poll()
                    final_message = turn.record_reply or turn.index_reply
                    if turn.status in {"completed", "failed", "interrupted"}:
                        completed = True
                        failed = turn.status == "failed"
                    elif turn.status == "waiting_for_user":
                        question_summary = "; ".join(turn.questions) or "User input is needed."
                        final_message = (
                            "ORCHESTRATOR_STATUS: BLOCKED\n"
                            f"ORCHESTRATOR_SUMMARY: Deep Code asked for user input: {question_summary}"
                        )
                        completed = True
                        completed_with_status = True
                        self.log.warn(
                            f"{label} entered waiting_for_user: {question_summary}"
                        )
                        break
                if PromptFactory.parse_status(final_message) != AgentOutcome.UNKNOWN:
                    completed = True
                    completed_with_status = True
                    self.log.info(
                        f"{label} wrote a parseable orchestrator status; terminating Deep Code TUI."
                    )
                    break
                if completed:
                    self.log.info(
                        f"{label} session reached terminal state; terminating Deep Code TUI."
                    )
                    break
                if not alive:
                    break
                time.sleep(0.5)
        finally:
            if process.isalive():
                try:
                    if self.shutdown.requests >= 2:
                        try:
                            terminate_process_tree(process.pid)
                        finally:
                            if process.isalive():
                                process.terminate(force=True)
                    else:
                        process.terminate(force=True)
                    terminated_for_completion = completed
                except Exception as exc:
                    stderr_lines.append(f"Failed to terminate Deep Code PTY: {exc}")
            stop_reader.set()

        if process.isalive():
            try:
                exit_code = process.wait()
            except Exception:
                exit_code = process.exitstatus
        else:
            exit_code = process.exitstatus
            if exit_code is None:
                try:
                    exit_code = process.wait()
                except Exception:
                    exit_code = 0 if completed_with_status else 1
        output_thread.join(timeout=2)
        self.shutdown.check_force()

        stdout_tail = list(stdout_lines)
        stderr_tail = list(stderr_lines)
        for line in stdout_tail:
            self.log.info(f"{label} stdout: {line}")
        for line in stderr_tail:
            self.log.warn(f"{label} stderr: {line}")

        if failed and not exit_code:
            exit_code = 1
        elif terminated_for_completion and not failed:
            exit_code = 0
        return AgentRunResult(
            int(exit_code or 0),
            turn.session_id if turn else "",
            final_message,
            stdout_tail,
            stderr_tail,
        )


class NotificationService:
    def __init__(self, log: LogSink) -> None:
        self.log = log

    def initialize(self) -> None:
        return

    def show(self, title: str, message: str, task_path: str) -> None:
        full_task_path = os.path.abspath(task_path)
        try:
            if sys.platform.startswith("win"):
                self._show_windows_toast(title, message, full_task_path)
                return
            if sys.platform.startswith("linux"):
                self._show_linux_notification(title, message, full_task_path)
                return
            if sys.platform == "darwin":
                self._show_mac_notification(title, message, full_task_path)
                return
        except Exception as exc:
            self.log.warn(f"Notification failed for `{full_task_path}`: {exc}")
        self.log.info(f"Notification: {title} - {message} ({full_task_path})")

    def _show_windows_toast(self, title: str, message: str, task_path: str) -> None:
        xml = build_toast_xml(title, message, task_path)
        encoded = base64.b64encode(xml.encode("utf-16-le")).decode("ascii")
        script = (
            "$xml=[Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('"
            + encoded
            + "')); "
            + "[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime] > $null; "
            + "[Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom.XmlDocument,ContentType=WindowsRuntime] > $null; "
            + "$doc=New-Object Windows.Data.Xml.Dom.XmlDocument; "
            + "$doc.LoadXml($xml); "
            + "$toast=[Windows.UI.Notifications.ToastNotification]::new($doc); "
            + "$notifier=[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('kanban_runner'); "
            + "$notifier.Show($toast);"
        )
        self._run_notification_process(
            ["powershell", "-NoProfile", "-WindowStyle", "Hidden", "-Command", script],
            "PowerShell",
            task_path,
        )

    def _show_linux_notification(self, title: str, message: str, task_path: str) -> None:
        self._run_notification_process(
            [
                "notify-send",
                "--app-name=kanban_runner",
                "--icon=dialog-information",
                title,
                f"{message} ({task_path})",
            ],
            "notify-send",
            task_path,
        )

    def _show_mac_notification(self, title: str, message: str, task_path: str) -> None:
        self._run_notification_process(
            [
                "osascript",
                "-e",
                f"display notification {apple_script_string(f'{message} ({task_path})')} with title {apple_script_string(title)}",
            ],
            "osascript",
            task_path,
        )

    @staticmethod
    def _run_notification_process(args: list[str], tool_name: str, task_path: str) -> None:
        process = subprocess.run(args, text=True, capture_output=True, timeout=10)
        if process.returncode != 0:
            raise RuntimeError(
                f"{tool_name} exited with code {process.returncode} for `{task_path}`: {process.stderr}"
            )


def decode_board_markdown(data: bytes) -> str:
    try:
        text = data.decode(ENCODING)
    except UnicodeDecodeError:
        text = data.decode(ENCODING, errors="surrogateescape").translate(CARD_BYTE_FALLBACK)
    return text.replace("\r\n", "\n").replace("\r", "\n")


def read_board_markdown(path: str) -> str:
    return decode_board_markdown(Path(path).read_bytes())


class TaskCard:
    _write_lock = threading.Lock()

    def __init__(self, path: str, step: TaskStep, paths: BoardPaths, content: str) -> None:
        self.path = path
        self.step = step
        self.paths = paths
        self.content = content
        self.file_name = os.path.basename(path)
        self._sections = CardSections(content)
        self.project_alias = self.get_metadata_value("Project") or ""
        self.agent_id = self.get_metadata_value("Agent")
        self.repo_path = self.get_metadata_value("Repo")
        self.model_value = self.get_metadata_value("Model")
        self.tags = parse_tags(self.get_metadata_value("Tags")) + parse_tags(
            self.get_metadata_value("Tag")
        )
        self.comments_body = self.get_section_body("Comments")
        if not self.comments_body.strip():
            self.comments_body = self.get_section_body("WIP")
        self.report_body = self.get_section_body("Report", 3)
        if not self.report_body.strip():
            self.report_body = self.get_section_body("Report")
        self.description_body = self.get_section_body("Description")

    @property
    def has_meaningful_comments(self) -> bool:
        return has_meaningful_body(self.comments_body)

    @property
    def comments_fingerprint(self) -> str:
        normalized_comments = normalize_comment_body(self.comments_body)
        return hashlib.sha256(
            normalized_comments.encode(ENCODING, errors="replace")
        ).hexdigest()

    @property
    def is_confirmed(self) -> bool:
        return self.step == TaskStep.CONFIRMED

    @property
    def is_manual(self) -> bool:
        return has_manual_agent_tag(self.tags)

    @staticmethod
    def load(path: str, step: TaskStep, paths: BoardPaths) -> "TaskCard":
        return TaskCard(path, step, paths, read_board_markdown(path))

    @staticmethod
    def read_metadata_value(content: str, key: str) -> str | None:
        match = find_metadata_line(content, key)
        if match is None:
            return None
        return match.group(1).strip() or None

    def get_metadata_value(self, key: str) -> str | None:
        return self.read_metadata_value(self.content, key)

    @property
    def agent_kind_value(self) -> str | None:
        return self.get_metadata_value("Agent Kind") or self.get_metadata_value("AgentKind")

    @property
    def model_spec(self) -> ModelSpec | None:
        return parse_model_spec(self.model_value)

    def get_section_body(self, heading: str, level: int = 2) -> str:
        return self._sections.body(heading, level)

    def with_updated_agent_id(
        self, agent_id: str, agent_kind: AgentKind | None = None
    ) -> "TaskCard":
        def update(content: str) -> str:
            content = set_metadata_value(ensure_task_template(content), "Agent", agent_id)
            if agent_kind in {AgentKind.DEEPSEEK, AgentKind.DEVIN}:
                content = set_metadata_value(content, "Agent Kind", agent_kind.value)
            return content

        return self._update(update)

    def with_updated_agent_kind(self, agent_kind: AgentKind) -> "TaskCard":
        return self

    def with_updated_project_alias(self, project_alias: str) -> "TaskCard":
        return self._update(lambda content: set_metadata_value(ensure_task_template(content), "Project", project_alias))

    def with_updated_repo_path(self, repo_path: str) -> "TaskCard":
        return self._update(lambda content: set_metadata_value(ensure_task_template(content), "Repo", repo_path))

    def append_comment_topic(self, note: str) -> "TaskCard":
        topic = format_comment_topic(note)

        def append(content: str) -> str:
            content = ensure_task_template(content)
            existing = get_section_body(content, "Comments")
            comments = topic if not existing.strip() else existing.rstrip() + "\n===\n" + topic
            return set_section_body(content, "Comments", comments)

        return self._update(append)

    def write(self, content: str) -> None:
        def replace_snapshot(current: str) -> str:
            if current != self.content:
                raise BlockingIOError(errno.EAGAIN, "Task card changed since it was loaded", self.path)
            return content

        self._update(replace_snapshot)

    def _update(self, edit: Callable[[str], str]) -> "TaskCard":
        with self._write_lock:
            for _ in range(3):
                target = Path(self.path).resolve(strict=True)
                with target.open("r+b") as source:
                    original_stat = os.fstat(source.fileno())
                    original_bytes = source.read()
                original = decode_board_markdown(original_bytes)
                updated = edit(original)
                if updated == original:
                    return TaskCard(self.path, self.step, self.paths, original)

                temporary = None
                try:
                    with tempfile.NamedTemporaryFile(
                        mode="w", encoding=ENCODING, newline="\n", dir=target.parent,
                        prefix=".kanban-card-", suffix=".tmp", delete=False,
                    ) as staged:
                        temporary = Path(staged.name)
                        staged.write(updated)
                    temporary.chmod(stat.S_IMODE(original_stat.st_mode))

                    # Editors may replace a card or save it in place while the update is staged.
                    if Path(self.path).resolve(strict=True) != target:
                        continue
                    with open(self.path, "rb") as current:
                        current_stat = os.fstat(current.fileno())
                        if (
                            not os.path.samestat(original_stat, current_stat)
                            or current_stat.st_mode != original_stat.st_mode
                            or current.read() != original_bytes
                        ):
                            continue
                    latest = os.stat(self.path)
                    if not os.path.samestat(current_stat, latest) or latest.st_mtime_ns != current_stat.st_mtime_ns:
                        continue
                    os.replace(temporary, target)
                    return TaskCard(self.path, self.step, self.paths, updated)
                finally:
                    if temporary is not None:
                        temporary.unlink(missing_ok=True)
        raise BlockingIOError(errno.EAGAIN, "Task card kept changing during update", self.path)


def read_prompt_file_excerpt(path: str, max_chars: int) -> str:
    try:
        content = read_board_markdown(path)
    except Exception as exc:
        return f"(Could not read `{path}` before launch: {exc})"
    if len(content) <= max_chars:
        return content
    return content[:max_chars].rstrip() + "\n\n[runner.py truncated this file excerpt]"


class PromptFactory:
    status_regex = re.compile(r"ORCHESTRATOR_STATUS:[ \t]*(BLOCKED|DONE)[ \t]*", re.I)
    summary_regex = re.compile(r"ORCHESTRATOR_SUMMARY:[ \t]*([^\r\n]*)", re.I)
    final_block = re.compile(
        rf"^{status_regex.pattern}"
        rf"(?:\r?\n(?:[ \t]*\r?\n)*{summary_regex.pattern})?"
        r"(?:\r?\n```)?\Z",
        re.I | re.M,
    )

    @staticmethod
    def build(
        board_root: str,
        task_path: str,
        repo_path: str,
        run_mode: AgentRunMode,
        agent_kind: AgentKind,
    ) -> str:
        action = (
            "Start the task from scratch."
            if run_mode == AgentRunMode.NEW
            else "Resume the existing session, reread the task file, and continue from the current state."
        )
        readme_path = os.path.join(board_root, "README.md")
        context_path = os.path.join(board_root, "context.md")
        task_content = read_prompt_file_excerpt(task_path, 30_000)
        readme_content = read_prompt_file_excerpt(readme_path, 12_000)
        context_content = read_prompt_file_excerpt(context_path, 12_000)
        return f"""You are handling a kanban task for a local `runner.py` board.

Agent kind: {agent_kind.value}
Board root: {board_root}
Task file: {task_path}
Repository path: {repo_path}
Board README: {readme_path}
Shared context: {context_path}
`{{working directory}}` means `{board_root}`.

Requirements:
- Read the task file, `{{working directory}}/README.md`, and `{{working directory}}/context.md` before doing any work.
- Follow `{{working directory}}/context.md` for task-card conventions, question formatting, and report handling.
- Work only inside the repository path and the task file.
- If the repository path is not a Git repository, treat it as an empty task workspace.
- If the repository workspace is empty, that is expected for blank tasks and is not a reason to ask a question.
- Do not change `Project:`, `Model:`, `Agent:`, or `Repo:` lines.
- Keep `## Comments` and `### Report` aligned with the current state.
- Do not move the task file between folders; `runner.py` does that.
- Do not ask where the board, runner, task file, repository, README, or context file is; those exact paths are listed above.
- Do not use AskUserQuestion for information that is already present in the task file, board README, shared context, or the paths above.
- If task-specific information is truly missing and you cannot continue, write the missing question in `## Comments` and finish with `ORCHESTRATOR_STATUS: BLOCKED`.

The current task file content is included here so you do not need to ask what the task is:

--- BEGIN TASK FILE ---
{task_content}
--- END TASK FILE ---

The board README content is included here:

--- BEGIN BOARD README ---
{readme_content}
--- END BOARD README ---

The shared context content is included here:

--- BEGIN SHARED CONTEXT ---
{context_content}
--- END SHARED CONTEXT ---

Lifecycle instruction:
- {action}
- If you are blocked, finish your final message with:
  ORCHESTRATOR_STATUS: BLOCKED
  ORCHESTRATOR_SUMMARY: <one sentence>
- If you are done, finish your final message with:
  ORCHESTRATOR_STATUS: DONE
  ORCHESTRATOR_SUMMARY: <one sentence>

The final status block must be present exactly once.
"""

    @staticmethod
    def parse_status(message: str) -> AgentOutcome:
        match = PromptFactory.final_block.search(message.rstrip())
        return AgentOutcome(match[1].lower()) if match else AgentOutcome.UNKNOWN

    @staticmethod
    def parse_summary(message: str) -> str:
        match = PromptFactory.final_block.search(message.rstrip())
        return match[2].strip() if match and match[2] else ""


class GitCli:
    @staticmethod
    def clone(
        repo_url: str,
        destination: str,
        log: LogSink,
        stop_event: RunnerShutdown | None = None,
    ) -> None:
        os.makedirs(os.path.dirname(destination), exist_ok=True)
        GitCli._run(["clone", repo_url, destination], log, stop_event=stop_event)

    @staticmethod
    def refresh(
        repo_path: str,
        log: LogSink,
        stop_event: RunnerShutdown | None = None,
    ) -> None:
        if not os.path.isdir(os.path.join(repo_path, ".git")):
            return
        GitCli._run(
            ["-C", repo_path, "fetch", "--all", "--prune"],
            log,
            tolerate_failure=True,
            stop_event=stop_event,
        )
        if stop_event is not None and stop_event.is_set():
            raise ShutdownRequested("shutdown requested during git refresh")
        GitCli._run(
            ["-C", repo_path, "pull", "--ff-only"],
            log,
            tolerate_failure=True,
            stop_event=stop_event,
        )

    @staticmethod
    def _run(
        arguments: list[str],
        log: LogSink,
        tolerate_failure: bool = False,
        stop_event: RunnerShutdown | None = None,
    ) -> None:
        if stop_event is not None and stop_event.is_set():
            raise ShutdownRequested("shutdown requested before git command")

        command = ["git", *arguments]
        git_env = {
            **os.environ,
            "GIT_TERMINAL_PROMPT": "0",
            "GCM_INTERACTIVE": "never",
        }
        process = subprocess.Popen(
            command,
            env=git_env,
            start_new_session=not IS_WINDOWS,
            creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if IS_WINDOWS else 0,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        stdout_drain = GitCli._start_output_drain(process.stdout, log.info)
        stderr_drain = GitCli._start_output_drain(process.stderr, log.warn)
        deadline = time.monotonic() + GIT_COMMAND_TIMEOUT_SECONDS
        while process.poll() is None:
            if stop_event is not None and stop_event.is_set():
                terminate_process_tree(process.pid, force=False)
                GitCli._wait_after_terminate(process)
                GitCli._join_output_drains(stdout_drain, stderr_drain)
                log.info(
                    f"Terminated git {' '.join(arguments)} because shutdown was requested."
                )
                raise ShutdownRequested("shutdown requested during git command")
            if time.monotonic() >= deadline:
                terminate_process_tree(process.pid, force=False)
                GitCli._wait_after_terminate(process)
                GitCli._join_output_drains(stdout_drain, stderr_drain)
                if not tolerate_failure:
                    raise RuntimeError(
                        f"git {' '.join(arguments)} timed out after {GIT_COMMAND_TIMEOUT_SECONDS} seconds"
                    )
                log.warn(
                    f"git {' '.join(arguments)} timed out after {GIT_COMMAND_TIMEOUT_SECONDS} seconds"
                )
                return
            time.sleep(0.2)

        process.wait()
        GitCli._join_output_drains(stdout_drain, stderr_drain)
        if process.returncode != 0 and not tolerate_failure:
            raise RuntimeError(f"git {' '.join(arguments)} failed with exit code {process.returncode}")

    @staticmethod
    def _start_output_drain(
        stream: object,
        write: Callable[[str], None],
    ) -> threading.Thread | None:
        if stream is None:
            return None

        def drain() -> None:
            pending = ""
            try:
                file_descriptor = stream.fileno()
                while True:
                    chunk = os.read(file_descriptor, 8192)
                    if not chunk:
                        break
                    pending = GitCli._log_git_output_chunk(
                        chunk.decode(ENCODING, errors="replace"),
                        pending,
                        write,
                    )
            except OSError as exc:
                write(f"Could not read git output stream: {exc}")
            finally:
                if pending.strip():
                    write(pending.strip())
                try:
                    stream.close()
                except OSError:
                    pass

        thread = threading.Thread(target=drain, name="kanban-git-output", daemon=True)
        thread.start()
        return thread

    @staticmethod
    def _log_git_output_chunk(
        text: str,
        pending: str,
        write: Callable[[str], None],
    ) -> str:
        normalized = (pending + text).replace("\r", "\n")
        lines = normalized.split("\n")
        for line in lines[:-1]:
            if line.strip():
                write(line.strip())
        return lines[-1]

    @staticmethod
    def _join_output_drains(*threads: threading.Thread | None) -> None:
        for thread in threads:
            if thread is not None:
                thread.join(timeout=2)

    @staticmethod
    def _wait_after_terminate(process: subprocess.Popen[bytes]) -> None:
        try:
            process.wait(timeout=2)
        except subprocess.TimeoutExpired:
            terminate_process_tree(process.pid)
            process.wait()


class ProjectMap(dict[str, str]):
    def __setitem__(self, key: str, value: str) -> None:
        super().__setitem__(key.strip().lower(), value)

    def __contains__(self, key: object) -> bool:
        if isinstance(key, str):
            return super().__contains__(key.strip().lower())
        return False

    def __getitem__(self, key: str) -> str:
        return super().__getitem__(key.strip().lower())

    @staticmethod
    def load(path: str, log: LogSink) -> "ProjectMap":
        result = ProjectMap()
        if not os.path.exists(path):
            return result
        for raw_line in read_text(path).splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#"):
                continue
            if "=" not in line:
                log.warn(f"Ignoring malformed projects.md line: {line}")
                continue
            alias, repo_url = [part.strip() for part in line.split("=", 1)]
            if not alias or not repo_url:
                log.warn(f"Ignoring malformed projects.md line: {line}")
                continue
            result[alias] = repo_url
        return result


class ProjectAliases:
    BLANK_WORKSPACE_ALIAS = "blank"
    GITHUB_REPO_PATH_RE = re.compile(
        r"^(?P<owner>[A-Za-z0-9_.-]+)/(?P<repo>[A-Za-z0-9_.-]+?)(?:\.git)?$"
    )

    @staticmethod
    def is_blank(alias: str | None) -> bool:
        normalized = (alias or "").strip()
        return normalized.lower() == ProjectAliases.BLANK_WORKSPACE_ALIAS or normalized == "-"

    @staticmethod
    def github_repo_url(alias: str | None) -> str | None:
        normalized = (alias or "").strip().replace("\\", "/")
        if not normalized or any(char.isspace() for char in normalized):
            return None

        if normalized.startswith("git@github.com:"):
            path_part = normalized.removeprefix("git@github.com:").removesuffix(".git")
            return normalized if ProjectAliases.GITHUB_REPO_PATH_RE.fullmatch(path_part) else None

        github_prefixes = (
            "https://github.com/",
            "http://github.com/",
            "ssh://git@github.com/",
            "github.com/",
        )
        for prefix in github_prefixes:
            if normalized.lower().startswith(prefix):
                path_part = normalized[len(prefix) :].strip("/").removesuffix(".git")
                if ProjectAliases.GITHUB_REPO_PATH_RE.fullmatch(path_part):
                    if prefix == "github.com/":
                        return f"https://github.com/{path_part}.git"
                    return normalized
                return None

        match = ProjectAliases.GITHUB_REPO_PATH_RE.fullmatch(normalized)
        if not match:
            return None
        return f"https://github.com/{match.group('owner')}/{match.group('repo')}.git"


class BoardTemplates:
    @staticmethod
    def projects_template() -> str:
        return "blank = https://github.com/flcl42/blank.git\n"

    @staticmethod
    def default_gitignore_template() -> str:
        return "projects/\ncache/\ntrash/\nlogs/\n"

    @staticmethod
    def default_context_template() -> str:
        return """# Context

- Read the task card and this file before starting.
- Keep work inside the assigned repository and task file.
- Check `knowledge/README.md` for shared board notes.
- Put completion notes in the task report.
"""

    @staticmethod
    def default_knowledge_readme_template() -> str:
        return """# Knowledge

Add durable board notes, links, and project references here.
"""

    @staticmethod
    def default_task_template() -> str:
        return """# {{TITLE}}

Tags: 
Project: {{CURSOR}}
Model: 

## Description


"""

    @staticmethod
    def resolve_context_template(invocation_directory: str) -> str:
        return read_seed_file(
            invocation_directory, "context.md", BoardTemplates.default_context_template()
        )

    @staticmethod
    def resolve_knowledge_readme_template(invocation_directory: str) -> str:
        return read_seed_file(
            invocation_directory,
            os.path.join("knowledge", "README.md"),
            BoardTemplates.default_knowledge_readme_template(),
        )

    @staticmethod
    def resolve_task_template(invocation_directory: str) -> str:
        return read_seed_file(
            invocation_directory,
            os.path.join("tasks", "template.md"),
            BoardTemplates.default_task_template(),
        )

    @staticmethod
    def resolve_gitignore_template(invocation_directory: str) -> str:
        return read_seed_file(
            invocation_directory, ".gitignore", BoardTemplates.default_gitignore_template()
        )

    @staticmethod
    def create_kanban_config(folders: Iterable[KanbanFolder]) -> str:
        lines = [
            "defaultModels:",
            '  codex: ""',
            '  claude: ""',
            '  kimi: ""',
            '  deepseek: ""',
            '  opencode: ""',
            '  devin: ""',
            "folders:",
        ]
        for folder in folders:
            lines.append(f"  {folder.name}: {folder.name}")
        lines.extend([
            "ignoreFolders:",
            "  - projects",
            "  - cache",
            "  - trash",
            "  - logs",
        ])
        return "\n".join(lines) + "\n"


class ToolPaths:
    @staticmethod
    def resolve_executable(configured_executable: str, kind: AgentKind) -> str:
        executable = normalize_executable(configured_executable)
        candidates: list[str] = []
        if is_path_like(executable):
            candidates.extend(executable_candidates(executable))
        else:
            found = shutil.which(executable)
            if found:
                candidates.append(found)
            for directory in os.environ.get("PATH", "").split(os.pathsep):
                if directory.strip():
                    candidates.extend(executable_candidates(os.path.join(directory, executable)))

        home = str(Path.home())
        if kind == AgentKind.CODEX and executable.lower() == "codex" and home:
            candidates.extend(
                [
                    os.path.join(home, ".codex", ".sandbox-bin", "codex.exe"),
                    os.path.join(home, ".codex", ".sandbox-bin", "codex"),
                ]
            )
        if kind == AgentKind.KIMI and executable.lower() == "kimi" and home:
            candidates.extend(
                [
                    os.path.join(home, ".kimi-code", "bin", "kimi.exe"),
                    os.path.join(home, ".kimi-code", "bin", "kimi"),
                ]
            )
        if kind == AgentKind.OPENCODE and executable.lower() in {"opencode", "oc"}:
            alternate = "opencode" if executable.lower() == "oc" else "oc"
            found = shutil.which(alternate)
            if found:
                candidates.append(found)

        seen: set[str] = set()
        for candidate in candidates:
            normalized = normalize_path(candidate)
            if normalized in seen:
                continue
            seen.add(normalized)
            if os.path.isfile(candidate):
                return candidate
        raise FileNotFoundError(
            f"Unable to locate configured {kind.value} executable `{executable}` on PATH or at the configured path."
        )


class KimiSessions:
    @staticmethod
    def index_path() -> str:
        return os.path.join(str(Path.home()), ".kimi-code", "session_index.jsonl")

    @staticmethod
    def session_ids_for_workdir(workdir: str) -> set[str]:
        session_ids: set[str] = set()
        normalized_workdir = normalize_path(workdir)
        for entry in KimiSessions._read_index():
            session_id = KimiSessions._session_id_for_entry(entry, normalized_workdir)
            if session_id:
                session_ids.add(session_id)
        return session_ids

    @staticmethod
    def find_new_session_id_for_workdir(
        workdir: str, existing_session_ids: set[str]
    ) -> str | None:
        normalized_workdir = normalize_path(workdir)
        for entry in reversed(KimiSessions._read_index()):
            session_id = KimiSessions._session_id_for_entry(entry, normalized_workdir)
            if session_id and session_id not in existing_session_ids:
                return session_id
        return None

    @staticmethod
    def _session_id_for_entry(entry: dict[str, object], normalized_workdir: str) -> str | None:
        session_id = entry.get("sessionId")
        workdir = entry.get("workDir")
        if not isinstance(session_id, str) or not isinstance(workdir, str):
            return None
        session_id = session_id.strip()
        if agent_kind_from_agent_id(session_id) != AgentKind.KIMI:
            return None
        if normalize_path(workdir) != normalized_workdir:
            return None
        return session_id

    @staticmethod
    def _read_index() -> list[dict[str, object]]:
        path = KimiSessions.index_path()
        if not os.path.exists(path):
            return []
        entries: list[dict[str, object]] = []
        try:
            with open(path, "r", encoding=ENCODING, errors="replace") as handle:
                for line in handle:
                    try:
                        entry = json.loads(line)
                    except json.JSONDecodeError:
                        continue
                    if isinstance(entry, dict):
                        entries.append(entry)
        except OSError:
            return []
        return entries


class DeepCodeSessions:
    @staticmethod
    def project_dir(workdir: str) -> str:
        return os.path.join(str(Path.home()), ".deepcode", "projects", deepcode_project_code(workdir))

    @staticmethod
    def index_path(workdir: str) -> str:
        return os.path.join(DeepCodeSessions.project_dir(workdir), "sessions-index.json")

    @staticmethod
    def session_ids_for_workdir(workdir: str) -> set[str]:
        return {
            session_id
            for session_id in (
                DeepCodeSessions._session_id_for_entry(entry)
                for entry in DeepCodeSessions._read_index(workdir)
            )
            if session_id
        }

    @staticmethod
    def find_new_session_id_for_workdir(
        workdir: str, existing_session_ids: set[str]
    ) -> str | None:
        for entry in reversed(DeepCodeSessions._read_index(workdir)):
            session_id = DeepCodeSessions._session_id_for_entry(entry)
            if session_id and session_id not in existing_session_ids:
                return session_id
        return None

    @staticmethod
    def session_file(workdir: str, session_id: str | None) -> str | None:
        if not is_deepcode_session_id(session_id):
            return None
        path = os.path.join(DeepCodeSessions.project_dir(workdir), f"{session_id}.jsonl")
        return path if os.path.isfile(path) else None

    @staticmethod
    def index_entry(workdir: str, session_id: str) -> dict[str, object] | None:
        for entry in reversed(DeepCodeSessions._read_index(workdir)):
            if DeepCodeSessions._session_id_for_entry(entry) == session_id:
                return entry
        return None

    @staticmethod
    def _session_id_for_entry(entry: dict[str, object]) -> str | None:
        session_id = entry.get("id")
        if not isinstance(session_id, str):
            return None
        session_id = session_id.strip()
        if not is_deepcode_session_id(session_id):
            return None
        return session_id

    @staticmethod
    def _read_index(workdir: str) -> list[dict[str, object]]:
        path = DeepCodeSessions.index_path(workdir)
        if not os.path.exists(path):
            return []
        try:
            with open(path, "r", encoding=ENCODING, errors="replace") as handle:
                parsed = json.load(handle)
        except (OSError, json.JSONDecodeError):
            return []
        entries = parsed.get("entries") if isinstance(parsed, dict) else None
        if not isinstance(entries, list):
            return []
        return [entry for entry in entries if isinstance(entry, dict)]


class DeepCodeTurn:
    """Follow records appended by one PTY run and index changes since launch."""

    def __init__(self, workdir: str, session_id: str, *, resumed: bool) -> None:
        if not is_deepcode_session_id(session_id):
            raise ValueError(f"Invalid Deep Code session id: {session_id}")
        self.workdir = workdir
        self.session_id = session_id
        self.path = Path(DeepCodeSessions.project_dir(workdir), f"{session_id}.jsonl")
        self.offset = 0
        self.record_reply = ""
        self.index_reply = ""
        self.questions: list[str] = []
        self.status = ""
        entry = DeepCodeSessions.index_entry(workdir, session_id) if resumed else {}
        # If the resume index is briefly unavailable, the first readable entry is the baseline.
        self._last_status = None if entry is None else str(entry.get("status") or "").strip().lower()
        self._baseline_reply = None if entry is None else str(entry.get("assistantReply") or "").strip()
        if resumed:
            try:
                self.offset = self.path.stat().st_size
            except FileNotFoundError:
                pass

    def poll(self) -> None:
        self._read_new_records()
        entry = DeepCodeSessions.index_entry(self.workdir, self.session_id)
        if entry is None:
            return
        status = str(entry.get("status") or "").strip().lower()
        reply = entry.get("assistantReply")
        reply = reply.strip() if isinstance(reply, str) else ""
        if self._baseline_reply is None:
            self._baseline_reply = reply
        self.index_reply = reply if reply != self._baseline_reply else ""
        if (self._last_status is not None and status != self._last_status) or (
            status == "waiting_for_user" and self.questions
        ):
            self.status = status
        self._last_status = status

    def _read_new_records(self) -> None:
        try:
            with self.path.open("rb") as handle:
                # If the transcript shrinks, skip the replacement snapshot to avoid replaying history.
                self.offset = min(self.offset, os.fstat(handle.fileno()).st_size)
                handle.seek(self.offset)
                for raw in handle:
                    try:
                        entry = json.loads(raw)
                    except (ValueError, UnicodeDecodeError):
                        if not raw.endswith(b"\n"):
                            break  # Retry a partially written JSON record on the next poll.
                    else:
                        self.record_reply = extract_deepcode_message_text(entry) or self.record_reply
                        self.questions = extract_deepcode_user_questions(entry) or self.questions
                    self.offset += len(raw)
        except OSError:
            return


class OpencodeSessions:
    def __init__(self, executable: str, shutdown: RunnerShutdown) -> None:
        self.executable = executable
        self.shutdown = shutdown

    def session_ids_for_workdir(self, workdir: str) -> set[str]:
        normalized_workdir = normalize_path(workdir)
        return {
            session_id
            for entry in self._list_sessions()
            if (session_id := self._session_id_for_entry(entry, normalized_workdir))
        }

    def find_new_session_id_for_workdir(self, workdir: str, existing_session_ids: set[str]) -> str | None:
        normalized_workdir = normalize_path(workdir)
        for entry in reversed(self._list_sessions()):
            session_id = self._session_id_for_entry(entry, normalized_workdir)
            if session_id and session_id not in existing_session_ids:
                return session_id
        return None

    def final_assistant_message(self, session_id: str | None) -> str:
        if not is_opencode_session_id(session_id):
            return ""
        exported = self._query(["export", session_id], timeout=15)
        return extract_opencode_export_assistant_message(exported) if isinstance(exported, dict) else ""

    @staticmethod
    def _session_id_for_entry(
        entry: dict[str, object], normalized_workdir: str | None = None
    ) -> str | None:
        session_id = entry.get("id")
        if not isinstance(session_id, str) or not is_opencode_session_id(session_id):
            return None
        if normalized_workdir is None:
            return session_id.strip()
        directory = entry.get("directory")
        if not isinstance(directory, str):
            return None
        if normalize_path(directory) != normalized_workdir:
            return None
        return session_id.strip()

    def _list_sessions(self) -> list[dict[str, object]]:
        parsed = self._query(["session", "list", "--format", "json", "--max-count", "200"], timeout=10)
        if isinstance(parsed, list):
            return [entry for entry in parsed if isinstance(entry, dict)]
        return [parsed] if isinstance(parsed, dict) else []

    def _query(self, args: list[str], timeout: float) -> object:
        deadline = time.monotonic() + timeout
        try:
            with owned_agent_process(
                self.shutdown, [self.executable, *args], stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True,
                encoding=ENCODING, errors="replace",
            ) as (process, kill_tree):
                while True:
                    self.shutdown.check_force()
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        kill_tree()
                        return None
                    try:
                        output, _ = process.communicate(timeout=min(remaining, 0.2))
                        break
                    except subprocess.TimeoutExpired:
                        continue
                return parse_first_json_value(output) if not process.returncode and output.strip() else None
        except OSError:
            return None


def parse_codex_mode(value: str) -> CodexMode:
    normalized = value.strip().replace("-", "").replace("_", "").lower()
    if normalized == "dangerous":
        return CodexMode.DANGEROUS
    if normalized == "fullauto":
        return CodexMode.FULL_AUTO
    raise ValueError(f"Unsupported Codex mode: {value}")


def parse_default_agent(value: str | None) -> DefaultAgentSelection:
    if value is None:
        return None
    normalized = value.strip().lower()
    if normalized in {"", "null", "none", "auto", "detect"}:
        return None
    if normalized in {"manual", "human"}:
        return MANUAL_AGENT_VALUE
    if normalized == "claude":
        return AgentKind.CLAUDE
    if normalized == "codex":
        return AgentKind.CODEX
    if normalized == "kimi":
        return AgentKind.KIMI
    if normalized in {"deepseek", "deepcode", "ds"}:
        return AgentKind.DEEPSEEK
    if normalized in {"opencode", "oc"}:
        return AgentKind.OPENCODE
    if normalized in {"devin"}:
        return AgentKind.DEVIN
    raise ValueError(
        "Default agent must be auto, claude, codex, opencode, kimi, deepseek, devin, or manual."
    )


def format_default_agent(value: DefaultAgentSelection) -> str:
    if value is None:
        return "auto"
    if isinstance(value, AgentKind):
        return value.value
    return value


def agent_kind_from_value(value: str | None) -> AgentKind | None:
    if value is None:
        return None
    normalized = normalize_tag(value)
    if normalized in {"claude", "agent:claude", "agent=claude"}:
        return AgentKind.CLAUDE
    if normalized in {"codex", "agent:codex", "agent=codex"}:
        return AgentKind.CODEX
    if normalized in {"kimi", "agent:kimi", "agent=kimi"}:
        return AgentKind.KIMI
    if normalized in {
        "opencode",
        "opencode-go",
        "oc",
        "agent:opencode",
        "agent=opencode",
        "agent:opencode-go",
        "agent=opencode-go",
        "agent:oc",
        "agent=oc",
    }:
        return AgentKind.OPENCODE
    if normalized in {"devin", "agent:devin", "agent=devin"}:
        return AgentKind.DEVIN
    if normalized in {
        "deepseek",
        "deepcode",
        "ds",
        "agent:deepseek",
        "agent=deepseek",
        "agent:deepcode",
        "agent=deepcode",
        "agent:ds",
        "agent=ds",
    }:
        return AgentKind.DEEPSEEK
    return None


def parse_model_spec(value: str | None) -> ModelSpec | None:
    if value is None:
        return None
    raw = value.strip()
    if not raw:
        return None

    parts = [part.strip() for part in raw.split("/")]
    if any(not part for part in parts):
        raise ValueError(f"`Model: {raw}` contains an empty segment.")

    agent_kind = agent_kind_from_value(parts[0])
    if not agent_kind:
        return ModelSpec(raw=raw, agent_kind=None, model=raw, effort=None)

    if len(parts) < 2:
        raise ValueError(
            f"`Model: {raw}` must use `agent/model` or `agent/model/effort`."
        )
    model_parts = parts[1:]
    effort = None
    if len(model_parts) > 1 and model_parts[-1].strip().lower() in MODEL_EFFORT_LEVELS:
        effort = normalize_model_effort(model_parts[-1])
        model_parts = model_parts[:-1]
    model = "/".join(model_parts)
    if not model.strip():
        raise ValueError(f"`Model: {raw}` contains an empty model segment.")
    return ModelSpec(raw=raw, agent_kind=agent_kind, model=model, effort=effort)


def parse_default_model_settings(
    values: dict[str, object] | None, source: str
) -> dict[AgentKind, ModelSpec]:
    if not values:
        return {}

    parsed: dict[AgentKind, ModelSpec] = {}
    for key, value in values.items():
        agent_kind = agent_kind_from_value(key)
        if not agent_kind:
            continue
        if not isinstance(value, str) or not value.strip():
            continue
        try:
            parsed[agent_kind] = parse_agent_default_model(agent_kind, value)
        except ValueError as exc:
            raise ValueError(f"Invalid {source}.{key}: {exc}") from exc
    return parsed


def parse_agent_default_model(agent_kind: AgentKind, value: str) -> ModelSpec:
    raw = value.strip()
    parts = [part.strip() for part in raw.split("/")]
    if any(not part for part in parts):
        raise ValueError(f"`{raw}` contains an empty segment.")

    explicit_agent = agent_kind_from_value(parts[0])
    if explicit_agent:
        spec = parse_model_spec(raw)
        if spec is None or spec.agent_kind != agent_kind:
            raise ValueError(
                f"`{raw}` selects `{explicit_agent.value}`, but this default belongs to `{agent_kind.value}`."
            )
        return spec

    effort = None
    model = raw
    if len(parts) > 1 and parts[-1].strip().lower() in MODEL_EFFORT_LEVELS:
        effort = normalize_model_effort(parts[-1])
        model = "/".join(parts[:-1])
        if not model.strip():
            raise ValueError(f"`{raw}` contains an empty model segment.")
    return ModelSpec(
        raw=f"{agent_kind.value}/{raw}",
        agent_kind=agent_kind,
        model=model,
        effort=effort,
    )


def read_board_default_models(root_path: str) -> dict[AgentKind, ModelSpec]:
    marker_path = BoardPaths(root_path).kanban_marker_path
    if not os.path.exists(marker_path):
        return {}
    try:
        with open(marker_path, "r", encoding=ENCODING, errors="replace") as handle:
            values = parse_kanban_default_models(handle.read())
    except OSError:
        return {}
    return parse_default_model_settings(values, f"{marker_path}:defaultModels")


def backlog_priorities(content: str) -> dict[str, int]:
    """Read the board editor's folders.backlog.priorities block sequence."""
    parents: list[tuple[int, str]] = []
    ranks: dict[str, int] = {}
    for raw_line in content.lstrip("\ufeff").splitlines():
        line = strip_yaml_comment(raw_line).rstrip()
        if not line:
            continue
        item = line.lstrip(" ")
        indent = len(line) - len(item)
        if item.startswith("- "):
            if ([key for _, key in parents] == ["folders", "backlog", "priorities"]
                    and indent >= parents[-1][0]):
                name = unquote_yaml_scalar(item[2:].strip())
                ranks.setdefault(os.path.normcase(os.path.normpath(name)), len(ranks))
            continue
        while parents and indent <= parents[-1][0]:
            parents.pop()
        if item.endswith(":"):
            parents.append((indent, item[:-1]))
    return ranks


def parse_kanban_default_models(content: str) -> dict[str, object]:
    lines = content.splitlines()
    for index, line in enumerate(lines):
        match = re.match(r"^([A-Za-z][A-Za-z0-9_-]*)\s*:\s*(.*)$", line)
        if not match:
            continue
        if match.group(1) not in {
            "defaultModels",
            "defaultAgentModels",
            "agentDefaultModels",
        }:
            continue
        inline_value = strip_yaml_comment(match.group(2)).strip()
        if inline_value:
            return {}
        return parse_indented_string_map(lines[index + 1 :])
    return {}


def parse_indented_string_map(lines: list[str]) -> dict[str, object]:
    result: dict[str, object] = {}
    for line in lines:
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        indent = len(line) - len(line.lstrip(" "))
        if indent == 0:
            break
        match = re.match(r"^\s+([A-Za-z][A-Za-z0-9_-]*)\s*:\s*(.*)$", line)
        if not match:
            continue
        value = strip_yaml_comment(match.group(2)).strip()
        result[match.group(1)] = unquote_yaml_scalar(value)
    return result


def strip_yaml_comment(value: str) -> str:
    in_single = False
    in_double = False
    escaped = False
    for index, char in enumerate(value):
        if escaped:
            escaped = False
            continue
        if in_double and char == "\\":
            escaped = True
            continue
        if char == "'" and not in_double:
            in_single = not in_single
            continue
        if char == '"' and not in_single:
            in_double = not in_double
            continue
        if char == "#" and not in_single and not in_double and (index == 0 or value[index - 1].isspace()):
            return value[:index]
    return value


def unquote_yaml_scalar(value: str) -> str:
    if len(value) >= 2 and value[0] == value[-1] and value[0] in {"'", '"'}:
        return value[1:-1]
    return value


def normalize_model_effort(value: str) -> str:
    normalized = value.strip().lower()
    if normalized not in MODEL_EFFORT_LEVELS:
        raise ValueError(
            f"Unsupported model effort `{value}`. Use one of: "
            + ", ".join(sorted(MODEL_EFFORT_LEVELS))
            + "."
        )
    return normalized


def agent_kind_from_agent_id(value: str | None) -> AgentKind | None:
    if value is None:
        return None
    normalized = value.strip().lower()
    if is_opencode_session_id(normalized):
        return AgentKind.OPENCODE
    if is_devin_session_id(normalized):
        return AgentKind.DEVIN
    if re.fullmatch(
        r"session_[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
        normalized,
    ):
        return AgentKind.KIMI
    if not re.fullmatch(
        r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
        normalized,
    ):
        return None
    version = normalized[14]
    if version == "7":
        return AgentKind.CODEX
    if version == "4":
        return AgentKind.CLAUDE
    return None


def is_deepcode_session_id(value: str | None) -> bool:
    if value is None:
        return False
    return bool(
        re.fullmatch(
            r"[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}",
            value.strip().lower(),
        )
    )


def is_opencode_session_id(value: str | None) -> bool:
    if value is None:
        return False
    return bool(re.fullmatch(r"ses_[a-z0-9]+", value.strip(), re.I))


def is_devin_session_id(value: str | None) -> bool:
    if value is None:
        return False
    normalized = value.strip()
    return bool(re.fullmatch(r"devin[:_-][A-Za-z0-9][A-Za-z0-9._-]{5,127}", normalized, re.I))


def devin_cli_session_id(value: str | None) -> str:
    session_id = (value or "").strip()
    return re.sub(r"^devin[:_-]", "", session_id, flags=re.I)


def format_devin_session_id(value: str | None) -> str:
    session_id = devin_cli_session_id(value)
    if not session_id:
        return ""
    return f"devin:{session_id}"


def agent_kind_from_tags(tags: Sequence[str]) -> AgentKind | None:
    normalized_tags = {normalize_tag(tag) for tag in tags}
    claude_markers = {
        "claude",
        "agent:claude",
        "agent=claude",
        "ai:claude",
        "runner:claude",
        "use:claude",
        "use-claude",
    }
    codex_markers = {
        "codex",
        "agent:codex",
        "agent=codex",
        "ai:codex",
        "runner:codex",
        "use:codex",
        "use-codex",
    }
    kimi_markers = {
        "kimi",
        "agent:kimi",
        "agent=kimi",
        "ai:kimi",
        "runner:kimi",
        "use:kimi",
        "use-kimi",
    }
    opencode_markers = {
        "opencode",
        "oc",
        "agent:opencode",
        "agent=opencode",
        "agent:oc",
        "agent=oc",
        "ai:opencode",
        "ai:oc",
        "runner:opencode",
        "runner:oc",
        "use:opencode",
        "use:oc",
        "use-opencode",
        "use-oc",
    }
    devin_markers = {
        "devin",
        "agent:devin",
        "agent=devin",
        "ai:devin",
        "runner:devin",
        "use:devin",
        "use-devin",
    }
    deepseek_markers = {
        "deepseek",
        "deepcode",
        "ds",
        "agent:deepseek",
        "agent=deepseek",
        "agent:deepcode",
        "agent=deepcode",
        "agent:ds",
        "agent=ds",
        "ai:deepseek",
        "ai:deepcode",
        "ai:ds",
        "runner:deepseek",
        "runner:deepcode",
        "runner:ds",
        "use:deepseek",
        "use:deepcode",
        "use:ds",
        "use-deepseek",
        "use-deepcode",
        "use-ds",
    }
    has_claude = bool(normalized_tags & claude_markers)
    has_codex = bool(normalized_tags & codex_markers)
    has_kimi = bool(normalized_tags & kimi_markers)
    has_opencode = bool(normalized_tags & opencode_markers)
    has_devin = bool(normalized_tags & devin_markers)
    has_deepseek = bool(normalized_tags & deepseek_markers)
    if has_claude and not has_codex and not has_kimi and not has_opencode and not has_devin and not has_deepseek:
        return AgentKind.CLAUDE
    if has_codex and not has_claude and not has_kimi and not has_opencode and not has_devin and not has_deepseek:
        return AgentKind.CODEX
    if has_kimi and not has_claude and not has_codex and not has_opencode and not has_devin and not has_deepseek:
        return AgentKind.KIMI
    if has_opencode and not has_claude and not has_codex and not has_kimi and not has_devin and not has_deepseek:
        return AgentKind.OPENCODE
    if has_devin and not has_claude and not has_codex and not has_kimi and not has_opencode and not has_deepseek:
        return AgentKind.DEVIN
    if has_deepseek and not has_claude and not has_codex and not has_kimi and not has_opencode and not has_devin:
        return AgentKind.DEEPSEEK
    return None


def has_manual_agent_tag(tags: Sequence[str]) -> bool:
    normalized_tags = {normalize_tag(tag) for tag in tags}
    manual_markers = {
        "manual",
        "human",
        "agent:manual",
        "agent=manual",
        "agent:human",
        "agent=human",
        "ai:manual",
        "ai:human",
        "runner:manual",
        "runner:human",
        "use:manual",
        "use:human",
        "use-manual",
        "use-human",
        "no-agent",
        "noagent",
        "user-managed",
    }
    return bool(normalized_tags & manual_markers)


def parse_tags(value: str | None) -> list[str]:
    if not value:
        return []
    return [
        item.strip()
        for item in re.split(r"[,;\s]+", value)
        if item.strip()
    ]


def normalize_tag(value: str) -> str:
    return value.strip().lstrip("#").lower()


def deepcode_project_code(project_root: str) -> str:
    legacy_code = project_root.replace("\\", "-").replace("/", "-").replace(":", "")
    if len(legacy_code) <= 64:
        return legacy_code
    normalized_root = os.path.abspath(project_root)
    hash_input = normalized_root.lower() if IS_WINDOWS else normalized_root
    digest = hashlib.sha256(hash_input.encode(ENCODING)).hexdigest()[:16]
    prefix_limit = 64 - 16 - 1
    prefix = sanitize_deepcode_project_code_part(os.path.basename(normalized_root))[
        :prefix_limit
    ].rstrip("-.")
    return f"{prefix or 'project'}-{digest}"


def sanitize_deepcode_project_code_part(value: str) -> str:
    sanitized = re.sub(r"[^A-Za-z0-9._-]", "-", value)
    sanitized = re.sub(r"-+", "-", sanitized)
    return sanitized.strip("-.")


def codex_model_arguments(model_spec: ModelSpec | None) -> list[str]:
    if not model_spec:
        return []
    args = ["--model", model_spec.model]
    if model_spec.effort:
        args.extend(["-c", f'model_reasoning_effort="{model_spec.effort}"'])
    return args


def claude_model_arguments(model_spec: ModelSpec | None) -> list[str]:
    if not model_spec:
        return []
    args = ["--model", model_spec.model]
    if model_spec.effort:
        args.extend(["--effort", resolve_claude_effort(model_spec.effort)])
    return args


def resolve_claude_effort(effort: str) -> str:
    # The Claude CLI rejects `ultra` (warns and falls back to its default),
    # so map it to the highest supported level instead of passing it through.
    if effort.strip().lower() == "ultra":
        return "max"
    return effort


def kimi_model_arguments(model_spec: ModelSpec | None) -> list[str]:
    if not model_spec:
        return []
    return ["--model", resolve_kimi_model_alias(model_spec.model)]


def kimi_environment(model_spec: ModelSpec | None) -> dict[str, str]:
    if not model_spec or not model_spec.effort:
        return {}
    return {"KIMI_MODEL_THINKING_EFFORT": model_spec.effort}


def resolve_kimi_model_alias(model: str) -> str:
    aliases = configured_kimi_model_aliases()
    if not aliases:
        return model
    by_lower = {alias.lower(): alias for alias in aliases}
    existing = by_lower.get(model.lower())
    if existing:
        return existing
    if "/" not in model:
        kimi_code_alias = by_lower.get(f"kimi-code/{model}".lower())
        if kimi_code_alias:
            return kimi_code_alias
        suffix_matches = [
            alias for alias in aliases if alias.lower().endswith("/" + model.lower())
        ]
        if len(suffix_matches) == 1:
            return suffix_matches[0]
    return model


def configured_kimi_model_aliases() -> list[str]:
    config_path = Path(kimi_home_path()) / "config.toml"
    try:
        content = read_text(str(config_path))
    except OSError:
        return []
    aliases: list[str] = []
    seen: set[str] = set()
    for line in content.replace("\r\n", "\n").split("\n"):
        match = re.match(r'^\s*\[models\."([^"]+)"\]\s*$', line)
        if not match:
            match = re.match(r"^\s*\[models\.([^\]\s]+)\]\s*$", line)
        if not match:
            continue
        alias = match.group(1).strip()
        normalized = alias.lower()
        if alias and normalized not in seen:
            seen.add(normalized)
            aliases.append(alias)
    return aliases


def trust_kimi_workspace(work_dir: str) -> None:
    expanded = os.path.expanduser(os.path.expandvars(work_dir))
    root = ntpath.abspath(expanded) if is_windows_absolute_path(expanded) else os.path.abspath(expanded)
    key = encode_kimi_workdir_key(root)
    trust_dir = os.path.join(kimi_home_path(), "workspace-trust")
    os.makedirs(trust_dir, exist_ok=True)
    trust_path = os.path.join(trust_dir, key)
    if os.path.exists(trust_path):
        return
    payload = {
        "root": root,
        "trustedAt": int(time.time() * 1000),
    }
    write_text(trust_path, json.dumps(payload, separators=(",", ":")))


def kimi_home_path() -> str:
    configured_home = os.environ.get("KIMI_CODE_HOME", "").strip()
    if configured_home:
        return os.path.abspath(os.path.expanduser(os.path.expandvars(configured_home)))
    return os.path.join(str(Path.home()), ".kimi-code")


def encode_kimi_workdir_key(work_dir: str) -> str:
    normalized = normalize_kimi_workdir(work_dir)
    name = normalized.replace("\\", "/").split("/")[-1] or normalized
    slug = slugify_kimi_workdir_name(name)
    digest = hashlib.sha256(normalized.encode(ENCODING)).hexdigest()[:12]
    return f"wd_{slug}_{digest}"


def normalize_kimi_workdir(work_dir: str) -> str:
    if is_windows_absolute_path(work_dir):
        normalized = ntpath.abspath(work_dir).replace("\\", "/")
    else:
        normalized = os.path.abspath(work_dir).replace("\\", "/")
    if len(normalized) > 3:
        normalized = normalized.rstrip("/")
    return normalized


def is_windows_absolute_path(value: str) -> bool:
    return bool(re.match(r"^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)", value))


def slugify_kimi_workdir_name(name: str) -> str:
    slug = re.sub(r"[^a-z0-9._-]+", "-", name.lower()).strip("-")[:40].strip("-")
    return slug if slug and slug not in {".", ".."} else "workspace"


def deepseek_model_environment(model_spec: ModelSpec | None) -> dict[str, str]:
    if not model_spec:
        return {}
    env = {"DEEPCODE_MODEL": model_spec.model}
    if model_spec.effort:
        if model_spec.effort not in {"high", "max"}:
            raise ValueError(
                f"`Model: {model_spec.raw}` sets effort `{model_spec.effort}`, but Deep Code supports only high or max reasoning effort."
            )
        env["DEEPCODE_THINKING_ENABLED"] = "true"
        env["DEEPCODE_REASONING_EFFORT"] = model_spec.effort
    return env


def opencode_model_arguments(model_spec: ModelSpec | None) -> list[str]:
    if not model_spec:
        return []
    model = model_spec.model
    if model_spec.agent_kind == AgentKind.OPENCODE and "/" not in model:
        model = f"opencode-go/{model}"
    args = ["--model", model]
    if model_spec.effort:
        args.extend(["--variant", model_spec.effort])
    return args


def devin_model_arguments(model_spec: ModelSpec | None) -> list[str]:
    if not model_spec:
        return []
    model = model_spec.model
    if model_spec.effort:
        model = f"{model}-{model_spec.effort}"
    return ["--model", model]


def codex_mode_arguments(mode: CodexMode) -> list[str]:
    if mode == CodexMode.DANGEROUS:
        return ["--dangerously-bypass-approvals-and-sandbox"]
    if mode == CodexMode.FULL_AUTO:
        return ["--full-auto"]
    raise ValueError(f"Unsupported Codex mode: {mode}")


def claude_permission_arguments(mode: CodexMode) -> list[str]:
    if mode == CodexMode.DANGEROUS:
        return ["--permission-mode", "bypassPermissions"]
    if mode == CodexMode.FULL_AUTO:
        return ["--permission-mode", "auto"]
    raise ValueError(f"Unsupported Codex mode: {mode}")


def opencode_permission_arguments(mode: CodexMode) -> list[str]:
    if mode in {CodexMode.DANGEROUS, CodexMode.FULL_AUTO}:
        return ["--auto"]
    raise ValueError(f"Unsupported Codex mode: {mode}")


def devin_permission_arguments(mode: CodexMode) -> list[str]:
    if mode == CodexMode.DANGEROUS:
        return ["--permission-mode", "bypass"]
    if mode == CodexMode.FULL_AUTO:
        return ["--permission-mode", "accept-edits"]
    raise ValueError(f"Unsupported Codex mode: {mode}")


def output_excerpt(line: str) -> str:
    if len(line) > OUTPUT_LINE_CHARS:
        return line[:OUTPUT_LINE_CHARS - 3] + "..."
    return line


def parse_codex_json_line(line: str, state: dict[str, str]) -> None:
    try:
        payload = json.loads(line)
    except json.JSONDecodeError:
        return
    if not isinstance(payload, dict):
        return
    event_type = str(payload.get("type", ""))
    if event_type.lower() == "thread.started":
        state["session_id"] = str(payload.get("thread_id") or "")
        return
    if event_type.lower() != "item.completed":
        return
    item = payload.get("item")
    if not isinstance(item, dict):
        return
    if str(item.get("type", "")).lower() == "agent_message":
        state["final_agent_message"] = str(item.get("text") or "")


def record_plain_agent_line(line: str, state: dict[str, str], *, status_only: bool = False) -> None:
    previous = state.get("final_agent_message", "")
    if PromptFactory.summary_regex.fullmatch(line) and PromptFactory.status_regex.fullmatch(previous):
        state["final_agent_message"] = previous + "\n" + line
    elif line.strip() == "```" and PromptFactory.final_block.fullmatch(previous):
        state["final_agent_message"] = previous + "\n" + line
    elif line.strip() and (not status_only or PromptFactory.status_regex.fullmatch(line)):
        state["final_agent_message"] = line


def parse_claude_json_line(line: str, state: dict[str, str]) -> None:
    try:
        payload = json.loads(line)
    except json.JSONDecodeError:
        record_plain_agent_line(line, state)
        return
    if not isinstance(payload, dict):
        return

    session_id = find_nested_string(payload, "session_id") or find_nested_string(payload, "sessionId")
    if session_id:
        state["session_id"] = session_id

    event_type = str(payload.get("type", "")).lower()
    if event_type == "result":
        result = payload.get("result")
        if isinstance(result, str):
            state["final_agent_message"] = result
            return
    text = ""
    if event_type == "assistant":
        message = payload.get("message")
        text = extract_claude_message_text(message)
    if text:
        state["final_agent_message"] = text


def parse_kimi_json_line(line: str, state: dict[str, str]) -> None:
    try:
        payload = json.loads(line)
    except json.JSONDecodeError:
        record_plain_agent_line(line, state)
        return
    if not isinstance(payload, dict):
        return

    session_id = (
        find_nested_string(payload, "session_id")
        or find_nested_string(payload, "sessionId")
    )
    if session_id and agent_kind_from_agent_id(session_id) == AgentKind.KIMI:
        state["session_id"] = session_id

    role = str(payload.get("role", "")).lower()
    if role == "assistant" and isinstance(payload.get("content"), str):
        state["final_agent_message"] = str(payload.get("content") or "")


def parse_opencode_json_line(line: str, state: dict[str, str]) -> None:
    try:
        payload = json.loads(line)
    except json.JSONDecodeError:
        record_plain_agent_line(line, state, status_only=True)
        return

    session_id = (
        find_nested_string(payload, "sessionID")
        or find_nested_string(payload, "sessionId")
        or find_nested_string(payload, "session_id")
    )
    if session_id and is_opencode_session_id(session_id):
        state["session_id"] = session_id

    if isinstance(payload, dict) and payload.get("type") == "error" and not state.get("failure_detail"):
        error = payload.get("error")
        data = error.get("data") if isinstance(error, dict) else None
        message = data.get("message") if isinstance(data, dict) else None
        if isinstance(message, str) and message.strip():
            state["failure_detail"] = " ".join(message.split())[:500]
    text = extract_opencode_message_text(payload)
    if text:
        state["final_agent_message"] = text


def parse_devin_line(line: str, state: dict[str, str]) -> None:
    stripped = strip_ansi(line).strip()
    if not stripped:
        return
    try:
        payload = json.loads(stripped)
    except json.JSONDecodeError:
        session_id = extract_devin_session_id_from_text(stripped)
        if session_id:
            state["session_id"] = format_devin_session_id(session_id)
        record_plain_agent_line(stripped, state)
        return

    session_id = find_devin_session_id(payload)
    if session_id:
        state["session_id"] = format_devin_session_id(session_id)
    text = extract_devin_record_text(payload)
    if text:
        state["final_agent_message"] = text


def extract_deepcode_message_text(entry: object) -> str:
    if not isinstance(entry, dict):
        return ""
    if str(entry.get("role", "")).lower() != "assistant":
        return ""
    content = entry.get("content")
    if isinstance(content, str) and content.strip():
        return content.strip()
    message_params = entry.get("messageParams")
    if isinstance(message_params, dict):
        reasoning = message_params.get("reasoning_content")
        if isinstance(reasoning, str) and "ORCHESTRATOR_STATUS:" in reasoning:
            return reasoning.strip()
    return ""


def extract_deepcode_user_questions(entry: object) -> list[str]:
    if not isinstance(entry, dict):
        return []
    if str(entry.get("role", "")).lower() != "tool":
        return []
    content = entry.get("content")
    if not isinstance(content, str) or not content.strip():
        return []
    try:
        payload = json.loads(content)
    except json.JSONDecodeError:
        return []
    if not isinstance(payload, dict) or payload.get("awaitUserResponse") is not True:
        return []
    metadata = payload.get("metadata")
    if not isinstance(metadata, dict) or metadata.get("kind") != "ask_user_question":
        return []
    questions = metadata.get("questions")
    if not isinstance(questions, list):
        return []
    result: list[str] = []
    for item in questions:
        if not isinstance(item, dict):
            continue
        question = item.get("question")
        if isinstance(question, str) and question.strip():
            result.append(question.strip())
    return result


def strip_ansi(value: str) -> str:
    return re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", value)


def find_nested_string(value: object, key: str) -> str | None:
    if isinstance(value, dict):
        raw = value.get(key)
        if isinstance(raw, str) and raw.strip():
            return raw.strip()
        for child in value.values():
            found = find_nested_string(child, key)
            if found:
                return found
    elif isinstance(value, list):
        for child in value:
            found = find_nested_string(child, key)
            if found:
                return found
    return None


def find_nested_string_for_keys(value: object, keys: set[str]) -> str | None:
    normalized_keys = {key.lower() for key in keys}
    if isinstance(value, dict):
        for raw_key, raw_value in value.items():
            if str(raw_key).lower() in normalized_keys and isinstance(raw_value, str) and raw_value.strip():
                return raw_value.strip()
        for child in value.values():
            found = find_nested_string_for_keys(child, normalized_keys)
            if found:
                return found
    elif isinstance(value, list):
        for child in value:
            found = find_nested_string_for_keys(child, normalized_keys)
            if found:
                return found
    return None


def find_devin_session_id(value: object) -> str | None:
    return find_nested_string_for_keys(
        value,
        {
            "session_id",
            "sessionId",
            "sessionID",
            "session",
            "conversation_id",
            "conversationId",
            "id",
        },
    )


def extract_devin_session_id_from_text(value: str) -> str | None:
    match = re.search(
        r"\b(?:devin\s+)?session(?:\s+id)?\s*[:=]\s*([A-Za-z0-9][A-Za-z0-9._-]{5,127})\b",
        value,
        re.I,
    )
    return match.group(1) if match else None


def extract_claude_message_text(message: object) -> str:
    if isinstance(message, str):
        return message
    if not isinstance(message, dict):
        return ""
    content = message.get("content")
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        parts: list[str] = []
        for item in content:
            if isinstance(item, dict) and isinstance(item.get("text"), str):
                parts.append(item["text"])
        return "\n".join(parts).strip()
    return ""


def extract_devin_record_text(entry: object) -> str:
    if isinstance(entry, str):
        return entry.strip()
    if not isinstance(entry, dict):
        return ""
    role = str(entry.get("role") or entry.get("author") or "").lower()
    if role and role not in {"assistant", "agent", "devin"}:
        return ""
    content = (
        entry.get("content")
        or entry.get("text")
        or entry.get("message")
        or entry.get("response")
        or entry.get("result")
    )
    if isinstance(content, str) and content.strip():
        return content.strip()
    if isinstance(content, dict):
        return extract_devin_record_text(content)
    if isinstance(content, list):
        parts: list[str] = []
        for item in content:
            text = extract_devin_record_text(item)
            if text:
                parts.append(text)
        return "\n".join(parts).strip()
    messages = entry.get("messages")
    if isinstance(messages, list):
        return devin_final_message_from_messages(messages)
    return ""


def devin_final_message_from_messages(messages: list[object]) -> str:
    for message in reversed(messages):
        text = extract_devin_record_text(message)
        if text:
            return text
    return ""


def devin_export_payload(path: str) -> object | None:
    try:
        return parse_first_json_value(read_text(path))
    except OSError:
        return None


def devin_final_message_from_export(path: str) -> str:
    payload = devin_export_payload(path)
    if payload is None:
        return ""
    if isinstance(payload, dict):
        messages = payload.get("messages") or payload.get("turns") or payload.get("items")
        if isinstance(messages, list):
            return devin_final_message_from_messages(messages)
    text = extract_devin_record_text(payload)
    return text


def devin_session_id_from_export(path: str) -> str:
    payload = devin_export_payload(path)
    if payload is None:
        return ""
    session_id = find_devin_session_id(payload)
    return format_devin_session_id(session_id) if session_id else ""


def extract_opencode_message_text(entry: object) -> str:
    if not isinstance(entry, dict):
        return ""
    role = str(
        entry.get("role")
        or (entry.get("info") if isinstance(entry.get("info"), dict) else {}).get("role")
        or ""
    ).lower()
    if role and role != "assistant":
        return ""
    content = entry.get("content") or entry.get("text")
    if isinstance(content, str) and content.strip():
        return content.strip()
    parts = entry.get("parts")
    if isinstance(parts, list):
        text_parts = [
            str(part.get("text") or "").strip()
            for part in parts
            if isinstance(part, dict) and str(part.get("type") or "").lower() == "text"
        ]
        return "\n".join(part for part in text_parts if part).strip()
    part = entry.get("part")
    if isinstance(part, dict):
        return extract_opencode_message_text(part)
    message = entry.get("message")
    if isinstance(message, dict):
        return extract_opencode_message_text(message)
    return ""


def extract_opencode_export_assistant_message(exported: dict[str, object]) -> str:
    messages = exported.get("messages")
    if not isinstance(messages, list):
        return ""
    for message in reversed(messages):
        text = extract_opencode_message_text(message)
        if text:
            return text
    return ""


def parse_first_json_value(text: str) -> object | None:
    decoder = json.JSONDecoder()
    for index, char in enumerate(text):
        if char not in "[{":
            continue
        try:
            value, _end = decoder.raw_decode(text[index:])
            return value
        except json.JSONDecodeError:
            continue
    return None


def task_title(card: "TaskCard") -> str:
    match = re.search(r"(?m)^\s*#{1,6}\s+(.+?)\s*$", card.content)
    if match:
        title = match.group(1).strip()
        if title:
            return title[:120]
    fallback = os.path.splitext(os.path.basename(card.path))[0].replace("-", " ").strip()
    return fallback[:120] if fallback else "Kanban task"


@dataclass(frozen=True)
class CardSection:
    start: int
    body_start: int
    end: int


class CardSections:
    def __init__(self, content: str) -> None:
        self.content = content
        self.by_heading: dict[tuple[int, str], CardSection] = {}
        self.open_fence = ""
        pending: list[tuple[int, str, int, int]] = []

        def close_sections(depth: int, end: int) -> None:
            while pending and pending[-1][0] >= depth:
                level, title, start, body_start = pending.pop()
                self.by_heading.setdefault((level, title), CardSection(start, body_start, end))

        offset = 0
        for line in content.splitlines(keepends=True):
            start = offset
            offset += len(line)
            text = line.rstrip("\r\n")
            marker = re.match(r"^ {0,3}(`{3,}|~{3,})(.*)$", text)
            if marker:
                run, suffix = marker.groups()
                if self.open_fence:
                    if run.startswith(self.open_fence) and not suffix.strip():
                        self.open_fence = ""
                elif run[0] != "`" or "`" not in suffix:
                    self.open_fence = run
                continue
            if self.open_fence:
                continue
            header = re.fullmatch(r" {0,3}(#{1,6})[ \t]+(.*)", text)
            if header:
                depth = len(header[1])
                title = re.sub(r"[ \t]+#+[ \t]*$", "", header[2]).strip()
                # The board places these fields beside Comments using level-three headings.
                peer_depth = 2 if depth == 3 and title in {"Changes", "Report"} else depth
                close_sections(peer_depth, start)
                pending.append((depth, title, start, offset))
        close_sections(1, len(content))

    def body(self, heading: str, level: int) -> str:
        section = self.by_heading.get((level, heading))
        return self.content[section.body_start:section.end].strip("\r\n") if section else ""


def get_section_body(content: str, heading: str, level: int = 2) -> str:
    return CardSections(content).body(heading, level)


def ensure_task_template(content: str) -> str:
    updated = content
    updated = ensure_metadata_line(updated, "Project")
    updated = ensure_metadata_line(updated, "Model")
    updated = ensure_metadata_line(updated, "Agent")
    updated = ensure_metadata_line(updated, "Repo")
    updated = migrate_legacy_sections(updated)
    updated = ensure_section(updated, "Description")
    updated = ensure_section(updated, "Comments")
    updated = ensure_section(updated, "Report", 3)
    return updated


def metadata_end(content: str) -> int:
    seen_title = False
    boundary = re.compile(r"^ {0,3}\ufeff?(?:(#{1,6})[ \t]+\S|`{3,}|~{3,})", re.M)
    for match in boundary.finditer(content):
        if seen_title or match[1] != "#":
            return match.start()
        seen_title = True
    return len(content)


def find_metadata_line(content: str, key: str) -> re.Match[str] | None:
    pattern = re.compile(rf"^{re.escape(key)}[ \t]*:[ \t]*([^\r\n]*)", re.I | re.M)
    return pattern.search(content, 0, metadata_end(content))


def ensure_metadata_line(content: str, key: str) -> str:
    return content if find_metadata_line(content, key) else set_metadata_value(content, key, "")


def set_metadata_value(content: str, key: str, value: str) -> str:
    match = find_metadata_line(content, key)
    replacement = f"{key}: {value}".rstrip()
    if match:
        return content[:match.start()] + replacement + content[match.end():]
    end = metadata_end(content)
    header = content[:end].rstrip("\r\n")
    separator = "\n" if header else ""
    return header + separator + replacement + "\n\n" + content[end:]


def ensure_section(content: str, heading: str, level: int = 2) -> str:
    sections = CardSections(content)
    if (level, heading) in sections.by_heading:
        return content
    suffix = "" if content.endswith("\n") else "\n"
    if sections.open_fence:
        suffix += sections.open_fence + "\n\n"
    return content + suffix + f"{'#' * level} {heading}\n\n"


def set_section_body(content: str, heading: str, body: str, level: int = 2) -> str:
    content = ensure_section(content, heading, level)
    section = CardSections(content).by_heading[(level, heading)]
    prefix = content[:section.body_start].rstrip("\r\n") + "\n\n"
    normalized = body.strip("\r\n")
    return prefix + (normalized + "\n\n" if normalized else "") + content[section.end:]


def migrate_legacy_sections(content: str) -> str:
    updated = migrate_legacy_wip(content)
    updated = migrate_legacy_report(updated)
    return updated


def migrate_legacy_wip(content: str) -> str:
    section = CardSections(content).by_heading.get((2, "WIP"))
    if section is None:
        return content
    if not has_section(content, "Comments"):
        return content[:section.start] + "## Comments\n" + content[section.body_start:]
    legacy_body = get_section_body(content, "WIP")
    merged_comments = merge_bodies(get_section_body(content, "Comments"), legacy_body)
    updated = set_section_body(content, "Comments", merged_comments)
    return remove_section(updated, "WIP")


def migrate_legacy_report(content: str) -> str:
    legacy = CardSections(content).by_heading.get((2, "Report"))
    if legacy is None:
        return content
    if has_section(content, "Report", 3):
        bodies = [get_section_body(content, "Report", depth) for depth in (3, 2)]
        merged_report = "\n\n".join(filter(None, bodies))
        return set_section_body(remove_section(content, "Report"), "Report", merged_report, 3)
    return content[:legacy.start] + "### Report\n" + content[legacy.body_start:]


def has_section(content: str, heading: str, level: int = 2) -> bool:
    return (level, heading) in CardSections(content).by_heading


def remove_section(content: str, heading: str, level: int = 2) -> str:
    section = CardSections(content).by_heading.get((level, heading))
    return content[:section.start] + content[section.end:] if section else content


def merge_bodies(existing: str, additional: str) -> str:
    if not has_meaningful_body(existing):
        return additional.strip()
    if not has_meaningful_body(additional):
        return existing.strip()
    return existing.rstrip() + "\n===\n" + additional.strip()


def format_comment_topic(note: str) -> str:
    lines: list[str] = []
    for line in note.replace("\r\n", "\n").split("\n"):
        trimmed = line.strip()
        if not trimmed:
            continue
        if trimmed.startswith(">"):
            trimmed = trimmed.lstrip("> ").strip()
        if trimmed:
            lines.append(f"> {trimmed}")
    return "\n".join(lines)


def has_meaningful_body(body: str) -> bool:
    for line in body.replace("\r\n", "\n").split("\n"):
        trimmed = line.strip()
        if trimmed and trimmed != "===":
            return True
    return False


def normalize_comment_body(body: str) -> str:
    lines = [line.rstrip() for line in body.replace("\r\n", "\n").split("\n")]
    return "\n".join(lines).strip()


def read_seed_file(invocation_directory: str, relative_path: str, fallback: str) -> str:
    candidate = os.path.join(invocation_directory, relative_path)
    if os.path.exists(candidate):
        return read_text(candidate)
    return fallback


def read_text(path: str) -> str:
    with open(path, "r", encoding=ENCODING, errors="replace") as handle:
        return handle.read()


def write_text(path: str, content: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding=ENCODING, newline="\n") as handle:
        handle.write(content)


if IS_WINDOWS:
    import _winapi
    import ctypes
    from ctypes import wintypes

    class _ThreadEntry(ctypes.Structure):
        _fields_ = [
            ("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD),
            ("th32ThreadID", wintypes.DWORD), ("th32OwnerProcessID", wintypes.DWORD),
            ("tpBasePri", wintypes.LONG), ("tpDeltaPri", wintypes.LONG),
            ("dwFlags", wintypes.DWORD),
        ]

    def _kernel_api(name, result, *args):
        return ctypes.WINFUNCTYPE(result, *args, use_last_error=True)((name, ctypes.windll.kernel32))

    _create_job = _kernel_api("CreateJobObjectW", wintypes.HANDLE, ctypes.c_void_p, wintypes.LPCWSTR)
    _assign_job = _kernel_api("AssignProcessToJobObject", wintypes.BOOL, wintypes.HANDLE, wintypes.HANDLE)
    _terminate_job = _kernel_api("TerminateJobObject", wintypes.BOOL, wintypes.HANDLE, wintypes.UINT)
    _thread_snapshot = _kernel_api("CreateToolhelp32Snapshot", wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD)
    _first_thread = _kernel_api("Thread32First", wintypes.BOOL, wintypes.HANDLE, ctypes.POINTER(_ThreadEntry))
    _next_thread = _kernel_api("Thread32Next", wintypes.BOOL, wintypes.HANDLE, ctypes.POINTER(_ThreadEntry))
    _open_thread = _kernel_api("OpenThread", wintypes.HANDLE, wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    _thread_pid = _kernel_api("GetProcessIdOfThread", wintypes.DWORD, wintypes.HANDLE)
    _resume_thread = _kernel_api("ResumeThread", wintypes.DWORD, wintypes.HANDLE)


def _resume_windows_agent(pid: int) -> None:
    # Popen closes the primary thread handle returned by CreateProcess. The
    # CREATE_SUSPENDED child has a single thread and cannot spawn descendants yet.
    snapshot = _thread_snapshot(0x4, 0)  # TH32CS_SNAPTHREAD
    if snapshot == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        entry = _ThreadEntry()
        entry.dwSize = ctypes.sizeof(entry)
        found = _first_thread(snapshot, ctypes.byref(entry))
        while found:
            if entry.th32OwnerProcessID == pid:
                # THREAD_SUSPEND_RESUME | THREAD_QUERY_LIMITED_INFORMATION
                thread = _open_thread(0x0002 | 0x0800, False, entry.th32ThreadID)
                if not thread:
                    raise ctypes.WinError(ctypes.get_last_error())
                try:
                    if _thread_pid(thread) != pid:
                        raise OSError(f"Primary thread for suspended agent {pid} disappeared")
                    if _resume_thread(thread) == 0xFFFFFFFF:
                        raise ctypes.WinError(ctypes.get_last_error())
                    return
                finally:
                    _winapi.CloseHandle(thread)
            entry.dwSize = ctypes.sizeof(entry)
            found = _next_thread(snapshot, ctypes.byref(entry))
        raise OSError(f"No primary thread found for suspended agent {pid}")
    finally:
        _winapi.CloseHandle(snapshot)


@contextmanager
def windows_agent_job(process):
    """Assign a suspended Popen child to its own job and yield a tree terminator."""
    job = None
    lock = threading.Lock()
    try:
        try:
            job = _create_job(None, None)
            if not job or not _assign_job(job, int(process._handle)):
                raise ctypes.WinError(ctypes.get_last_error())
            _resume_windows_agent(process.pid)
        except BaseException:
            process.kill()
            process.wait()
            raise

        def terminate():
            with lock:
                if job and not _terminate_job(job, 1):
                    raise ctypes.WinError(ctypes.get_last_error())

        yield terminate
    finally:
        with lock:
            if job:
                _winapi.CloseHandle(job)
                job = None


def terminate_process_tree(process_id: int, *, force: bool = True) -> None:
    if process_id <= 0:
        return
    if IS_WINDOWS:
        subprocess.run(
            ["taskkill", "/PID", str(process_id), "/T", "/F"],
            text=True,
            encoding=ENCODING,
            errors="replace",
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        return
    try:
        os.killpg(process_id, signal.SIGKILL if force else signal.SIGTERM)
    except ProcessLookupError:
        pass


def exclude_local_git_path(repo_path: str, pattern: str) -> None:
    exclude_path = os.path.join(repo_path, ".git", "info", "exclude")
    if not os.path.isfile(exclude_path):
        return
    try:
        existing = read_text(exclude_path)
    except OSError:
        return
    lines = [line.strip() for line in existing.splitlines()]
    if pattern in lines:
        return
    suffix = "" if existing.endswith(("\n", "\r")) or not existing else "\n"
    try:
        with open(exclude_path, "a", encoding=ENCODING, newline="\n") as handle:
            handle.write(f"{suffix}{pattern}\n")
    except OSError:
        pass


def make_unique_directory_path(parent_directory: str, desired_name: str) -> str:
    os.makedirs(parent_directory, exist_ok=True)
    candidate = os.path.join(parent_directory, desired_name)
    if not os.path.lexists(candidate):
        return candidate
    counter = 2
    while True:
        next_candidate = os.path.join(parent_directory, f"{desired_name}-{counter}")
        if not os.path.lexists(next_candidate):
            return next_candidate
        counter += 1


def make_unique_file_path(desired_path: str) -> str:
    if not os.path.exists(desired_path):
        return desired_path
    directory = os.path.dirname(desired_path)
    file_name, extension = os.path.splitext(os.path.basename(desired_path))
    suffix_match = re.match(r"^(.+)-(\d+)$", file_name)
    suffix_width = 0
    counter = 2
    if suffix_match:
        file_name = suffix_match.group(1)
        suffix_width = len(suffix_match.group(2))
        counter = int(suffix_match.group(2)) + 1
    while True:
        suffix = str(counter).zfill(suffix_width) if suffix_width > 1 else str(counter)
        candidate = os.path.join(directory, f"{file_name}-{suffix}{extension}")
        if not os.path.exists(candidate):
            return candidate
        counter += 1


def sanitize_file_name(value: str) -> str:
    sanitized = re.sub(r'[<>:"/\\|?*\x00-\x1f]+', "-", value).strip()
    return sanitized or "item"


def normalize_path(path: str) -> str:
    normalized = os.path.abspath(path).replace("\\", "/")
    if len(normalized) > 3:
        normalized = normalized.rstrip("/")
    return normalized.lower() if IS_WINDOWS else normalized


def path_equals(left: str, right: str) -> bool:
    return normalize_path(left) == normalize_path(right)


def path_startswith(candidate: str, root: str) -> bool:
    normalized_candidate = normalize_path(candidate)
    normalized_root = normalize_path(root)
    return normalized_candidate == normalized_root or normalized_candidate.startswith(
        normalized_root.rstrip("/") + "/"
    )


def paths_overlap(left: str, right: str) -> bool:
    return path_startswith(left, right) or path_startswith(right, left)


def has_linked_git_worktrees(path: str) -> bool:
    git_dir = os.path.join(path, ".git")
    return os.path.isfile(git_dir) or os.path.isdir(os.path.join(git_dir, "worktrees"))


def is_directory_link(path: str) -> bool:
    if IS_WINDOWS and hasattr(os.path, "isjunction"):
        return os.path.islink(path) or os.path.isjunction(path)
    if IS_WINDOWS:
        # realpath also resolves junctions on Python versions before isjunction().
        expected = os.path.join(os.path.realpath(os.path.dirname(path)), os.path.basename(path))
        return not path_equals(os.path.realpath(path), expected)
    return os.path.islink(path)


def workspace_move_pipe_name(board_root: str) -> str:
    return "kanban-fs-mover-" + hash_path(board_root)


def hash_path(path: str) -> str:
    return hashlib.sha256(normalize_path(path).encode(ENCODING)).hexdigest()[:16]


def candidate_status_ports(board_root: str) -> list[int]:
    digest = hashlib.sha256(normalize_path(board_root).encode(ENCODING)).digest()
    seed = (digest[0] << 8) | digest[1]
    return [41000 + ((seed + index * 997) % 20000) for index in range(32)]


def normalize_executable(configured_executable: str) -> str:
    executable = (configured_executable or "").strip().strip('"') or "codex"
    executable = os.path.expandvars(os.path.expanduser(executable))
    return executable


def is_path_like(executable: str) -> bool:
    return os.path.isabs(executable) or "/" in executable or "\\" in executable


def executable_candidates(executable_path: str) -> list[str]:
    candidates = [executable_path]
    if os.path.splitext(executable_path)[1]:
        return candidates
    if IS_WINDOWS:
        candidates.extend([f"{executable_path}.exe", f"{executable_path}.cmd", f"{executable_path}.bat"])
    return candidates


def utc_now_iso() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z")


def quote_arg(value: str) -> str:
    if re.search(r"\s", value):
        return '"' + value.replace('"', '\\"') + '"'
    return value


def build_toast_xml(title: str, message: str, task_path: str) -> str:
    task_uri = Path(task_path).absolute().as_uri() if not task_path.startswith("\\\\") else "file://" + quote(task_path.replace("\\", "/"))
    return (
        f'<toast activationType="protocol" launch="{escape_xml(task_uri)}">'
        f"<visual><binding template=\"ToastGeneric\">"
        f"<text>{escape_xml(title)}</text>"
        f"<text>{escape_xml(message)}</text>"
        f"</binding></visual></toast>"
    )


def escape_xml(value: str) -> str:
    return (
        value.replace("&", "&amp;")
        .replace('"', "&quot;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
    )


def apple_script_string(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def main(argv: Sequence[str]) -> int:
    settings = OrchestratorSettings.parse(argv, os.getcwd())
    runner = TaskOrchestrator(settings)
    runner.run()
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
