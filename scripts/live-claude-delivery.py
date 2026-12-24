#!/usr/bin/env python3
"""Prove automatic delivery to a real interactive Claude Code session on Haiku.

Run without arguments, outside any agent sandbox, after `dotnet build -c Release`.
It uses the signed-in Claude account and costs a few short Haiku turns.

A message counts as seen only when Claude's own transcript holds it on the path that
leads to a model reply. Parley's delivery state is printed beside it, so a message that
was submitted but never reached the model shows up as a failure.
"""

import datetime
import fcntl
import glob
import json
import os
import pty
import re
import secrets
import select
import shlex
import shutil
import signal
import struct
import subprocess
import sys
import tempfile
import termios
import threading
import time
import uuid

HARD_LIMIT = 420  # seconds for all cases; stopping what was started takes a little longer
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DLL = os.path.join(ROOT, "bin", "Release", "net10.0", "parley-cli.dll")
MAIN, LATE = "live", "late"  # channels: the delivery cases, and the late join
CASES = ("startup", "idle", "busy", "join", "resume", "clear")
SYSTEM_PROMPT = ("This is an automated delivery check. Answer every message with the single word ok, "
                 "unless it asks you to write numbers. Never do anything else.")
# Inherited from an agent session that starts this script, these would misidentify the new one.
# The kept prefixes select how Claude signs in.
DROPPED = re.compile(r"^(CLAUDECODE$|CLAUDE_(PID|EFFORT|TMPDIR)$|CLAUDE_CODE_(?!OAUTH|USE_|API_KEY|SKIP_)"
                     r"|CODEX_|PI_|PARLEY_|MARLEY_)")


class CheckFailed(Exception):
    """The current case cannot pass; the message says why."""


class OutOfTime(Exception):
    """The overall limit was reached, or the script was told to stop."""


def process_table():
    """Returns {pid: (parent pid, start time)} for every process, or nothing without /proc."""
    table = {}
    for path in glob.glob("/proc/[0-9]*/stat"):
        try:
            with open(path, encoding="utf-8", errors="replace") as file:
                fields = file.read().rsplit(")", 1)[1].split()
            table[int(path.split("/")[2])] = (int(fields[1]), fields[19])
        except (OSError, IndexError, ValueError):
            continue
    return table


def descendants(root):
    """Returns {pid: start time} below root. The start time tells a process from a reuse of its PID."""
    table, found = process_table(), {}
    level = {root}
    while level:
        level = {pid for pid, (parent, _) in table.items() if parent in level and pid not in found}
        found.update((pid, table[pid][1]) for pid in level)
    return found


class Claude:
    """One interactive Claude process on its own pseudo-terminal."""

    def __init__(self, arguments, env, cwd, log):
        self.text = ""
        self.exited = False
        self.pid, self.terminal = pty.fork()
        if self.pid == 0:
            try:
                fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", 50, 200, 0, 0))
                os.chdir(cwd)
                os.execve(arguments[0], arguments, env)
            finally:
                os._exit(127)
        self.log = open(log, "wb")
        threading.Thread(target=self._drain, daemon=True).start()

    def _drain(self):
        try:
            while data := os.read(self.terminal, 65536):
                self.log.write(data)
                self.log.flush()
                self.text += data.decode("utf-8", "replace")
        except (OSError, ValueError):
            pass  # The terminal closes with the process.

    def screen(self, start=0):
        """The text printed since start, without control sequences or spaces, which Claude may
        replace with cursor movements."""
        text = re.sub(r"\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b\[[0-?]*[ -/]*[@-~]|\x1b[@-Z\\-_=>]", "", self.text[start:])
        return re.sub(r"\s+", "", text)

    def press(self, keys):
        os.write(self.terminal, keys.encode())

    def enter(self, text):
        """Types text and submits it. The pauses keep Claude from reading it as one paste."""
        if text.startswith("!"):
            self.press("!")
            time.sleep(0.5)
            text = text[1:]
        self.press(text)
        time.sleep(1)
        self.press("\r")

    def running(self):
        if not self.exited:
            try:
                self.exited = os.waitpid(self.pid, os.WNOHANG)[0] == self.pid
            except ChildProcessError:
                self.exited = True
        return not self.exited

    def stop(self, politely):
        """Ends Claude and whatever it started, by PID."""
        children = descendants(self.pid) if self.running() else {}
        steps = [(signal.SIGTERM, 5), (signal.SIGKILL, 5)]
        if politely and self.running():
            self.enter("/exit")
            steps.insert(0, (None, 10))
        for number, seconds in steps:
            if number is not None and self.running():
                os.kill(self.pid, number)
            until = time.monotonic() + seconds
            while self.running() and time.monotonic() < until:
                time.sleep(0.1)
        until = time.monotonic() + 3
        for number in (None, signal.SIGTERM, signal.SIGKILL):
            table = process_table()
            for pid, started in children.items():
                if number is not None and table.get(pid, (0, ""))[1] == started:
                    try:
                        os.kill(pid, number)
                    except ProcessLookupError:
                        pass
            while time.monotonic() < until and any(
                    process_table().get(pid, (0, ""))[1] == started for pid, started in children.items()):
                time.sleep(0.1)
            until = time.monotonic() + 1
        try:
            os.close(self.terminal)
        except OSError:
            pass


