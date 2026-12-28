#!/usr/bin/env python3
"""Reproducible MCP session over stdio, with assertions: initialize, tools/list and one harmless read-only call (waymark_guide).

It starts a throwaway Waymark with an empty data folder in a temp directory and its admin UI on another port
(47190 by default), so it does not touch your real install, data or workspaces. Python 3 standard library only.

  python3 scripts/verify/stdio-demo.py                       # uses the installed Waymark.Host
  python3 scripts/verify/stdio-demo.py path/to/Waymark.Host  # or a build of your own

Every assertion prints PASS or FAIL; the exit code is 0 only when all passed. Writes tools-list.json, guide-call.json and the
transcript into the temp folder and prints where.
"""
import json
import os
import platform
import queue
import subprocess
import sys
import tempfile
import threading

PROTOCOL = "2025-06-18"
TIMEOUT_SECONDS = 90

# The 35 tools Waymark serves, as its README lists them. A missing or an extra tool fails the run.
EXPECTED_TOOLS = {
    "waymark_guide",
    "code_skeleton", "code_search", "code_outline", "code_method", "code_read", "code_grep", "code_callers", "code_types",
    "code_folder_files", "code_changes_since",
    "memory_recall", "memory_save",
    "pkg_search", "pkg_find", "pkg_outline", "pkg_expand",
    "file_write", "file_edit_lines", "file_replace", "file_move", "file_delete", "folder_create", "folder_move", "folder_delete",
    "cmd_project", "cmd_git", "cmd_proc", "cmd_shell", "cmd_terminal", "cmd_wait", "cmd_output", "cmd_list", "cmd_stop",
    "agents",
}

# Tools that only read must say so; the ones that change files or run commands must not.
READ_ONLY = {
    "waymark_guide", "code_skeleton", "code_search", "code_outline", "code_method", "code_read", "code_grep", "code_callers",
    "code_types", "code_folder_files", "code_changes_since", "memory_recall", "pkg_search", "pkg_find", "pkg_outline", "pkg_expand",
    "cmd_wait", "cmd_output", "cmd_list",
}

results = {"pass": 0, "fail": 0}


def check(name: str, ok: bool, detail: str = "") -> None:
    results["pass" if ok else "fail"] += 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}{('  (' + detail + ')') if detail else ''}")


def default_exe() -> str:
    if platform.system() == "Windows":
        return os.path.join(os.environ["LOCALAPPDATA"], "Waymark", "app", "Waymark.Host.exe")
    return os.path.expanduser("~/Library/Application Support/Waymark/app/Waymark.Host")


def main() -> int:
    exe = sys.argv[1] if len(sys.argv) > 1 else default_exe()
    if not os.path.isfile(exe):
        print(f"Waymark.Host not found at {exe}", file=sys.stderr)
        return 2

    data = tempfile.mkdtemp(prefix="waymark-stdio-demo-")
    env = dict(os.environ)
    env["Waymark__DataDirectory"] = data
    env["Waymark__AdminPort"] = os.environ.get("DEMO_ADMIN_PORT", "47190")
    transcript_path = os.path.join(data, "transcript.jsonl")

    with open(os.path.join(data, "stderr.log"), "w") as err, open(transcript_path, "w") as transcript:
        proc = subprocess.Popen([exe, "--stdio"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=err,
                                env=env, text=True, encoding="utf-8", bufsize=1)
        lines: "queue.Queue[str | None]" = queue.Queue()

        def pump() -> None:
            for line in proc.stdout:  # type: ignore[union-attr]
                lines.put(line)
            lines.put(None)

        threading.Thread(target=pump, daemon=True).start()

        def send(message: dict) -> None:
            text = json.dumps(message)
            transcript.write("> " + text + "\n")
            proc.stdin.write(text + "\n")  # type: ignore[union-attr]
            proc.stdin.flush()  # type: ignore[union-attr]

        def receive(request_id: int) -> dict:
            while True:
                try:
                    line = lines.get(timeout=TIMEOUT_SECONDS)
                except queue.Empty:
                    raise TimeoutError(f"no answer to request {request_id} within {TIMEOUT_SECONDS}s; see {data}/stderr.log")
                if line is None:
                    raise RuntimeError(f"Waymark exited (code {proc.poll()}); see {data}/stderr.log")
                transcript.write("< " + line)
                try:
                    message = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if message.get("id") == request_id:
                    if "error" in message:
                        raise RuntimeError(f"request {request_id} failed: {message['error']}")
                    return message["result"]

        try:
            send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
                "protocolVersion": PROTOCOL, "capabilities": {}, "clientInfo": {"name": "stdio-demo", "version": "1"}}})
            init = receive(1)
            send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            server = init.get("serverInfo", {})
            print(f"initialize: {server.get('title') or server.get('name')} {server.get('version')}, protocol {init.get('protocolVersion')}")
            check("initialize returns the server's name and version", bool(server.get("name")) and bool(server.get("version")))
            check("initialize agrees on a protocol version", bool(init.get("protocolVersion")), str(init.get("protocolVersion")))

            send({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
            tools = receive(2)["tools"]
            with open(os.path.join(data, "tools-list.json"), "w") as f:
                json.dump(tools, f, indent=2)
            names = {tool["name"] for tool in tools}
            print(f"\ntools/list: {len(tools)} tools")
            print(f"  {'name':<20} {'readOnly':<9} {'destructive':<12} idempotent")
            for tool in sorted(tools, key=lambda t: t["name"]):
                a = tool.get("annotations") or {}
                print(f"  {tool['name']:<20} {str(a.get('readOnlyHint', '-')):<9} {str(a.get('destructiveHint', '-')):<12} {a.get('idempotentHint', '-')}")
            print()
            check("tools/list returns exactly 35 tools", len(tools) == 35, f"got {len(tools)}")
            missing, extra = sorted(EXPECTED_TOOLS - names), sorted(names - EXPECTED_TOOLS)
            check("tools/list returns exactly the documented tools", not missing and not extra,
                  f"missing {missing}, extra {extra}" if missing or extra else "")
            wrong = sorted(t["name"] for t in tools if bool((t.get("annotations") or {}).get("readOnlyHint")) != (t["name"] in READ_ONLY))
            check("readOnlyHint is set on the reading tools only", not wrong, ", ".join(wrong))

            send({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "waymark_guide", "arguments": {}}})
            call = receive(3)
            with open(os.path.join(data, "guide-call.json"), "w") as f:
                json.dump(call, f, indent=2)
            text = "\n".join(c.get("text", "") for c in call.get("content", []) if c.get("type") == "text")
            print(f"\ntools/call waymark_guide (read-only): isError={call.get('isError', False)}, {len(text)} characters. First lines:")
            for line in text.splitlines()[:6]:
                print("  | " + line)
            print()
            check("waymark_guide answers without an error", call.get("isError") is not True)
            check("waymark_guide returns the overview", text.startswith("[Waymark guide: overview]"), text[:40].replace("\n", " "))
        except Exception as ex:  # a broken session is a failure, reported like the others
            check("the MCP session completed", False, str(ex))
        finally:
            try:
                proc.stdin.close()  # type: ignore[union-attr]
                proc.wait(timeout=15)
            except Exception:
                proc.kill()

    print(f"\nResult: {results['pass']} passed, {results['fail']} failed")
    print(f"Saved: {data}/tools-list.json, guide-call.json, transcript.jsonl, stderr.log")
    return 0 if results["fail"] == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
