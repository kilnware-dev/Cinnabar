"""Actual native Windows Kate DAP end-to-end smoke.

Requires a real installed LLVM lldb-dap plus its compatible private CPython
runtime. This intentionally debugs only a temporary benign app in a visible
console. No user project or Kate GUI is opened.
"""
import argparse
import json
import pathlib
import queue
import subprocess
import tempfile
import threading
import time

from smoke_windows import frame, read
from smoke_windows_run import Workspace


SOURCE = """class observed_pair {
  public:
    fn observed_pair(u08 tag, i32 value) : this.tag = tag, this.value = value {}
    fn get(this) -> i32 { return this.value; }
    u08 tag;
    i32 value;
};
fn main(i32 argc, char** argv) -> i32 {
    observed_pair observed(3, 42);
    observed_pair& reference = observed;
    i32 scalar = observed.get();
    discard reference.get();
    return scalar - 42;
}
"""


class Dap:
    def __init__(self, root, bridge, adapter, runtime):
        self.log = (root / "dap.log").open("w+", encoding="utf-8")
        self.p = subprocess.Popen([str(bridge), "--dap", str(adapter), str(runtime)],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=self.log, cwd=root,
                                  creationflags=subprocess.CREATE_NO_WINDOW)
        self.messages = queue.Queue()
        self.pending = []
        self.seq = 0

        def pump():
            try:
                while (message := read(self.p.stdout)) is not None:
                    self.messages.put(message)
            except Exception as error:
                self.messages.put(error)
            finally:
                self.messages.put(None)

        threading.Thread(target=pump, daemon=True).start()

    def send(self, command, arguments=None):
        self.seq += 1
        self.p.stdin.write(frame(dict(type="request", seq=self.seq, command=command,
                                      arguments=arguments or {})))
        self.p.stdin.flush()
        return self.seq

    def wait(self, predicate):
        deadline = time.monotonic() + 40
        while True:
            for i, message in enumerate(self.pending):
                if predicate(message):
                    return self.pending.pop(i)
            message = self.messages.get(timeout=max(.1, deadline-time.monotonic()))
            assert isinstance(message, dict), ("adapter ended", message, self.p.poll())
            assert message.get("type") != "request", ("unexpected reverse request", message)
            self.pending.append(message)

    def answer(self, sequence, rejected=None):
        response = self.wait(lambda m: m.get("type") == "response" and m.get("request_seq") == sequence)
        if rejected is not None:
            assert not response["success"] and rejected.lower() in response.get("message", "").lower(), response
            return response
        assert response["success"], response
        return response.get("body", {})

    def request(self, command, arguments=None, rejected=None):
        return self.answer(self.send(command, arguments), rejected)

    def event(self, name):
        return self.wait(lambda m: m.get("event") == name).get("body", {})

    def initialize(self):
        capabilities = self.request("initialize", {
            "adapterID": "lldb", "linesStartAt1": True, "columnsStartAt1": True,
            "pathFormat": "path", "supportsVariableType": True,
            "supportsRunInTerminalRequest": False,
        })
        assert capabilities["supportsConfigurationDoneRequest"]
        assert not capabilities["supportsRestartRequest"]

    def close(self):
        try:
            if self.p.poll() is None:
                self.request("disconnect", {"terminateDebuggee": True})
                self.p.stdin.close()
                assert self.p.wait(timeout=15) == 0
        finally:
            if self.p.poll() is None:
                self.p.stdin.close()
                self.p.wait(timeout=15)
            self.log.seek(0)
            output = self.log.read()
            self.log.close()
        return output