class Check:
    def __init__(self):
        self.started = time.monotonic()
        # The delivery socket lives below this directory, and a socket path has a short limit.
        base = tempfile.gettempdir()
        self.root = tempfile.mkdtemp(prefix="parley-live-", dir=base if len(base) <= 40 else "/tmp")
        self.home, self.work = os.path.join(self.root, "home"), os.path.join(self.root, "work")
        os.mkdir(self.home)
        os.mkdir(self.work)
        self.dotnet, self.binary = shutil.which("dotnet"), shutil.which("claude")
        self.sid, self.joined_sid = str(uuid.uuid4()), None
        self.results, self.claude, self.launches, self.last_sent = {}, None, 0, {}
        self.answered = set()
        config = os.path.join(self.root, "parley.json")
        with open(config, "w", encoding="utf-8") as file:
            json.dump({"updates": {"check": False}}, file)
        self.env = {name: value for name, value in os.environ.items() if not DROPPED.match(name)}
        self.env.update(PARLEY_HOME=self.home, PARLEY_CONFIG=config, TERM="xterm-256color")
        self.mcp = os.path.join(self.root, "mcp.json")
        with open(self.mcp, "w", encoding="utf-8") as file:
            json.dump({"mcpServers": {"parley": {
                "command": self.dotnet, "args": [DLL, "integrations", "claude"],
                "env": {"PARLEY_HOME": self.home, "PARLEY_CONFIG": config}}}}, file)

    # Waiting and reporting

    def wait(self, condition, seconds, why):
        until = min(time.monotonic() + seconds, self.started + HARD_LIMIT)
        while not (value := condition()):
            self.answer_questions()
            if self.claude and not self.claude.running():
                raise CheckFailed(f"Claude exited while waiting: {why}")
            if time.monotonic() >= self.started + HARD_LIMIT:
                raise OutOfTime(f"the {HARD_LIMIT} s limit was reached")
            if time.monotonic() >= until:
                raise CheckFailed(why)
            time.sleep(0.2)
        return value

    def report(self, case, passed, detail):
        self.results[case] = passed
        print(f"{'PASS' if passed else 'FAIL'} {case}: {detail}", flush=True)

    # Parley

    def parley(self, *arguments):
        done = subprocess.run([self.dotnet, DLL, *arguments], env=self.env, cwd=self.work, text=True,
                              stdin=subprocess.DEVNULL, capture_output=True, timeout=30, check=False)
        with open(os.path.join(self.root, "parley.log"), "a", encoding="utf-8") as log:
            log.write(f"$ parley {shlex.join(arguments)}\nexit {done.returncode}\n{done.stdout}{done.stderr}\n")
        if done.returncode != 0:
            raise CheckFailed(f"parley {arguments[0]} failed: {' '.join(done.stderr.split())[:300]}")
        return done

    def send(self, channel, role, claimed=True):
        """Sends one message and returns what identifies it."""
        token = secrets.token_hex(8)
        sent = self.parley("send", channel, "--as", "sender", "--sid", "live-sender", "--to", role,
                           "--json", "-m", f"Delivery check {token}. Reply with ok only.")
        seq = json.loads(sent.stdout)["seq"]
        previous = self.last_sent.get(channel)
        if claimed:
            self.last_sent[channel] = seq
        header = f"[Parley #{seq} · {channel} · from sender" + (f" · previous #{previous}]" if previous else "]")
        return {"token": token, "seq": seq, "channel": channel, "role": role, "header": header, "at": time.time()}

    def state(self, message):
        """Parley's own record for the message: what it believes, not what the model saw."""
        path = os.path.join(self.home, "channels", message["channel"])
        with open(f"{path}.jsonl", encoding="utf-8") as file:
            record = json.loads(file.read().splitlines()[message["seq"] - 1])
        try:
            with open(os.path.join(f"{path}.deliveries", f"{record['id']}.{message['role']}"), encoding="utf-8") as file:
                return file.read() or "InProgress"
        except FileNotFoundError:
            return "Pending"

    # Claude

    def launch(self, *session):
        self.launches += 1
        arguments = [self.binary, "--model", "haiku", *session, "--tools", "", "--setting-sources", "project",
                     "--strict-mcp-config", "--mcp-config", self.mcp,
                     "--dangerously-load-development-channels", "server:parley",
                     "--append-system-prompt", SYSTEM_PROMPT]
        self.claude = Claude(arguments, self.env, self.work, os.path.join(self.root, f"terminal-{self.launches}.log"))
        self.answered = set()
        try:
            self.wait(lambda: glob.glob(os.path.join(self.home, ".claude-*")), 60,
                      "Claude did not start the Parley channel; see the terminal log")
        except CheckFailed:
            self.claude.stop(politely=False)
            raise

    def answer_questions(self):
        """Answers the two questions Claude asks before it starts, each once per launch."""
        if not self.claude or not self.claude.running() or len(self.answered) == 2:
            return
        screen = self.claude.screen()
        if "trust" not in self.answered and "Yes,Itrustthisfolder" in screen and "No,exit" in screen:
            self.answered.add("trust")
            time.sleep(0.5)
            self.trust_folder()
        if "channel" not in self.answered and "Iamusingthisforlocaldevelopment" in screen:
            self.answered.add("channel")
            time.sleep(0.5)
            self.claude.press("1\r")

    def trust_folder(self):
        """Selects the trusting answer by its text: its position differs between Claude versions."""
        def selected(start):
            return re.findall(r"❯(?:\d\.)?(Yes,Itrustthisfolder|No,exit)", self.claude.screen(start))
        marks = selected(0)
        if not marks:
            raise CheckFailed("cannot tell which answer to the folder-trust question is selected")
        if marks[-1].startswith("No"):
            screen, start = self.claude.screen(), len(self.claude.text)
            down = screen.rindex("Yes,Itrustthisfolder") > screen.rindex("No,exit")
            self.claude.press("\x1b[B" if down else "\x1b[A")
            self.wait(lambda: any(mark.startswith("Yes") for mark in selected(start)), 5,
                      "the folder-trust question did not take the arrow key")
        self.claude.press("\r")

    def records(self):
        """Returns this check's Claude transcript records. The working directory is new, so its
        transcript directory holds nothing else."""
        config = os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude")
        first = glob.glob(os.path.join(glob.escape(config), "projects", "*", f"{self.sid}.jsonl"))
        found = []
        for path in sorted(glob.glob(os.path.join(glob.escape(os.path.dirname(first[0])), "*.jsonl"))) if first else []:
            with open(path, encoding="utf-8", errors="replace") as file:
                for line in file:
                    try:
                        found.append({**json.loads(line), "file": os.path.basename(path)[:-len(".jsonl")]})
                    except ValueError:
                        continue  # The last line can still be being written.
        return found

    @staticmethod
    def replies(records):
        return [record for record in records if record.get("type") == "assistant"
                and not record.get("isApiErrorMessage") and record["message"].get("model") != "<synthetic>"]

    def context(self):
        """Returns the input records that precede a model reply on its own conversation path."""
        records = self.records()
        by_id = {record["uuid"]: record for record in records if record.get("uuid")}
        reached = set()
        for reply in self.replies(records):
            current = reply.get("parentUuid")
            while current in by_id and current not in reached:
                reached.add(current)
                current = by_id[current].get("parentUuid")
        return [record for record in records
                if record.get("uuid") in reached and record.get("type") in ("user", "attachment")]

    @staticmethod
    def text(record):
        """Every string of a record, unescaped and without colors."""
        def strings(value):
            if isinstance(value, str):
                yield value
            elif isinstance(value, (dict, list)):
                for item in value.values() if isinstance(value, dict) else value:
                    yield from strings(item)
        return re.sub(r"\x1b\[[0-9;]*m", "", "\n".join(strings(record)))

    def find(self, token):
        return next((record for record in self.context() if token in self.text(record)), None)

    def idle(self):
        # Claude adds other attachments, such as a prompt snapshot, after a finished reply.
        turns = [record for record in self.records() if record.get("type") in ("user", "assistant")
                 or (record.get("attachment") or {}).get("type") == "queued_command"]
        return not turns or (turns[-1]["type"] == "assistant"
                             and turns[-1]["message"].get("stop_reason") == "end_turn")

    def wait_idle(self, required=True):
        try:
            for _ in range(2):  # A queued message starts the next turn just after a reply.
                self.wait(self.idle, 30, "Claude did not become idle")
                time.sleep(1.5)
            self.wait(self.idle, 30, "Claude did not become idle")
        except CheckFailed:
            if required:
                raise

    def expect(self, messages, seconds):
        """Waits for the model to see every message; returns the verdict and one line about each."""
        try:
            self.wait(lambda: all(self.find(message["token"]) for message in messages), seconds, "not all seen")
        except CheckFailed:
            pass
        passed, details = True, []
        records = self.records()
        for message in messages:
            seen = self.find(message["token"])
            header = seen is not None and message["header"] in self.text(seen)
            passed = passed and header
            queued = any(message["token"] in self.text(record) for record in records)
            verdict = ("seen by the model" if header else "seen without the expected header" if seen
                       else "in Claude's transcript but NEVER in a turn" if queued else "NEVER SEEN")
            details.append(f"{message['channel']} #{message['seq']} {verdict}, parley says {self.state(message)}")
        if not passed and any(record.get("isApiErrorMessage") for record in records):
            details.append("Claude reported an API error; see its transcript")
        order = [next((i for i, record in enumerate(self.context()) if message["token"] in self.text(record)), -1)
                 for message in messages]
        if passed and order != sorted(order):
            passed = False
            details.append("OUT OF ORDER")
        return passed, "; ".join(details)

    # Cases

    def startup(self):
        self.parley("join", MAIN, "--as", "sender", "--sid", "live-sender", "--wake", "never")
        self.parley("join", MAIN, "--as", "recipient", "--sid", self.sid, "--wake", "claude")
        # The helper submits the first message right after the MCP handshake, the earliest
        # possible moment, and the second as soon as its endpoint exists.
        messages = [self.send(MAIN, "recipient")]
        self.launch("--session-id", self.sid)
        messages.append(self.send(MAIN, "recipient"))
        return self.expect(messages, 45)

    def idle_case(self):
        self.wait_idle()
        return self.expect([self.send(MAIN, "recipient")], 40)

    def busy(self):
        self.wait_idle()
        marker = secrets.token_hex(4)
        self.claude.enter(f"Check {marker}: write the numbers from 1 to 700, separated by spaces.")

        def prompt():
            return next((record for record in self.records() if record.get("type") == "user"
                         and marker in self.text(record.get("message"))), None)
        asked = self.wait(prompt, 15, "Claude did not take the prompt that keeps it busy")
        messages = [self.send(MAIN, "recipient") for _ in range(3)]
        passed, detail = self.expect(messages, 75)
        reply = next((record for record in self.replies(self.records())
                      if record["timestamp"] > asked["timestamp"]), None)
        if reply is None:
            return False, f"Claude never answered the prompt that keeps it busy; {detail}"
        ended = datetime.datetime.fromisoformat(reply["timestamp"].replace("Z", "+00:00")).timestamp()
        during = sum(message["at"] < ended for message in messages)
        if during < 2:
            passed = False
        return passed, f"{during} of 3 sent before the running reply ended{' (too few)' if during < 2 else ''}; {detail}"

    def join(self):
        self.parley("join", LATE, "--as", "sender", "--sid", "live-sender", "--wake", "never")
        earlier = [self.send(LATE, "recipient", claimed=False) for _ in range(2)]
        self.wait_idle()
        # Typed as a shell command, join runs in the session's own environment and its output
        # enters the context without giving the model a tool.
        command = shlex.join([self.dotnet, DLL, "join", LATE, "--as", "recipient"])
        self.claude.enter(f"!{command}")
        self.wait(lambda: any("joined " in self.text(record) and record.get("type") == "user"
                              for record in self.records()), 30, "no output of parley join in Claude's transcript")
        passed, detail = self.expect([self.send(LATE, "recipient")], 40)
        context = [re.sub(r"\s+", " ", self.text(record)) for record in self.context()]
        notice = any("2 earlier messages for recipient are unread" in text and "#1, #2." in text
                     and f"parley recv {LATE} --as recipient --last-seen 0" in text for text in context)
        bodies = any(message["token"] in text for message in earlier for text in context)
        if not notice:
            detail = f"the notice about 2 earlier messages NEVER reached the model; {detail}"
        elif bodies:
            detail = f"an earlier body arrived although only the notice should; {detail}"
        else:
            detail = f"the model saw the notice about 2 earlier messages; {detail}"
        return passed and notice and not bodies, detail

    def resume(self):
        self.wait_idle(required=False)
        self.claude.stop(politely=True)
        self.claude = None
        messages = [self.send(MAIN, "recipient") for _ in range(2)]
        states = [self.state(message) for message in messages]
        self.launch("--resume", self.sid)
        passed, detail = self.expect(messages, 60)
        if states != ["Pending", "Pending"]:
            return False, f"expected both messages pending while Claude was stopped, not {states}; {detail}"
        return passed, detail

    def clear(self):
        self.wait_idle(required=False)
        self.claude.enter("/clear")
        time.sleep(5)
        message = self.send(MAIN, "recipient")
        passed, detail = self.expect([message], 40)
        seen = self.find(message["token"])
        if seen and seen["file"] == self.sid:
            return False, f"/clear did not start a new conversation; {detail}"
        return passed, detail

    def run(self):
        steps = dict(zip(CASES, (self.startup, self.idle_case, self.busy, self.join, self.resume, self.clear)))
        for case, step in steps.items():
            try:
                if case != "startup" and not (self.claude and self.claude.running()):
                    raise CheckFailed("not run: Claude is not running")
                self.report(case, *step())
            except (CheckFailed, subprocess.TimeoutExpired, OSError) as problem:
                self.report(case, False, str(problem))

    def finish(self):
        """Stops what was started and keeps Claude's transcripts with the other logs."""
        if self.claude:
            self.claude.stop(politely=False)
        records = {record["file"] for record in self.records()}
        config = os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude")
        for name in records:
            for path in glob.glob(os.path.join(glob.escape(config), "projects", "*", f"{name}.jsonl")):
                shutil.copy(path, os.path.join(self.root, f"claude-{name}.jsonl"))


