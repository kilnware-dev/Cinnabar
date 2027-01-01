#!/usr/bin/env python3
"""Kate DAP launch guard for GDB: authorize the saved current target before launch."""

from pathlib import Path
import socket
import subprocess
import sys
import threading

from kate_launch import (check_peer, control_paths, find_manifest, read_frame,
                         response, send_control, wire_frame)


class DebugLease:
    def __init__(self, path):
        endpoint, _ = control_paths(find_manifest(path))
        self.connection = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.stream = None
        try:
            self.connection.connect(str(endpoint))
            check_peer(self.connection)
            self.stream = self.connection.makefile("rb")
            send_control(self.connection, {"action": "launch"})
            self.artifact = response(self.stream)["artifact"]
            send_control(self.connection, {"action": "start"})
            response(self.stream)
        except BaseException:
            self.close()
            raise

    def exited(self):
        try:
            send_control(self.connection, {"action": "release"})
            response(self.stream)
        finally:
            self.close()

    def close(self):
        # Without a real debuggee exit, closing this channel conservatively
        # retains the lease. Adapter exit alone is not proof of inferior exit.
        if self.stream is not None:
            self.stream.close()
        self.connection.close()


class DapGuard:
    def __init__(self, emit, open_lease=DebugLease):
        self.emit = emit
        self.open_lease = open_lease
        self.lease = None
        self.launched = False
        self.lock = threading.Lock()
        self.sequence = 0
        self.reverse = {}
        self.closed = False

    def send(self, message):
        with self.lock:
            self.sequence += 1
            if message.get("type") == "request":
                self.reverse[self.sequence] = message["seq"]
            self.emit({**message, "seq": self.sequence})

    def reject(self, request, reason):
        self.send({"type": "response", "request_seq": request["seq"],
                   "command": request["command"], "success": False, "message": str(reason)})

    def from_kate(self, message):
        kind = message.get("type")
        if kind == "response":
            with self.lock:
                original = self.reverse.pop(message.get("request_seq"), None)
            if original is not None:
                return {**message, "request_seq": original}
            return message
        if kind != "request":
            return message
        command = message.get("command")
        if command in ("restart", "attach"):
            self.reject(message, "Stop debugging and start Debug Selected Target for a fresh lease.")
            return None
        if command == "launch":
            if self.launched:
                self.reject(message, "Start a new debugger session for another current-source lease.")
                return None
            try:
                arguments = message.get("arguments") or {}
                if not isinstance(arguments, dict) or arguments.get("noDebug") is True:
                    raise ValueError("Expected a native debug launch request")
                source = arguments.get("program") or arguments.get("cwd")
                if not isinstance(source, str) or not Path(source).is_absolute():
                    raise ValueError("Set the debugger's executable field to the workspace's cinnabar.yaml")
                lease = self.open_lease(source)
                with self.lock:
                    if self.closed:
                        lease.close()
                        return None
                    self.lease = lease
                    self.launched = True
                artifact = lease.artifact
                return {**message, "arguments": {**arguments, "program": artifact["executable"],
                                                 "cwd": artifact["workingDirectory"]}}
            except (OSError, ValueError, RuntimeError) as error:
                self.reject(message, error)
                return None
        if command == "disconnect" and self.lease is not None:
            # Debug owns a launched inferior; Stop Debugging must not detach it.
            return {**message, "arguments": {**(message.get("arguments") or {}),
                                             "terminateDebuggee": True}}
        return message

    def from_adapter(self, message):
        if (message.get("type") == "event" and message.get("event") == "exited"
                and type((message.get("body") or {}).get("exitCode")) is int):
            with self.lock:
                lease, self.lease = self.lease, None
            if lease is not None:
                try:
                    lease.exited()
                except (OSError, ValueError, RuntimeError) as error:
                    print(f"Cinnabar Kate DAP: {error}", file=sys.stderr, flush=True)
        if message.get("type") == "response" and message.get("command") == "initialize":
            if isinstance(message.get("body"), dict):
                # Restarting in the same adapter would reuse stale launch arguments.
                message = {**message, "body": {**message["body"], "supportsRestartRequest": False}}
        self.send(message)

    def close(self):
        with self.lock:
            self.closed = True
            lease, self.lease = self.lease, None
        if lease is not None:
            lease.close()


def main():
    if sys.platform != "linux":
        print("Cinnabar Kate DAP requires Linux", file=sys.stderr)
        return 2
    # Native Kate's documented GDB DAP transport. No alternate executable,
    # separate daemon, command shell, or manual compiler call.
    adapter = subprocess.Popen(["gdb", "-i", "dap"], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=sys.stderr, bufsize=0)
    incoming = sys.stdin.buffer.raw
    outgoing = sys.stdout.buffer

    def emit(message):
        outgoing.write(wire_frame(message))
        outgoing.flush()

    guard = DapGuard(emit)

    def upload():
        try:
            while item := read_frame(incoming):
                _, message = item
                forwarded = guard.from_kate(message)
                if forwarded is not None:
                    # FileIO can perform a short write to a pipe.
                    data = memoryview(wire_frame(forwarded))
                    while data:
                        count = adapter.stdin.write(data)
                        if not count:
                            raise OSError("Debugger stdin closed")
                        data = data[count:]
        except (OSError, ValueError, RuntimeError) as error:
            print(f"Cinnabar Kate DAP: {error}", file=sys.stderr, flush=True)
        finally:
            adapter.stdin.close()

    threading.Thread(target=upload, daemon=True).start()
    try:
        while item := read_frame(adapter.stdout):
            _, message = item
            guard.from_adapter(message)
        return adapter.wait()
    finally:
        guard.close()
        if adapter.poll() is None:
            adapter.terminate()
            adapter.wait()


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError) as error:
        print(f"Cinnabar Kate DAP: {error}", file=sys.stderr)
        sys.exit(1)