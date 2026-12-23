import importlib.util
import io
import json
import unittest
from email.message import Message
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs

spec = importlib.util.spec_from_file_location("bridge", Path(__file__).resolve().parents[1] / "campus-mcp-bridge.py")
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)


def response(data, mime="application/json"):
    stream = io.BytesIO(data)
    stream.headers = Message()
    stream.headers["Content-Type"] = mime
    return stream


def token(value):
    return response(json.dumps({"token_type": "Bearer", "access_token": value, "expires_in": 300}).encode())


@patch.object(bridge, "SECRET")
@patch.object(bridge.client, "open")
class BridgeTests(unittest.TestCase):
    def test_cache_and_refresh(self, send, secret):
        secret.read_text.return_value = "synthetic+&=\n"
        send.side_effect = [token("first"), token("second")]
        cache = bridge.TokenCache()
        with patch.object(bridge.time, "monotonic", side_effect=[0, 269, 270]):
            self.assertEqual([cache.get() for _ in range(3)], ["first", "first", "second"])
        self.assertEqual(send.call_count, 2)
        request = send.call_args.args[0]
        self.assertEqual(request.full_url, "https://sso.aethericforge.ca/realms/int.aethericforge.ca/protocol/openid-connect/token")
        self.assertEqual(parse_qs(request.data.decode()), {
            "client_id": ["campus-agent-athena"], "client_secret": ["synthetic+&="],
            "scope": ["campus:identity:read"], "grant_type": ["client_credentials"]})

    def test_stdio(self, send, secret):
        secret.read_text.return_value = "fake-secret"
        send.side_effect = [
            token("fake-token"),
            response(b'data: {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18"}}\n', "text/event-stream"),
            response(b""),
            response(b'{"jsonrpc":"2.0","id":2,"result":{}}'),
            RuntimeError("fake-secret fake-token")]
        messages = [{"method": "initialize", "id": 1}, {"method": "notifications/initialized"},
                    {"method": "tools/list", "id": 2}, {"method": "tools/list", "id": 3}]
        with patch("sys.stdin", io.StringIO("\n".join(map(json.dumps, messages)))), \
                patch("sys.stdout", io.StringIO()) as out, patch("sys.stderr", io.StringIO()) as err:
            bridge.main()
        replies = list(map(json.loads, out.getvalue().splitlines()))
        self.assertEqual([r["id"] for r in replies], [1, 2, 3])
        self.assertIn("error", replies[-1])
        self.assertNotIn("fake-", out.getvalue() + err.getvalue())
        for call in send.call_args_list[1:]:
            request = call.args[0]
            self.assertEqual(request.full_url, "https://mcp.aethericforge.ca/mcp")
            self.assertEqual(request.get_header("Authorization"), "Bearer fake-token")
        self.assertEqual(request.get_header("Mcp-protocol-version"), "2025-06-18")

    def test_token_failure_stops_forwarding(self, send, secret):
        secret.read_text.return_value = "synthetic"
        send.return_value = response(b'{}')
        with patch("sys.stdin", io.StringIO('{"id":1}')), patch("sys.stdout", io.StringIO()) as out, \
                patch("sys.stderr", io.StringIO()):
            bridge.main()
        self.assertIn("error", json.loads(out.getvalue()))
        send.assert_called_once()
        self.assertIsNone(bridge.NoRedirect().redirect_request(None))
