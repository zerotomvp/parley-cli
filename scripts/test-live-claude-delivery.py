#!/usr/bin/env python3
"""Test the logic of live-claude-delivery.py against a stand-in for Claude Code. Costs nothing.

Needs `dotnet build -c Release`. The stand-in asks the start-up questions, speaks MCP to the
real Parley channel, and writes transcripts in Claude's form. It proves nothing about Claude.
"""

import datetime
import json
import os
import queue
import re
import shlex
import stat
import subprocess
import sys
import tempfile
import threading
import time
import tty
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))


class FakeClaude:
    """Faults: drop-startup loses the first event after each launch, never-reads queues every event
    without a turn, no-channel never starts the Parley channel."""

    def __init__(self, arguments, fault):
        self.fault, self.events, self.typed = fault, queue.Queue(), b""
        self.dropped = False
        self.resumed = "--resume" in arguments
        self.sid = arguments[arguments.index("--resume" if self.resumed else "--session-id") + 1]
        assert arguments[arguments.index("--tools") + 1] == ""
        with open(arguments[arguments.index("--mcp-config") + 1], encoding="utf-8") as file:
            self.server = json.load(file)["mcpServers"]["parley"]
        slug = re.sub(r"[^A-Za-z0-9]", "-", os.getcwd())
        self.directory = os.path.join(os.environ["CLAUDE_CONFIG_DIR"], "projects", slug)
        os.makedirs(self.directory, exist_ok=True)
        self.parent = None
        if self.resumed:
            with open(self.path(), encoding="utf-8") as file:
                self.parent = [json.loads(line) for line in file][-1].get("uuid")

    def path(self):
        return os.path.join(self.directory, f"{self.sid}.jsonl")

    def write(self, kind, chained=True, **fields):
        now = datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
        record = {"type": kind, "timestamp": now, "sessionId": self.sid, **fields}
        if chained:
            record.update(uuid=str(uuid.uuid4()), parentUuid=self.parent)
            self.parent = record["uuid"]
        with open(self.path(), "a", encoding="utf-8") as file:
            file.write(json.dumps(record) + "\n")

    def show(self, text):
        os.write(1, text.replace("\n", "\r\n").encode())

    def key(self):
        while not self.typed:
            self.typed = os.read(0, 1024)
        match = re.match(rb"\x1b\[[AB]|.", self.typed, re.S)
        self.typed = self.typed[match.end():]
        return match.group()

    def questions(self):
        if not self.resumed:
            self.show("\x1b[1mTrust this folder?\x1b[m\n\n \u276f \x1b[4GNo, exit\n\n   Yes, I\x1b[1Ctrust this folder\n")
            trusted = False
            while (key := self.key()) != b"\r":
                if key == b"\x1b[B":
                    trusted = True
                    self.show("\x1b[4GNo, exit\r\x1b[1B\u276f\x1b[4GYes, I trust this folder")
            if not trusted:
                sys.exit("No, exit was selected")
        self.show("WARNING: Loading development channels\n \u276f 1. I am using this for local development\n   2. Exit\n")
        while self.key() != b"\r":
            pass

    def serve(self):
        environment = {**os.environ, **self.server["env"], "CLAUDE_CODE_SESSION_ID": self.sid}
        self.channel = subprocess.Popen([self.server["command"], *self.server["args"]], env=environment, text=True,
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        for frame in ({"method": "initialize", "id": 1, "params": {"protocolVersion": "2025-06-18"}},
                      {"method": "notifications/initialized", "params": {}}):
            self.channel.stdin.write(json.dumps({"jsonrpc": "2.0", **frame}) + "\n")
            self.channel.stdin.flush()
        for line in self.channel.stdout:
            frame = json.loads(line)
            if frame.get("method") != "notifications/claude/channel":
                continue
            if self.fault == "drop-startup" and not self.dropped:
                self.dropped = True
                continue
            content = f"<channel source=\"parley\">\n{frame['params']['content']}\n</channel>"
            self.write("queue-operation", chained=False, operation="enqueue", content=content)
            if self.fault != "never-reads":
                self.events.put(content)

    def reply(self, seconds):
        time.sleep(seconds)
        self.write("assistant", message={"role": "assistant", "model": "fake", "stop_reason": "end_turn",
                                         "content": [{"type": "text", "text": "ok"}]})
        self.write("attachment", attachment={"type": "prompt_snapshot"})

    def turns(self):
        while True:
            content = self.events.get()
            self.write("user", message={"role": "user", "content": content})
            self.reply(8 if "write the numbers" in content else 0.3)

    def submit(self, line):
        if line == "/exit":
            self.channel.stdin.close()
            self.channel.wait()
            sys.exit(0)
        if line == "/clear":
            self.sid, self.parent = str(uuid.uuid4()), None
        elif line.startswith("!"):
            done = subprocess.run(line[1:], shell=True, text=True, capture_output=True, check=False,
                                  env={**os.environ, "CLAUDE_CODE_SESSION_ID": self.sid})
            self.write("user", message={"role": "user", "content":
                                        f"<bash-stdout>{done.stdout}</bash-stdout><bash-stderr>{done.stderr}</bash-stderr>"})
        else:
            self.events.put(line)

    def run(self):
        tty.setraw(0)
        self.questions()
        if self.fault != "no-channel":
            threading.Thread(target=self.serve, daemon=True).start()
        threading.Thread(target=self.turns, daemon=True).start()
        line = b""
        while True:
            key = self.key()
            if key == b"\r":
                self.submit(line.decode())
                line = b""
            else:
                line += key


def check(fault, expected_exit, *expected):
    with tempfile.TemporaryDirectory() as directory:
        fake = os.path.join(directory, "claude")
        with open(fake, "w", encoding="utf-8") as file:
            command = shlex.join([sys.executable, os.path.abspath(__file__), "--fake", fault])
            file.write(f'#!/usr/bin/env bash\nexec {command} "$@"\n')
        os.chmod(fake, os.stat(fake).st_mode | stat.S_IXUSR)
        environment = {**os.environ, "CLAUDE_CONFIG_DIR": os.path.join(directory, "config"),
                       "CLAUDE_CODE_SESSION_ID": "inherited-from-a-parent-session",
                       "PATH": directory + os.pathsep + os.environ["PATH"]}
        done = subprocess.run([sys.executable, os.path.join(HERE, "live-claude-delivery.py")], env=environment,
                              text=True, capture_output=True, check=False)
    output = done.stdout + done.stderr
    missing = [text for text in expected if text not in output]
    passed = done.returncode == expected_exit and not missing
    print(f"{'ok' if passed else 'NOT OK'}: fault {fault}\n{output}", flush=True)
    if missing:
        print(f"missing: {missing}")
    return passed


def main():
    if sys.argv[1:2] == ["--fake"]:
        fault, arguments = sys.argv[2], sys.argv[3:]
        if arguments[:1] == ["agents"]:
            print("[]")
        else:
            FakeClaude(arguments, fault).run()
        return 0
    scenarios = {
        "none": (0, "6 of 6 cases passed"),
        "drop-startup": (1, "FAIL startup", "live #1 NEVER SEEN, parley says Submitted", "PASS idle",
                         "FAIL resume", "PASS clear"),
        "never-reads": (1, "0 of 6 cases passed", "in Claude's transcript but NEVER in a turn, parley says Submitted"),
        "no-channel": (1, "FAIL startup: Claude did not start the Parley channel", "0 of 6 cases passed"),
    }
    chosen = sys.argv[1:] or list(scenarios)
    return 0 if all([check(fault, *scenarios[fault]) for fault in chosen]) else 1


if __name__ == "__main__":
    sys.exit(main())
