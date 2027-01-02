"""Lease-aware Kate actions over the existing editor LSP connection."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import queue
import re
import signal
import socket
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import uuid


FIELDS = ("target", "profile", "platform")


def wire_frame(message):
    body = json.dumps(message, ensure_ascii=False).encode("utf-8")
    return f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body


def read_frame(stream):
    headers = bytearray()
    lengths = []
    while True:
        line = stream.readline(8193)
        if not line and not headers:
            return None
        if not line or len(headers) + len(line) > 8192:
            raise ValueError("Invalid LSP headers")
        headers.extend(line)
        if line in (b"\r\n", b"\n"):
            break
        name, sep, value = line.partition(b":")
        if not sep:
            raise ValueError("Invalid LSP header")
        if name.lower() == b"content-length":
            lengths.append(int(value.strip()))
    if len(lengths) != 1 or not 0 < lengths[0] <= 64 * 1024 * 1024:
        raise ValueError("Invalid LSP content length")
    body = bytearray()
    while len(body) < lengths[0]:
        chunk = stream.read(lengths[0] - len(body))
        if not chunk:
            raise ValueError("Truncated LSP frame")
        body.extend(chunk)
    message = json.loads(body)
    if not isinstance(message, dict):
        raise ValueError("Expected an LSP object")
    return bytes(headers) + bytes(body), message


class LspMux:
    """One editor connection; forward original frames and route our own replies."""

    def __init__(self, connection):
        self.connection = connection
        self.sender = threading.Lock()
        self.lock = threading.Lock()
        self.pending = {}
        self.prefix = "cinnabar-kate:" + uuid.uuid4().hex + ":"
        self.counter = 0
        self.ready = False
        self.closed = False

    def send(self, data):
        with self.sender:
            self.connection.sendall(data)

    def send_editor(self, data, message):
        if message.get("method") == "initialized":
            self.send(data)
            with self.lock:
                self.ready = True
        else:
            if message.get("method") in ("shutdown", "exit"):
                with self.lock:
                    self.ready = False
            self.send(data)

    def request(self, method, params=None):
        with self.lock:
            if self.closed or not self.ready:
                raise RuntimeError("Open a Cinnabar source file in Kate and wait for LSP initialization")
            self.counter += 1
            id_ = self.prefix + str(self.counter)
            answer = self.pending[id_] = queue.Queue(1)
        try:
            self.send(wire_frame({"jsonrpc": "2.0", "id": id_,
                                  "method": method, "params": params or {}}))
        except BaseException:
            with self.lock:
                self.pending.pop(id_, None)
            raise
        response = answer.get()
        if response is None:
            raise RuntimeError("Crucible editor connection closed")
        if "error" in response:
            raise RuntimeError(response["error"].get("message", "Crucible request failed"))
        result = response.get("result")
        if not isinstance(result, dict):
            raise RuntimeError("Crucible returned invalid launch information")
        return result

    def receive(self, message):
        # Only a response to an ID issued by us is private. Never swallow a
        # server request or any other editor response/notification.
        if "method" in message or not isinstance(message.get("id"), str):
            return False
        with self.lock:
            answer = self.pending.pop(message["id"], None)
        if answer is None:
            return False
        answer.put(message)
        return True

    def close(self):
        with self.lock:
            self.closed = True
            self.ready = False
            waiting = list(self.pending.values())
            self.pending.clear()
        for answer in waiting:
            answer.put(None)


def lease_token(result):
    token = result.get("launchLease")
    if (isinstance(token, str) and len(token) <= 20 and re.fullmatch(r"[0-9]+", token)
            and int(token) < 2**64):
        return token
    return None


def absolute_path(value):
    if not isinstance(value, str) or not Path(value).is_absolute():
        raise ValueError("Crucible did not acknowledge an absolute path")
    return Path(os.path.normpath(value))


def selection(configuration):
    if configuration.get("error"):
        raise RuntimeError(configuration["error"])
    values = {key: configuration.get(key) for key in FIELDS}
    if not all(isinstance(value, str) and value for value in values.values()):
        raise RuntimeError("Crucible did not identify the selected configuration")
    if (configuration.get("launchRequiresLease") is not True
            or configuration.get("launchCurrentSource") is not True):
        raise RuntimeError("Update Crucible: current-source launch leases are required")
    if configuration.get("launchRunnable") is not True:
        raise RuntimeError("Select an executable target")
    # Do not require the artifact to exist before the daemon's fresh build.
    executable = absolute_path(configuration.get("launchArtifact"))
    output = absolute_path(configuration.get("launchOutputDirectory"))
    working = absolute_path(configuration.get("launchWorkingDirectory"))
    if executable.parent != output or not working.is_dir():
        raise RuntimeError("Invalid acknowledged launch paths")
    return values, executable, working


def failure_message(result):
    """Show actual saved-build diagnostics, not merely a generic failed build."""
    message = result.get("message") or "Current-source launch failed"
    if not isinstance(message, str):
        message = "Current-source launch failed"
    try:
        report = json.loads(result.get("diagnostics") or "{}")
        diagnostics = report.get("diagnostics", []) if isinstance(report, dict) else []
    except (TypeError, ValueError):
        diagnostics = []
    if isinstance(diagnostics, list):
        for item in diagnostics:
            if not isinstance(item, dict) or item.get("severity", "error") != "error":
                continue
            code, detail, location = item.get("code"), item.get("message"), item.get("location")
            if (not isinstance(code, str) or not code.startswith("CAT")
                    or not isinstance(location, dict) or not isinstance(detail, str)):
                continue
            path, line = location.get("path"), location.get("line")
            if not isinstance(path, str) or type(line) is not int or line < 0:
                continue
            # Bound the message for the local JSON control protocol.
            return f"{message[:1024]}: {path[:2048]}:{line + 1}: {code[:32]} {detail[:2048]}"
    return message[:1024]

def validate_receipt(configuration, result):
    values, executable, working = selection(configuration)
    if any(result.get(key) != value for key, value in values.items()):
        raise RuntimeError("Selected configuration changed before launch")
    if result.get("success") is not True or result.get("runnable") is not True:
        raise RuntimeError(failure_message(result))
    if (result.get("currentSource") is not True
            or not isinstance(result.get("awaitedBuild"), bool)
            or not isinstance(result.get("buildRevision"), str)
            or not result["buildRevision"].strip()
            or lease_token(result) is None):
        raise RuntimeError("Crucible did not authorize a current-source build revision")
    if (absolute_path(result.get("executable")) != executable
            or absolute_path(result.get("workingDirectory")) != working
            or not stat.S_ISREG(executable.lstat().st_mode)
            or not os.access(executable, os.X_OK)):
        raise RuntimeError("Crucible returned an image outside the acknowledged configuration")
    return {"executable": str(executable), "workingDirectory": str(working),
            "buildRevision": result["buildRevision"], **values}


def release(mux, token):
    if mux.request("cinnabar/releaseLaunch", {"lease": token}).get("released") is not True:
        raise RuntimeError("Crucible did not release the launch lease")


def acquire(mux):
    configuration = mux.request("cinnabar/configurations")
    values, _, _ = selection(configuration)
    result = mux.request("cinnabar/launchArtifact", {**values, "currentSource": True})
    token = lease_token(result)
    try:
        artifact = validate_receipt(configuration, result)
    except BaseException:
        if token is not None:
            release(mux, token)
        raise
    return artifact, token


def find_manifest(path):
    path = Path(path).resolve()
    root = path if path.is_dir() else path.parent
    for directory in (root, *root.parents):
        manifest = directory / "cinnabar.yaml"
        if manifest.is_file():
            return manifest
    raise ValueError("No cinnabar.yaml above the selected document")


def control_paths(manifest):
    runtime = Path(tempfile.gettempdir()) / f"cinnabar-kate-{os.geteuid()}"
    try:
        runtime.mkdir(mode=0o700)
    except FileExistsError:
        pass
    info = runtime.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077:
        raise RuntimeError("Kate control directory is not private")
    key = hashlib.sha256(os.fsencode(str(manifest.resolve()))).hexdigest()[:32]
    return runtime / (key + ".sock"), runtime / (key + ".lock")


def check_peer(connection):
    _, uid, _ = struct.unpack("3i", connection.getsockopt(
        socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i")))
    if uid != os.geteuid():
        raise RuntimeError("Kate control connection has a different owner")


def read_control(stream):
    line = stream.readline(65537)
    if not line or len(line) > 65536 or not line.endswith(b"\n"):
        raise ValueError("Invalid or closed Kate control request")
    data = json.loads(line)
    if not isinstance(data, dict):
        raise ValueError("Invalid Kate control object")
    return data


def send_control(connection, message):
    connection.sendall(json.dumps(message).encode("utf-8") + b"\n")


def service_client(mux, connection):
    """Fixed local actions only; clients cannot inject arbitrary RPC or release others."""
    with connection, connection.makefile("rb") as stream:
        handed_off = False
        token = None
        try:
            request = read_control(stream)
            action = request.get("action")
            if action == "status":
                send_control(connection, {"ok": True, "configuration":
                                           mux.request("cinnabar/configurations")})
            elif action == "select":
                values = {key: request[key] for key in FIELDS if key in request}
                if not values or not all(isinstance(value, str) and value for value in values.values()):
                    raise ValueError("Specify target, profile or platform")
                send_control(connection, {"ok": True, "configuration":
                                           mux.request("cinnabar/configure", values)})
            elif action == "launch":
                artifact, token = acquire(mux)
                # Two-phase handoff: a disconnected tool during a long
                # build is not permission to launch and its lease can be freed.
                send_control(connection, {"ok": True, "artifact": artifact})
                if read_control(stream) != {"action": "start"}:
                    raise ValueError("Expected launch acceptance")
                # Once the start is acknowledged, a lost tool might already
                # have a running process. Keep that lease until explicit exit.
                handed_off = True
                send_control(connection, {"ok": True})
                if read_control(stream) != {"action": "release"}:
                    raise ValueError("Expected release after the program exits")
                release(mux, token)
                token = None
                send_control(connection, {"ok": True})
            else:
                raise ValueError("Unknown Kate action")
        except (OSError, ValueError, RuntimeError) as error:
            if token is not None:
                if not handed_off:
                    try:
                        release(mux, token)
                    except (OSError, RuntimeError) as release_error:
                        print(f"Kate: could not release unused lease: {release_error}",
                              file=sys.stderr, flush=True)
                else:
                    print("Kate: launch lease retained until the workspace closes; "
                          "check the program is no longer running before restarting Crucible.",
                          file=sys.stderr, flush=True)
            try:
                send_control(connection, {"ok": False, "error": str(error)})
            except OSError:
                pass


class WorkspaceControl:
    """A local listener in the existing Kate bridge, not another compiler process."""

    def __init__(self, manifest):
        import fcntl  # Linux runtime only; portable tests exercise the protocol.
        self.endpoint, lock_path = control_paths(manifest)
        self.lock_file = os.open(lock_path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
        self.listener = None
        self.stop = threading.Event()
        try:
            info = os.fstat(self.lock_file)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077:
                raise RuntimeError("Unsafe Kate workspace lock")
            try:
                fcntl.flock(self.lock_file, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as error:
                raise RuntimeError("This Cinnabar workspace is already open in Kate") from error
            try:
                info = self.endpoint.lstat()
                if not stat.S_ISSOCK(info.st_mode) or info.st_uid != os.geteuid():
                    raise RuntimeError("Unexpected Kate control endpoint")
                self.endpoint.unlink()
            except FileNotFoundError:
                pass
            self.listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            self.listener.bind(str(self.endpoint))
            self.listener.listen(8)
            self.listener.settimeout(0.25)
        except BaseException:
            if self.listener is not None:
                self.listener.close()
            os.close(self.lock_file)
            raise

    def start(self, mux):
        def serve():
            while not self.stop.is_set():
                try:
                    connection, _ = self.listener.accept()
                except TimeoutError:
                    continue
                except OSError:
                    break
                try:
                    check_peer(connection)
                except (OSError, RuntimeError):
                    connection.close()
                    continue
                threading.Thread(target=service_client, args=(mux, connection), daemon=True).start()
        threading.Thread(target=serve, daemon=True).start()

    def close(self):
        self.stop.set()
        self.listener.close()
        self.endpoint.unlink(missing_ok=True)
        os.close(self.lock_file)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()


def response(stream):
    result = read_control(stream)
    if result.get("ok") is not True:
        raise RuntimeError(result.get("error") or "Kate action failed")
    return result


def launch_and_wait(connection, stream, artifact, args):
    # The current process owns the terminal; no shell, no guessing app paths.
    executable = absolute_path(artifact.get("executable"))
    working = absolute_path(artifact.get("workingDirectory"))
    child = None
    finished = False
    old_handler = signal.getsignal(signal.SIGTERM)

    def terminate(_signal, _frame):
        if child is None:
            raise KeyboardInterrupt
        if child.poll() is None:
            child.terminate()

    signal.signal(signal.SIGTERM, terminate)
    try:
        try:
            child = subprocess.Popen([str(executable), *args], cwd=working)
        except OSError:
            finished = True  # No process was launched.
            raise
        # Ctrl+C also reaches the child in its normal terminal process group.
        # Do not release while an interactive program remains alive.
        while True:
            try:
                code = child.wait()
                finished = True
                return code if code >= 0 else 128 - code
            except KeyboardInterrupt:
                continue
    finally:
        signal.signal(signal.SIGTERM, old_handler)
        if finished or child is not None and child.poll() is not None:
            send_control(connection, {"action": "release"})
            response(stream)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--document", default=".", help="File or directory in the workspace")
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("status")
    select = commands.add_parser("select")
    for field in FIELDS:
        select.add_argument("--" + field)
    run = commands.add_parser("run")
    run.add_argument("arguments", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if sys.platform != "linux":
        parser.error("this adapter requires Linux")
    try:
        endpoint, _ = control_paths(find_manifest(args.document))
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
            connection.connect(str(endpoint))
            check_peer(connection)
            with connection.makefile("rb") as stream:
                request = {"action": "launch" if args.action == "run" else args.action}
                if args.action == "select":
                    request.update({key: getattr(args, key) for key in FIELDS
                                    if getattr(args, key) is not None})
                send_control(connection, request)
                result = response(stream)
                if args.action == "run":
                    send_control(connection, {"action": "start"})
                    response(stream)
                    program_args = args.arguments
                    if program_args[:1] == ["--"]:
                        program_args = program_args[1:]
                    return launch_and_wait(connection, stream, result["artifact"], program_args)
                config = result["configuration"]
                print(json.dumps({key: config.get(key) for key in
                                  (*FIELDS, "targets", "profiles", "platforms", "error")},
                                 indent=2))
                return 0
    except (OSError, ValueError, RuntimeError) as error:
        print(f"Cinnabar Kate: {error}. Open the workspace in Kate and save all changes.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())