#!/usr/bin/env python3
"""Fixed-destination stdio bridge for the stateless Campus MCP prototype."""
import json
import sys
import time
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import build_opener, ProxyHandler, HTTPRedirectHandler, Request

URL = "https://mcp.aethericforge.ca/mcp"
TOKEN_URL = "https://sso.aethericforge.ca/realms/int.aethericforge.ca/protocol/openid-connect/token"
SECRET = Path("/home/athena/.config/campus/client-secret")


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None

client = build_opener(ProxyHandler({}), NoRedirect())


class TokenCache:
    token = None
    refresh_at = 0

    def get(self):
        now = time.monotonic()
        if self.token and now < self.refresh_at:
            return self.token

        secret = SECRET.read_text(encoding="utf-8").strip()
        if not secret:
            raise ValueError("Empty client secret")
        form = urlencode({
            "grant_type": "client_credentials",
            "client_id": "campus-agent-athena",
            "client_secret": secret,
            "scope": "campus:identity:read",
        }).encode()
        request = Request(TOKEN_URL, form, {"Accept": "application/json"})
        with client.open(request, timeout=20) as response:
            data = json.load(response)
        token = data["access_token"]
        lifetime = data["expires_in"]
        if (data["token_type"].lower() != "bearer" or not isinstance(token, str)
                or not token or any(c.isspace() for c in token)
                or type(lifetime) is not int or lifetime <= 0):
            raise ValueError("Invalid token response")
        self.token = token
        self.refresh_at = now + lifetime - min(30, lifetime / 10)
        return token


def main():
    cache = TokenCache()
    headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    for line in sys.stdin:
        msg = {}
        try:
            msg = json.loads(line)
            if not isinstance(msg, dict):
                raise ValueError("Expected JSON-RPC object")
            req = Request(URL, json.dumps(msg).encode(), headers | {"Authorization": "Bearer " + cache.get()}, method="POST")
            with client.open(req, timeout=20) as response:
                if "id" not in msg:
                    continue
                if response.headers.get_content_type() == "text/event-stream":
                    reply = next(json.loads(row[5:]) for row in response if row.startswith(b"data:") and row[5:].strip())
                else:
                    reply = json.load(response)
                if reply.get("id") != msg["id"] or reply.get("jsonrpc") != "2.0":
                    raise ValueError("Unexpected JSON-RPC response")
                if msg.get("method") == "initialize" and "result" in reply:
                    headers["MCP-Protocol-Version"] = reply["result"]["protocolVersion"]
                print(json.dumps(reply), flush=True)
        except Exception as exc:
            print("Campus bridge:", type(exc).__name__, file=sys.stderr, flush=True)
            if isinstance(msg, dict) and "id" in msg:
                print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"error":{"code":-32000,"message":"Campus transport failure"}}), flush=True)


if __name__ == "__main__":
    main()