def main():
    if len(sys.argv) > 1:
        print(__doc__.strip())
        return 0 if sys.argv[1] in ("-h", "--help") else 64
    for name in ("dotnet", "claude"):
        if not shutil.which(name):
            print(f"{name} is not on PATH", file=sys.stderr)
            return 64
    if not os.path.exists(DLL):
        print(f"{DLL} is missing. Run: dotnet build -c Release", file=sys.stderr)
        return 64

    def interrupt(number, _):
        for each in (signal.SIGALRM, signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
            signal.signal(each, signal.SIG_IGN)  # Stopping what was started must finish.
        raise OutOfTime(f"stopped by {signal.Signals(number).name}")
    for number in (signal.SIGALRM, signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(number, interrupt)
    signal.alarm(HARD_LIMIT + 15)  # Backstop for a step that blocks past its own limit.

    check = Check()
    print(f"Logs: {check.root}", flush=True)
    try:
        check.run()
    except OutOfTime as reason:
        print(f"Stopped early: {reason}", flush=True)
    finally:
        signal.alarm(0)
        check.finish()
        for case in CASES:
            if case not in check.results:
                check.report(case, False, "not finished")
        passed = sum(check.results.values())
        print(f"{passed} of {len(CASES)} cases passed in {time.monotonic() - check.started:.0f} s. Logs: {check.root}")
    return 0 if passed == len(CASES) else 1


if __name__ == "__main__":
    sys.exit(main())
