"""Portable launch protocol checks; Linux socket ownership is tested in the smoke test."""

import io
import json
import os
from pathlib import Path
import socket
import tempfile
import threading
import unittest
from unittest.mock import patch

from kate_launch import (LspMux, acquire, find_manifest, launch_and_wait, read_control,
                         read_frame, send_control, service_client, wire_frame)


class FakeMux:
    def __init__(self, config, receipt):
        self.config = config
        self.receipt = receipt
        self.calls = []

    def request(self, method, params=None):
        self.calls.append((method, params))
        if method == "cinnabar/configurations":
            return self.config
        if method == "cinnabar/configure":
            self.config.update(params)
            return self.config
        if method == "cinnabar/launchArtifact":
            return self.receipt
        if method == "cinnabar/releaseLaunch":
            return {"released": True}
        raise AssertionError(f"Unexpected RPC: {method}")


class LaunchTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        image = root / "app"
        image.write_bytes(b"fixture")
        image.chmod(0o700)
        selected = {"target": "app", "profile": "debug", "platform": "host"}
        self.config = {**selected, "launchRequiresLease": True, "launchCurrentSource": True,
                       "launchRunnable": True, "launchArtifact": str(image),
                       "launchOutputDirectory": str(root), "launchWorkingDirectory": str(root)}
        self.receipt = {**selected, "success": True, "runnable": True, "currentSource": True,
                        "awaitedBuild": True, "launchLease": "17", "buildRevision": "revision-2",
                        "executable": str(image), "workingDirectory": str(root)}

    def serve(self, mux):
        client, server = socket.socketpair()
        worker = threading.Thread(target=service_client, args=(mux, server))
        worker.start()
        self.addCleanup(worker.join, 3)
        self.addCleanup(client.close)
        return client, worker

    def test_same_rpc_and_valid_exact_receipt(self):
        mux = FakeMux(self.config, self.receipt)
        artifact, token = acquire(mux)
        self.assertEqual(token, "17")
        self.assertEqual(artifact["executable"], self.config["launchArtifact"])
        self.assertEqual(mux.calls, [
            ("cinnabar/configurations", None),
            ("cinnabar/launchArtifact",
             {"target": "app", "profile": "debug", "platform": "host", "currentSource": True})])

    def test_reject_older_compiler_without_launch(self):
        self.config["launchCurrentSource"] = False
        mux = FakeMux(self.config, self.receipt)
        with self.assertRaises(RuntimeError):
            acquire(mux)
        self.assertEqual(len(mux.calls), 1)

    def test_reject_foreign_stale_or_invalid_receipt_and_release(self):
        for field, invalid in (("currentSource", False), ("buildRevision", ""),
                               ("target", "other"), ("profile", "release"),
                               ("platform", "foreign"), ("executable", str(Path(self.temp.name) / "old")),
                               ("workingDirectory", str(Path(self.temp.name) / "other")),
                               ("awaitedBuild", "true")):
            with self.subTest(field=field):
                mux = FakeMux(self.config, {**self.receipt, field: invalid})
                with self.assertRaises((RuntimeError, ValueError)):
                    acquire(mux)
                self.assertEqual(mux.calls[-1], ("cinnabar/releaseLaunch", {"lease": "17"}))

    def test_failed_build_has_no_handoff(self):
        receipt = {**self.receipt, "success": False, "launchLease": "", "message": "CAT1000 invalid source"}
        mux = FakeMux(self.config, receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "launch"})
            result = read_control(stream)
            self.assertFalse(result["ok"])
            self.assertIn("CAT1000", result["error"])
        worker.join(timeout=3)
        self.assertFalse(worker.is_alive())
        self.assertEqual([call[0] for call in mux.calls],
                         ["cinnabar/configurations", "cinnabar/launchArtifact"])

    def test_failed_build_preserves_structured_diagnostic(self):
        receipt = {**self.receipt, "success": False, "launchLease": "", "message": "Build failed.",
                   "diagnostics": json.dumps({"diagnostics": [{"code": "CAT1001",
                       "message": "Expected expression", "location": {"path": "main.cb", "line": 0}}]})}
        mux = FakeMux(self.config, receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "launch"})
            result = read_control(stream)
            self.assertFalse(result["ok"])
            self.assertIn("main.cb:1: CAT1001 Expected expression", result["error"])
        worker.join(timeout=3)
        self.assertFalse(worker.is_alive())
        self.assertEqual(len(mux.calls), 2)
    def test_two_phase_launch_retains_until_exit_release(self):
        mux = FakeMux(self.config, self.receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "launch"})
            result = read_control(stream)
            self.assertTrue(result["ok"])
            self.assertNotIn("launchLease", result["artifact"])
            self.assertEqual(len(mux.calls), 2)
            send_control(client, {"action": "start"})
            self.assertEqual(read_control(stream), {"ok": True})
            self.assertEqual(len(mux.calls), 2)
            send_control(client, {"action": "release"})
            self.assertEqual(read_control(stream), {"ok": True})
        worker.join(timeout=3)
        self.assertEqual(mux.calls[-1], ("cinnabar/releaseLaunch", {"lease": "17"}))

    def test_abandoned_before_start_releases(self):
        mux = FakeMux(self.config, self.receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "launch"})
            self.assertTrue(read_control(stream)["ok"])
        worker.join(timeout=3)
        self.assertFalse(worker.is_alive())
        self.assertEqual(mux.calls[-1], ("cinnabar/releaseLaunch", {"lease": "17"}))

    def test_abandoned_after_start_keeps_lease(self):
        mux = FakeMux(self.config, self.receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "launch"})
            self.assertTrue(read_control(stream)["ok"])
            send_control(client, {"action": "start"})
            self.assertTrue(read_control(stream)["ok"])
        worker.join(timeout=3)
        self.assertFalse(worker.is_alive())
        self.assertEqual(len(mux.calls), 2)

    def test_configuration_action_and_no_arbitrary_rpc(self):
        mux = FakeMux(self.config, self.receipt)
        client, worker = self.serve(mux)
        with client, client.makefile("rb") as stream:
            send_control(client, {"action": "select", "profile": "release", "method": "cinnabar/build"})
            result = read_control(stream)
            self.assertTrue(result["ok"])
            self.assertEqual(result["configuration"]["profile"], "release")
        worker.join(timeout=3)
        self.assertEqual(mux.calls, [("cinnabar/configure", {"profile": "release"})])

    def test_run_releases_after_actual_child_wait_or_spawn_failure(self):
        artifact = {"executable": self.config["launchArtifact"],
                    "workingDirectory": self.config["launchWorkingDirectory"]}
        calls = []

        class FakeChild:
            def wait(self):
                calls.append("wait")
                return 7

        def send(_connection, message):
            calls.append(message["action"])

        with patch("kate_launch.subprocess.Popen", return_value=FakeChild()) as spawn:
            with patch("kate_launch.send_control", side_effect=send), \
                    patch("kate_launch.response", return_value={"ok": True}):
                self.assertEqual(launch_and_wait(None, None, artifact, ["argument"]), 7)
        spawn.assert_called_once_with([artifact["executable"], "argument"],
                                      cwd=Path(artifact["workingDirectory"]))
        self.assertEqual(calls, ["wait", "release"])
        calls.clear()
        with patch("kate_launch.subprocess.Popen", side_effect=OSError("cannot launch")), \
                patch("kate_launch.send_control", side_effect=send), \
                patch("kate_launch.response", return_value={"ok": True}):
            with self.assertRaises(OSError):
                launch_and_wait(None, None, artifact, [])
        self.assertEqual(calls, ["release"])

    def test_private_rpc_reply_not_delivered_to_kate(self):
        client, server = socket.socketpair()
        mux = LspMux(client)
        result = []
        editor_notification = {"jsonrpc": "2.0", "method": "initialized", "params": {}}
        mux.send_editor(wire_frame(editor_notification), editor_notification)
        with client, server, server.makefile("rb") as stream:
            self.assertEqual(read_frame(stream)[1], editor_notification)
            worker = threading.Thread(target=lambda: result.append(mux.request("cinnabar/configurations")))
            worker.start()
            _, internal = read_frame(stream)
            self.assertEqual(internal["method"], "cinnabar/configurations")
            self.assertFalse(mux.receive({"id": 100, "result": {}}))
            self.assertFalse(mux.receive({"id": internal["id"], "method": "server/request"}))
            self.assertTrue(mux.receive({"id": internal["id"], "result": {"target": "app"}}))
            worker.join(timeout=3)
            self.assertEqual(result, [{"target": "app"}])
        mux.close()

    def test_nearest_manifest(self):
        root = Path(self.temp.name)
        (root / "cinnabar.yaml").touch()
        child = root / "sub"
        child.mkdir()
        (child / "cinnabar.yaml").touch()
        source = child / "main.cb"
        source.touch()
        self.assertEqual(find_manifest(source), (child / "cinnabar.yaml").resolve())


if __name__ == "__main__":
    unittest.main()