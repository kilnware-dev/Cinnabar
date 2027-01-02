"""Exercise the actual bridge through Qt-style Windows redirected stdin.

Qt QProcess uses an overlapped named-pipe *client* handle for the child.
Ordinary Python anonymous-pipe smoke tests did not expose the stall after
initialize. This reproduces the relevant documented QProcess pipe flags and
its separate header/separator/body writes, then requires actual compiler
semantic tokens, hover, live diagnostics, workspace readiness and shutdown.
Only a temporary interface project is used; no program is emitted or run.
"""
import argparse
import ctypes
from ctypes import wintypes
import json
import msvcrt
import os
from pathlib import Path
import queue
import subprocess
import tempfile
import threading
import time
import uuid

from smoke_windows import frame, read


class SecurityAttributes(ctypes.Structure):
    _fields_ = [("length", wintypes.DWORD), ("descriptor", ctypes.c_void_p),
                ("inherit", wintypes.BOOL)]


class Overlapped(ctypes.Structure):
    _fields_ = [("internal", ctypes.c_size_t), ("internal_high", ctypes.c_size_t),
                ("offset", wintypes.DWORD), ("offset_high", wintypes.DWORD),
                ("event", wintypes.HANDLE)]


class QtInput:
    def __init__(self):
        k = self.k = ctypes.WinDLL("kernel32", use_last_error=True)
        k.CreateNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                      wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                                      wintypes.DWORD, ctypes.POINTER(SecurityAttributes)]
        k.CreateNamedPipeW.restype = wintypes.HANDLE
        k.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                  ctypes.POINTER(SecurityAttributes), wintypes.DWORD,
                                  wintypes.DWORD, wintypes.HANDLE]
        k.CreateFileW.restype = wintypes.HANDLE
        k.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        k.CreateEventW.restype = wintypes.HANDLE
        k.ConnectNamedPipe.argtypes = [wintypes.HANDLE, ctypes.POINTER(Overlapped)]
        k.ConnectNamedPipe.restype = wintypes.BOOL
        k.WriteFile.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
                                ctypes.POINTER(wintypes.DWORD), ctypes.POINTER(Overlapped)]
        k.WriteFile.restype = wintypes.BOOL
        k.GetOverlappedResult.argtypes = [wintypes.HANDLE, ctypes.POINTER(Overlapped),
                                          ctypes.POINTER(wintypes.DWORD), wintypes.BOOL]
        k.GetOverlappedResult.restype = wintypes.BOOL
        k.CloseHandle.argtypes = [wintypes.HANDLE]
        k.CloseHandle.restype = wintypes.BOOL
        k.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        k.WaitForSingleObject.restype = wintypes.DWORD
        k.CancelIoEx.argtypes = [wintypes.HANDLE, ctypes.POINTER(Overlapped)]
        k.CancelIoEx.restype = wintypes.BOOL

        name = r"\\.\pipe\Cinnabar.Kate.QtInput." + uuid.uuid4().hex
        invalid = ctypes.c_void_p(-1).value
        # The same QProcess flags: outbound server, byte mode, overlapped,
        # reject remote clients, and an inheritable overlapped read endpoint.
        self.server = k.CreateNamedPipeW(name, 0x40000002, 0x8, 1, 1024*1024, 0, 0, None)
        if self.server == invalid:
            raise ctypes.WinError(ctypes.get_last_error())
        self.child_fd = None
        try:
            attributes = SecurityAttributes(ctypes.sizeof(SecurityAttributes), None, True)
            child = k.CreateFileW(name, 0x80000100, 0, ctypes.byref(attributes), 3, 0x40000000, None)
            if child == invalid:
                raise ctypes.WinError(ctypes.get_last_error())
            try:
                self.child_fd = msvcrt.open_osfhandle(child, os.O_RDONLY | os.O_BINARY)
            except BaseException:
                k.CloseHandle(child)
                raise
            self.operation(lambda ov, count: k.ConnectNamedPipe(self.server, ctypes.byref(ov)),
                           already_connected=True)
        except BaseException:
            self.close()
            raise

    def operation(self, action, already_connected=False):
        event = self.k.CreateEventW(None, True, False, None)
        if not event:
            raise ctypes.WinError(ctypes.get_last_error())
        ov = Overlapped(event=event)
        count = wintypes.DWORD()
        try:
            ok = action(ov, count)
            if not ok:
                error = ctypes.get_last_error()
                if already_connected and error == 535:
                    return 0
                if error != 997:
                    raise ctypes.WinError(error)
                if self.k.WaitForSingleObject(event, 10000) != 0:
                    self.k.CancelIoEx(self.server, ctypes.byref(ov))
                    self.k.GetOverlappedResult(self.server, ctypes.byref(ov), ctypes.byref(count), True)
                    raise TimeoutError("Qt-style test input pipe operation timed out")
                if not self.k.GetOverlappedResult(self.server, ctypes.byref(ov), ctypes.byref(count), False):
                    raise ctypes.WinError(ctypes.get_last_error())
            return count.value
        finally:
            self.k.CloseHandle(event)

    def launch(self, argv, **kwargs):
        try:
            return subprocess.Popen(argv, stdin=self.child_fd, **kwargs)
        finally:
            os.close(self.child_fd)
            self.child_fd = None

    def write(self, data):
        head, body = data.split(b"\r\n\r\n", 1)
        for part in (head+b"\r\n", b"\r\n", body):
            offset = 0
            while offset < len(part):
                buffer = ctypes.create_string_buffer(part[offset:])
                n = self.operation(lambda ov, count: self.k.WriteFile(
                    self.server, buffer, len(part)-offset, ctypes.byref(count), ctypes.byref(ov)))
                if not n:
                    raise IOError("Qt-style test pipe accepted no bytes")
                offset += n

    def close(self):
        if self.child_fd is not None:
            os.close(self.child_fd)
            self.child_fd = None
        if self.server:
            self.k.CloseHandle(self.server)
            self.server = None