def configure(w, selection, sequence):
    # The same control route used by the interactive Workspace dialog.
    status = subprocess.run([str(w.bridge), "--workspace-status", str(w.doc)],
                            cwd=w.root, capture_output=True, text=True, timeout=30,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    assert status.returncode == 0, status.stderr
    current = json.loads(status.stdout)
    assert {"target","profile","platform","targets","profiles","platforms"} <= current.keys()
    requested = [selection.get(k, current[k]) for k in ("target","profile","platform")]
    changed = subprocess.run([str(w.bridge), "--workspace-select", str(w.doc), *requested],
                             cwd=w.root, capture_output=True, text=True, timeout=30,
                             creationflags=subprocess.CREATE_NO_WINDOW)
    assert changed.returncode == 0, changed.stderr
    acknowledged = json.loads(changed.stdout)
    observed = w.barrier(sequence)
    assert all(acknowledged[k] == observed[k] == v for k,v in zip(("target","profile","platform"),requested))
    return observed


def rejection(w, bridge, adapter, runtime, expected):
    d = Dap(w.root, bridge, adapter, runtime)
    try:
        d.initialize()
        d.request("launch", {"program": str(w.doc)}, rejected=expected)
    finally:
        output = d.close()
        assert "native debugger console PID" not in output, output
    print("Rejected before native console:", expected, flush=True)


def debug(w, bridge, adapter, runtime):
    d = Dap(w.root, bridge, adapter, runtime)
    try:
        d.initialize()
        d.request("attach", {}, rejected="fresh lease")
        launch = d.send("launch", {"program": str(w.root / "cinnabar.yaml"), "args": []})
        d.event("initialized")
        breakpoints = d.request("setBreakpoints", {
            "source": {"path": str(w.doc)}, "breakpoints": [{"line": 12}],
        })["breakpoints"]
        if not any(b.get("verified") and b["line"] == 12 for b in breakpoints):
            print("DAP pending:",d.pending,flush=True)
            print("DAP launch response:",d.answer(launch),flush=True)
            raise AssertionError(breakpoints)
        d.request("configurationDone")
        d.answer(launch)
        stopped = d.event("stopped")
        assert stopped["reason"] == "breakpoint"
        thread = stopped["threadId"]
        stack = d.request("stackTrace", {"threadId": thread})["stackFrames"]
        assert stack[0]["line"] == 12 and pathlib.Path(stack[0]["source"]["path"]) == w.doc, stack
        scopes = d.request("scopes", {"frameId": stack[0]["id"]})["scopes"]
        local_scope = next(s for s in scopes if s["name"].lower() == "locals")
        locals_ = d.request("variables", {"variablesReference": local_scope["variablesReference"]})["variables"]
        values = {v["name"]: v for v in locals_}
        assert values["scalar"]["value"] == "42", locals_
        assert values["observed"]["type"] == "observed_pair", locals_
        assert "observed_pair" in values["reference"]["type"] and "&" in values["reference"]["type"], locals_
        members = d.request("variables", {"variablesReference": values["observed"]["variablesReference"]})["variables"]
        assert {v["name"] for v in members} == {"tag", "value"}, members
        assert next(v for v in members if v["name"] == "value")["value"] == "42", members
        d.request("restart", {}, rejected="fresh lease")
        d.request("next", {"threadId": thread})
        assert d.event("stopped")["reason"] == "step"
        d.request("continue", {"threadId": thread})
        assert d.event("exited")["exitCode"] == 0
    finally:
        output = d.close()
    assert "native debugger console PID" in output, output
    print("PASS actual source breakpoint/step/locals/class/reference and visible Windows console", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("bridge", "compiler", "adapter", "runtime"):
        parser.add_argument(name, type=pathlib.Path)
    args = parser.parse_args()
    bridge, compiler, adapter, runtime = (getattr(args, name).resolve(strict=True)
                                         for name in ("bridge", "compiler", "adapter", "runtime"))
    with tempfile.TemporaryDirectory(prefix="cinnabar-kate-dap-", ignore_cleanup_errors=True) as name:
        w = Workspace(pathlib.Path(name), bridge, compiler, "executable")
        try:
            manifest = w.root / "cinnabar.yaml"
            manifest.write_text("""version: "2026.12"
profiles:
  debug:
    optimization: O0
    debug: true
    proofs: true
  release:
    optimization: O0
    proofs: true
targets:
  other:
    type: interface
    entry: other.cb
  sample:
    type: executable
    entry: main.cb
""")
            (w.root/"other.cb").write_text("export fn other(i32 value) -> i32 { return value; }\n")
            w.source = SOURCE
            w.doc.write_bytes(SOURCE.encode())
            w.initialize()
            config = configure(w, {"target": "other", "profile": "release"}, 3)
            assert config["target"] == "other" and config["profile"] == "release"
            rejection(w, bridge, adapter, runtime, "runnable")
            config = configure(w, {"target": "sample", "profile": "debug"}, 4)
            assert config["target"] == "sample" and config["profile"] == "debug"
            exe = pathlib.Path(config["launchArtifact"])
            debug(w, bridge, adapter, runtime)
            assert exe.is_file() and exe.with_suffix(".pdb").is_file()
            # An independently requested current-source lease proves the
            # just-exited DAP session released rather than blocking publication.
            request = {key: config[key] for key in ("target", "profile", "platform")}
            request["currentSource"] = True
            w.notify("cinnabar/launchArtifact", request, 5)
            receipt = w.answer(5)
            assert receipt["success"] and pathlib.Path(receipt["executable"]) == exe, receipt
            w.notify("cinnabar/releaseLaunch", {"lease": receipt["launchLease"]}, 6)
            assert w.answer(6)["released"]
            original = exe.read_bytes(), exe.stat().st_mtime_ns
            w.change(SOURCE.replace("scalar - 42", "scalar - 41"), False, 7)
            rejection(w, bridge, adapter, runtime, "save")
            assert (exe.read_bytes(), exe.stat().st_mtime_ns) == original
            w.change(SOURCE.replace("scalar - 42", "+"), True, 8, crlf=True)
            rejection(w, bridge, adapter, runtime, "CAT1001")
            assert (exe.read_bytes(), exe.stat().st_mtime_ns) == original
            w.change(SOURCE, True, 9, crlf=True)
            debug(w, bridge, adapter, runtime)
            print("PASS target/profile selection, lease release, dirty/invalid no stale image, corrected CRLF recovery", flush=True)
        finally:
            w.close()


if __name__ == "__main__":
    main()
