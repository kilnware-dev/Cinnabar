#!/usr/bin/env python3
"""Kate stdio adapter for Crucible's existing private Linux workspace LSP socket."""

import argparse
import os
from pathlib import Path
import signal
import socket
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import unquote, urlsplit

from kate_launch import LspMux, WorkspaceControl, read_frame

STARTUP_SECONDS = 30
CLOSE_SECONDS = 5


def read_initialize(stream):
    """Read exactly the first LSP message, retaining its original wire bytes."""
    item = read_frame(stream)
    if item is None:
        raise ValueError("Missing LSP initialize")
    data, message = item
    if message.get("method") != "initialize":
        raise ValueError("Expected LSP initialize as the first message")
    params = message.get("params")
    if not isinstance(params, dict):
        raise ValueError("Missing initialize parameters")
    return data, params

def uri_path(uri):
    if not isinstance(uri, str):
        raise ValueError("Expected a local file URI")
    parsed = urlsplit(uri)
    if (parsed.scheme != "file" or parsed.netloc not in ("", "localhost")
            or parsed.query or parsed.fragment):
        raise ValueError("Kate must open a local Cinnabar workspace")
    return Path(unquote(parsed.path))


def manifest_path(params):
    folders = params.get("workspaceFolders") or []
    if len(folders) > 1:
        raise ValueError("Use one Crucible workspace per Kate language-server instance")
    if params.get("rootUri"):
        root = uri_path(params["rootUri"])
    elif params.get("rootPath"):
        root = Path(params["rootPath"])
    elif len(folders) == 1:
        root = uri_path(folders[0]["uri"])
    else:
        raise ValueError("Kate must identify the workspace containing cinnabar.yaml")
    if not root.is_absolute():
        raise ValueError("Expected an absolute workspace root")
    manifest = root.resolve() / "cinnabar.yaml"
    if not manifest.is_file():
        raise ValueError(f"No cinnabar.yaml at Kate workspace root: {root}")
    return manifest


def connect_child(process):
    runtime = Path(tempfile.gettempdir()) / f"crucible-{os.geteuid()}"
    endpoint = runtime / f"lsp-{process.pid}.sock"
    deadline = time.monotonic() + STARTUP_SECONDS
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Crucible exited before exposing LSP (code {process.returncode})")
        try:
            directory = runtime.lstat()
            if (not stat.S_ISDIR(directory.st_mode) or directory.st_uid != os.geteuid()
                    or directory.st_mode & 0o077):
                raise RuntimeError("Crucible runtime directory is not private")
            info = endpoint.lstat()
            if not stat.S_ISSOCK(info.st_mode) or info.st_uid != os.geteuid():
                raise RuntimeError("Unexpected Crucible LSP endpoint")
        except FileNotFoundError:
            time.sleep(0.05)
            continue
        connection = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        connection.settimeout(0.5)
        try:
            connection.connect(str(endpoint))
        except (FileNotFoundError, ConnectionRefusedError, TimeoutError):
            connection.close()
            time.sleep(0.05)
            continue
        except BaseException:
            connection.close()
            raise
        # The exact child, not another same-user daemon or an old PID's socket.
        try:
            pid, uid, _ = struct.unpack("3i", connection.getsockopt(
                socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i")))
            if pid != process.pid or uid != os.geteuid():
                raise RuntimeError("Crucible LSP endpoint does not belong to the child")
            connection.settimeout(None)
            return connection
        except BaseException:
            connection.close()
            raise
    raise TimeoutError("Crucible workspace LSP socket did not become ready")


def relay(connection, incoming, outgoing, initialize, mux=None):
    """Preserve editor frames; consume only replies to our private launch requests."""
    mux = mux or LspMux(connection)
    mux.send(initialize)
    errors = []

    def upload():
        try:
            while item := read_frame(incoming):
                data, message = item
                mux.send_editor(data, message)
        except (OSError, ValueError) as error:
            errors.append(error)
        finally:
            try:
                connection.shutdown(socket.SHUT_WR)
            except OSError:
                pass

    threading.Thread(target=upload, daemon=True).start()
    try:
        with connection.makefile("rb") as stream:
            while item := read_frame(stream):
                data, message = item
                if not mux.receive(message):
                    outgoing.write(data)
                    outgoing.flush()
    finally:
        mux.close()
    if errors:
        raise errors[0]

def close_child(process):
    # EOF closes the normal workspace console. Never touch another process.
    if process.stdin:
        try:
            process.stdin.close()
        except BrokenPipeError:
            pass
    try:
        process.wait(timeout=CLOSE_SECONDS)
    except subprocess.TimeoutExpired:
        process.terminate()
        try:
            process.wait(timeout=CLOSE_SECONDS)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compiler", default="crucible", help="Crucible executable (default: PATH)")
    args = parser.parse_args()
    if sys.platform != "linux":
        parser.error("this adapter requires Linux")
    # Kate can terminate the adapter during its restart sequence.
    def terminate(_signal, _frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM, terminate)
    process = None
    control = None
    try:
        # Unbuffered stdin prevents read-ahead and a blocked daemon reader
        # from holding a Python buffered-I/O lock during interpreter shutdown.
        incoming = sys.stdin.buffer.raw
        first, params = read_initialize(incoming)
        manifest = manifest_path(params)
        # Reserve one Kate workspace before spawning the compiler.
        control = WorkspaceControl(manifest)
        # Normal workspace mode keeps the daemon's own automatic build workflow.
        # Console messages must never reach the LSP stdout stream.
        process = subprocess.Popen([args.compiler, str(manifest)], cwd=manifest.parent,
                                   stdin=subprocess.PIPE, stdout=sys.stderr, stderr=sys.stderr)
        with connect_child(process) as connection:
            mux = LspMux(connection)
            control.start(mux)
            relay(connection, incoming, sys.stdout.buffer, first, mux)
        return 0
    except KeyboardInterrupt:
        return 0
    except (OSError, ValueError, RuntimeError) as error:
        print(f"Cinnabar Kate LSP: {error}", file=sys.stderr, flush=True)
        return 1
    finally:
        try:
            if process is not None:
                close_child(process)
        finally:
            if control is not None:
                control.close()


if __name__ == "__main__":
    sys.exit(main())