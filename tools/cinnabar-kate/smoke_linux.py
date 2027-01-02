#!/usr/bin/env python3
"""Optional real Linux smoke: one actual Crucible daemon, changed/dirty/failed Run."""

import argparse
import json
from pathlib import Path
import queue
import subprocess
import sys
import tempfile
import threading
import time

from kate_launch import read_frame, wire_frame

HERE = Path(__file__).parent


def source(code):
    return f"fn main(i32 argc, char** argv) -> i32 {{ return {code}; }}\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("compiler", help="Path to actual current Linux Crucible")
    args = parser.parse_args()
    if sys.platform != "linux":
        parser.error("Linux is required; no mock compiler substitutes for this smoke")
    compiler = Path(args.compiler).resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="cinnabar-kate-smoke-") as directory:
        root = Path(directory)
        manifest = root / "cinnabar.yaml"
        manifest.write_text('''version: "2026.12"
profiles:
  debug:
    optimization: O0
    debug: true
    proofs: true
targets:
  app:
    type: executable
    entry: main.cb
''')
        doc = root / "main.cb"
        doc.write_text(source(7))
        uri = doc.as_uri()
        with (root / "bridge.log").open("w+") as log:
            command = [sys.executable, "-B", str(HERE / "crucible_lsp.py"),
                       "--compiler", str(compiler)]
            bridge = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                      stderr=log, cwd=root)
            messages = queue.Queue()

            def reader():
                try:
                    while item := read_frame(bridge.stdout):
                        messages.put(item[1])
                finally:
                    messages.put(None)

            threading.Thread(target=reader, daemon=True).start()

            def notify(method, params=None, id_=None):
                message = {"jsonrpc": "2.0", "method": method, "params": params or {}}
                if id_ is not None:
                    message["id"] = id_
                bridge.stdin.write(wire_frame(message))
                bridge.stdin.flush()

            def answer(id_):
                deadline = time.monotonic() + 120
                while time.monotonic() < deadline:
                    message = messages.get(timeout=max(0.1, deadline - time.monotonic()))
                    assert message is not None, "Bridge closed before reply"
                    if message.get("id") == id_ and "method" not in message:
                        assert "error" not in message, message
                        return message["result"]
                    if "id" in message and "method" in message:
                        # Respond to optional server refresh requests as a normal LSP client.
                        bridge.stdin.write(wire_frame({"jsonrpc": "2.0", "id": message["id"], "result": None}))
                        bridge.stdin.flush()
                raise TimeoutError("LSP request did not complete")

            def barrier(id_):
                notify("cinnabar/configurations", id_=id_)
                return answer(id_)

            def run():
                return subprocess.run([sys.executable, "-B", str(HERE / "kate_launch.py"),
                                       "--document", str(doc), "run"],
                                      cwd=root, capture_output=True, text=True, timeout=120)

            try:
                notify("initialize", {"rootUri": root.as_uri(), "capabilities": {}}, 1)
                result = answer(1)
                assert result["capabilities"]["hoverProvider"] is True, result
                notify("initialized")
                notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "cinnabar",
                                                                  "version": 1, "text": source(7)}})
                config = barrier(2)
                assert config["launchCurrentSource"] and config["launchRequiresLease"], config

                first = run()
                assert first.returncode == 7, (first.stdout, first.stderr)
                notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": 2},
                                                  "contentChanges": [{"text": source(9)}]})
                barrier(3)
                dirty = run()
                assert dirty.returncode == 1 and "Save" in dirty.stderr, (dirty.stdout, dirty.stderr)
                doc.write_text(source(9))
                notify("textDocument/didSave", {"textDocument": {"uri": uri}})
                barrier(4)
                fresh = run()
                assert fresh.returncode == 9, (fresh.stdout, fresh.stderr)

                artifact = Path(config["launchArtifact"])
                before = (artifact.read_bytes(), artifact.stat().st_mtime_ns)
                invalid = source("+")
                doc.write_text(invalid)
                notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": 3},
                                                  "contentChanges": [{"text": invalid}]})
                notify("textDocument/didSave", {"textDocument": {"uri": uri}})
                barrier(5)
                failed = run()
                assert failed.returncode == 1 and "CAT1001" in failed.stderr, (failed.stdout, failed.stderr)
                # Explicit negative receipt distinguishes a failed saved-source build
                # from a missing daemon, transport error, or arbitrary exit code.
                notify("cinnabar/launchArtifact", {"currentSource": True}, 6)
                rejected = answer(6)
                assert rejected["success"] is False and rejected["currentSource"] is False, rejected
                assert not rejected["executable"] and not rejected["launchLease"], rejected
                diagnostics = json.loads(rejected["diagnostics"])["diagnostics"]
                assert any(item["code"] == "CAT1001" and
                           Path(item["location"]["path"]).name == doc.name and
                           item["location"]["line"] == 0 for item in diagnostics), diagnostics
                assert (artifact.read_bytes(), artifact.stat().st_mtime_ns) == before
                # The failed launch must not poison the next fresh build or hold a lease.
                doc.write_text(source(11))
                notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": 4},
                                                  "contentChanges": [{"text": source(11)}]})
                notify("textDocument/didSave", {"textDocument": {"uri": uri}})
                barrier(7)
                recovered = run()
                assert recovered.returncode == 11, (recovered.stdout, recovered.stderr)
                print("PASS real Linux daemon: exact initial/current Run, dirty rejection, invalid-source receipt/diagnostics and unchanged image, recovered Run")
                notify("shutdown", id_=8)
                answer(8)
                notify("exit")
                bridge.stdin.close()
                assert bridge.wait(timeout=15) == 0
            except BaseException:
                log.flush()
                log.seek(0)
                print(log.read(), file=sys.stderr)
                raise
            finally:
                if bridge.poll() is None:
                    bridge.terminate()
                    bridge.wait(timeout=15)


if __name__ == "__main__":
    main()