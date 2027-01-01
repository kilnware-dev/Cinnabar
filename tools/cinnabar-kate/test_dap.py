"""Portable guard tests for Kate's native debugger launch protocol."""

import json
from pathlib import Path
import tempfile
import unittest

from cinnabar_kate_dap import DapGuard


class FakeLease:
    def __init__(self):
        self.artifact = {"executable": "/workspace/.build/debug/app",
                         "workingDirectory": "/workspace"}
        self.released = False
        self.closed = False

    def exited(self):
        self.released = True
        self.close()

    def close(self):
        self.closed = True


class DapTests(unittest.TestCase):
    def setUp(self):
        self.out = []
        self.lease = FakeLease()
        self.opened = []

        def open_lease(source):
            self.opened.append(source)
            return self.lease

        self.guard = DapGuard(self.out.append, open_lease)
        self.source = str(Path(tempfile.gettempdir()).resolve() / "cinnabar.yaml")

    def launch(self):
        return {"seq": 7, "type": "request", "command": "launch",
                "arguments": {"program": self.source, "cwd": "ignored", "args": ["a"]}}

    def test_exact_fresh_executable_and_real_exit_release(self):
        result = self.guard.from_kate(self.launch())
        self.assertEqual(self.opened, [self.source])
        self.assertEqual(result["arguments"]["program"], self.lease.artifact["executable"])
        self.assertEqual(result["arguments"]["cwd"], self.lease.artifact["workingDirectory"])
        self.assertEqual(result["arguments"]["args"], ["a"])
        self.assertFalse(self.lease.released)
        self.guard.from_adapter({"seq": 10, "type": "event", "event": "stopped"})
        self.assertFalse(self.lease.released)
        self.guard.from_adapter({"seq": 11, "type": "event", "event": "exited", "body": {"exitCode": 0}})
        self.assertTrue(self.lease.released)
        self.assertEqual(self.out[-1]["event"], "exited")

    def test_failed_current_source_never_forwards_launch(self):
        def fail(_):
            raise RuntimeError("CAT: invalid current source")
        guard = DapGuard(self.out.append, fail)
        self.assertIsNone(guard.from_kate(self.launch()))
        self.assertEqual(self.out[0]["request_seq"], 7)
        self.assertFalse(self.out[0]["success"])
        self.assertIn("invalid current source", self.out[0]["message"])

    def test_termination_without_exit_does_not_release(self):
        self.guard.from_kate(self.launch())
        self.guard.from_adapter({"seq": 2, "type": "event", "event": "terminated"})
        self.assertFalse(self.lease.released)
        self.guard.close()
        self.assertTrue(self.lease.closed)
        self.assertFalse(self.lease.released)

    def test_no_attach_stale_restart_or_detach(self):
        self.guard.from_kate(self.launch())
        for command in ("attach", "restart", "launch"):
            self.assertIsNone(self.guard.from_kate({"type": "request", "seq": 8, "command": command}))
            self.assertFalse(self.out[-1]["success"])
        request = self.guard.from_kate({"type": "request", "seq": 9, "command": "disconnect",
                                       "arguments": {"terminateDebuggee": False}})
        self.assertTrue(request["arguments"]["terminateDebuggee"])

    def test_adapter_reverse_request_sequence_and_restart_capability(self):
        self.guard.from_adapter({"seq": 5, "type": "response", "command": "initialize",
                                 "request_seq": 1, "success": True,
                                 "body": {"supportsRestartRequest": True}})
        self.assertFalse(self.out[-1]["body"]["supportsRestartRequest"])
        self.guard.from_adapter({"seq": 77, "type": "request", "command": "runInTerminal"})
        mapped = self.out[-1]["seq"]
        self.assertNotEqual(mapped, 77)
        self.assertEqual(self.guard.from_kate({"seq": 11, "type": "response",
                                              "request_seq": mapped})["request_seq"], 77)
        profile = json.loads((Path(__file__).parent / "dap-config.json").read_text())
        self.assertEqual(profile["dap"]["cinnabar-gdb"]["run"]["command"],
                         ["cinnabar-kate-dap"])


if __name__ == "__main__":
    unittest.main()