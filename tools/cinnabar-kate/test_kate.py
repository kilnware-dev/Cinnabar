"""Portable checks of the Kate assets and the transparent LSP relay."""
import io
import json
from pathlib import Path
import re
import socket
import tempfile
import threading
import unittest
import xml.etree.ElementTree as ET

from crucible_lsp import manifest_path, read_initialize, relay, uri_path

HERE = Path(__file__).parent


def frame(message):
    body = json.dumps(message, ensure_ascii=False).encode("utf-8")
    return f"Content-Length: {len(body)}\r\n\r\n".encode() + body


class Tests(unittest.TestCase):
    def test_syntax_and_configuration(self):
        syntax = ET.parse(HERE / "cinnabar.xml").getroot()
        self.assertEqual(syntax.get("extensions"), "*.cb;*.cbi")
        self.assertEqual(syntax.get("name"), "Cinnabar")
        lists = syntax.findall("./highlighting/list")
        words = [item.text for group in lists for item in group]
        self.assertEqual(len(words), len(set(words)))
        for word in ("fn", "mut", "discard", "i32", "nullptr"):
            self.assertIn(word, words)
        kinds = {group.get("name") for group in lists}
        styles = {item.get("name") for item in syntax.findall(".//itemData")}
        contexts = {item.get("name") for item in syntax.findall(".//context")}
        for node in syntax.findall(".//context") + syntax.findall(".//context/*"):
            if node.get("attribute"):
                self.assertIn(node.get("attribute"), styles)
            if node.get("context"):
                self.assertIn(node.get("context"), contexts | {"#stay", "#pop"})
            if node.tag == "keyword":
                self.assertIn(node.get("String"), kinds)
            if node.tag == "RegExpr":
                re.compile(node.get("String"))
        config = json.loads((HERE / "lsp-config.json").read_text())
        language = config["servers"]["cinnabar"]
        self.assertRegex("Cinnabar", language["highlightingModeRegex"])
        self.assertEqual(language["servers"]["crucible"]["rootIndicationFileNames"],
                         ["cinnabar.yaml"])

    def test_first_frame_and_following_bytes(self):
        message = {"jsonrpc": "2.0", "id": 0, "method": "initialize",
                   "params": {"rootPath": "/path with spaces"}}
        first = frame(message)
        following = frame({"jsonrpc": "2.0", "method": "initialized", "params": {}})
        stream = io.BytesIO(first + following)
        payload, params = read_initialize(stream)
        self.assertEqual(payload, first)
        self.assertEqual(params, message["params"])
        self.assertEqual(stream.read(), following)

    def test_malformed_first_frame(self):
        for bad in (b"", b"Content-Length: 12\r\n\r\n{}", b"Content-Length: 0\r\n\r\n",
                    b"Content-Length: 1\r\nContent-Length: 1\r\n\r\n0",
                    frame({"method": "textDocument/hover", "params": {}})):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                read_initialize(io.BytesIO(bad))

    def test_only_exact_workspace(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            manifest = directory / "cinnabar.yaml"
            manifest.touch()
            nested = directory / "src"
            nested.mkdir()
            self.assertEqual(manifest_path({"rootPath": root}), manifest.resolve())
            for params in ({}, {"rootPath": str(nested)},
                           {"rootUri": "https://example.invalid/"},
                           {"rootPath": root, "workspaceFolders": [{}, {}]}):
                with self.subTest(params=params), self.assertRaises(ValueError):
                    manifest_path(params)
        self.assertIn("with spaces", str(uri_path("file:///path%20with%20spaces")))
        with self.assertRaises(ValueError):
            uri_path("file://foreign-host/tmp/workspace")

    def test_relay_preserves_exact_both_directions(self):
        client, server = socket.socketpair()
        first = frame({"method": "initialize", "params": {}})
        second = frame({"method": "initialized", "params": {"value": "Grüße"}})
        response = frame({"id": 0, "result": {"value": "λ"}})
        received = bytearray()

        def mock_daemon():
            with server:
                while data := server.recv(37):
                    received.extend(data)
                server.sendall(response[:17])
                server.sendall(response[17:])

        worker = threading.Thread(target=mock_daemon)
        worker.start()
        output = io.BytesIO()
        with client:
            relay(client, io.BytesIO(second), output, first)
        worker.join(timeout=3)
        self.assertFalse(worker.is_alive())
        self.assertEqual(received, first + second)
        self.assertEqual(output.getvalue(), response)


if __name__ == "__main__":
    unittest.main()