SOURCE = """class observed_pair {
  public:
    fn observed_pair(u08 tag, i32 value) : this.tag = tag, this.value = value {}
    fn get(this) -> i32 { return this.value; }
    u08 tag;
    i32 value;
};
export fn inspect(i32 value) -> i32 {
    observed_pair pair(3, value);
    return pair.get();
}
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bridge", type=Path)
    parser.add_argument("compiler", type=Path)
    args = parser.parse_args()
    bridge = args.bridge.resolve(strict=True)
    compiler = args.compiler.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="cinnabar-kate-qt-pipe-") as name:
        root = Path(name)
        doc = root / "main.cb"
        doc.write_bytes(SOURCE.encode("utf-8"))
        (root / "cinnabar.yaml").write_text("""version: "2026.12"
profiles:
  debug:
    optimization: O0
    proofs: true
targets:
  sample:
    type: interface
    entry: main.cb
""")
        pipe = QtInput()
        messages = queue.Queue()
        with (root/"bridge.log").open("w+", encoding="utf-8") as log:
            process = pipe.launch([str(bridge), "--compiler", str(compiler)],
                                  stdout=subprocess.PIPE, stderr=log, cwd=root,
                                  creationflags=subprocess.CREATE_NO_WINDOW)

            def reader():
                try:
                    while (message := read(process.stdout)) is not None:
                        messages.put(message)
                except Exception as error:
                    messages.put(error)
                finally:
                    messages.put(None)

            threading.Thread(target=reader, daemon=True).start()
            events = []

            def send(method, params=None, id_=None):
                msg = {"jsonrpc": "2.0", "method": method, "params": params or {}}
                if id_ is not None:
                    msg["id"] = id_
                pipe.write(frame(msg))

            def await_message(predicate):
                deadline = time.monotonic()+15
                while time.monotonic()<deadline:
                    msg = messages.get(timeout=max(.1,deadline-time.monotonic()))
                    assert isinstance(msg, dict), msg
                    events.append(msg)
                    if "id" in msg and "method" in msg:
                        pipe.write(frame({"jsonrpc":"2.0","id":msg["id"],"result":None}))
                    if predicate(msg):
                        return msg
                raise TimeoutError("Qt-style LSP response timeout")

            def answer(id_):
                msg = await_message(lambda m:m.get("id")==id_ and "method" not in m)
                assert "error" not in msg,msg
                return msg["result"]

            def tokens(data, legend):
                result = []
                line=col=0
                lines=SOURCE.splitlines()
                assert len(data)%5==0
                for i in range(0,len(data),5):
                    dl,dc,length,kind,_=data[i:i+5]
                    line+=dl
                    col=dc if dl else col+dc
                    result.append((lines[line][col:col+length],legend[kind]))
                return result

            try:
                caps={"textDocument":{"semanticTokens":{"requests":{"range":True,"full":{"delta":True}},
                         "tokenTypes":["class","type","function","method","parameter","variable","property"],
                         "tokenModifiers":["declaration"],"formats":["relative"]}}}
                send("initialize",{"rootUri":root.as_uri(),"capabilities":caps},1)
                legend=answer(1)["capabilities"]["semanticTokensProvider"]["legend"]["tokenTypes"]
                send("initialized")
                send("textDocument/didOpen",{"textDocument":{"uri":doc.as_uri(),"languageId":"cinnabar","version":2,"text":SOURCE}})
                semantic={"textDocument":{"uri":doc.as_uri()},"range":{"start":{"line":0,"character":0},"end":{"line":11,"character":0}}}
                send("textDocument/semanticTokens/range",semantic,2)
                send("textDocument/semanticTokens/range",semantic,3)
                for id_ in (2,3):
                    decoded=tokens(answer(id_)["data"],legend)
                    assert ("observed_pair","class") in decoded and ("get","method") in decoded and ("inspect","function") in decoded,decoded
                send("textDocument/hover",{"textDocument":{"uri":doc.as_uri()},"position":{"line":8,"character":8}},4)
                assert "class observed_pair" in answer(4)["contents"]["value"]
                status=subprocess.run([str(bridge),"--workspace-status",str(doc)],cwd=root,
                                      capture_output=True,text=True,timeout=10,creationflags=subprocess.CREATE_NO_WINDOW)
                assert status.returncode==0,status.stderr
                assert json.loads(status.stdout)["target"]=="sample"
                send("textDocument/didChange",{"textDocument":{"uri":doc.as_uri(),"version":3},"contentChanges":[{"text":SOURCE+"?"}]})
                await_message(lambda m:m.get("method")=="textDocument/publishDiagnostics" and m["params"].get("version")==3 and
                    any(d.get("code")=="CAT1001" for d in m["params"].get("diagnostics",[])))
                send("textDocument/didChange",{"textDocument":{"uri":doc.as_uri(),"version":4},"contentChanges":[{"text":SOURCE}]})
                await_message(lambda m:m.get("method")=="textDocument/publishDiagnostics" and m["params"].get("version")==4 and not m["params"].get("diagnostics"))
                send("shutdown",{},5)
                answer(5)
                send("exit")
                pipe.close()
                assert process.wait(timeout=15)==0
                assert not list(root.rglob("*.exe"))
                print("PASS Qt-style overlapped editor input: actual class/method/function tokens, hover, readiness, unsaved diagnostic and recovery")
            except Exception:
                log.seek(0)
                print("Bridge log:",log.read(),flush=True)
                print("Recent response types:",[(m.get("id"),m.get("method")) for m in events[-10:]],flush=True)
                raise
            finally:
                pipe.close()
                if process.poll() is None:
                    try:
                        process.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        process.terminate()
                        process.wait(timeout=5)


if __name__=="__main__":
    main()
