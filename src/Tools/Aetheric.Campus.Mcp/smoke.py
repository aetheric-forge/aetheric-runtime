"""Run against the disposable loopback server with Python 3."""
import json
from getpass import getpass
from urllib.error import HTTPError
from urllib.request import build_opener, ProxyHandler, Request, HTTPRedirectHandler

class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


client = build_opener(ProxyHandler({}), NoRedirect())
headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}


def rpc(method, params, request_id=None, **extra):
    message = {"jsonrpc": "2.0", "method": method, "params": params}
    if request_id is not None:
        message["id"] = request_id
    request = Request("http://127.0.0.1:5185/mcp", json.dumps(message).encode(), headers | extra)
    with client.open(request, timeout=5) as response:
        if request_id is None:
            assert response.status == 202
            return
        if response.headers.get_content_type() == "text/event-stream":
            replies = (json.loads(line[5:]) for line in response if line.startswith(b"data:") and line[5:].strip())
            reply = next(item for item in replies if item.get("id") == request_id)
        else:
            reply = json.load(response)
        assert reply["jsonrpc"] == "2.0" and reply["id"] == request_id, reply
        return reply["result"]


init = {"protocolVersion": "2025-06-18", "capabilities": {},
        "clientInfo": {"name": "campus-smoke", "version": "1"}}
for invalid, status in (({}, 401), ({"Origin": "https://example.invalid"}, 403),
                        ({"Host": "example.invalid"}, 403)):
    try:
        rpc("initialize", init, 0, **invalid)
    except HTTPError as error:
        assert error.code == status
    else:
        raise AssertionError("Expected rejection")

headers["Authorization"] = "Bearer " + getpass("Loopback test access token: ").strip()
server = rpc("initialize", init, 1)
assert "tools" in server["capabilities"]
headers["MCP-Protocol-Version"] = server["protocolVersion"]
rpc("notifications/initialized", {})
expected = {"campus_ping": "pong", "campus_whoami": None,
            "campus_capabilities": None}
assert sorted(tool["name"] for tool in rpc("tools/list", {}, 2)["tools"]) == sorted(expected)
for number, (name, answer) in enumerate(expected.items(), 3):
    result = rpc("tools/call", {"name": name, "arguments": {}}, number)
    assert not result.get("isError")
    text = result["content"][0]["text"]
    if name == "campus_whoami":
        identity = json.loads(text)
        assert identity["sub"] and identity["azp"] == "campus-agent-athena"
        assert "campus:identity:read" in identity["scope"].split(" ")
        assert identity["resolution"]
    elif name == "campus_capabilities":
        capabilities = json.loads(text)
        assert sorted(capabilities["tools"]) == sorted(expected)
        assert capabilities["institutionalPermissions"] == "NotEvaluated"
    else:
        assert text == answer
print("PASS", server["protocolVersion"], *expected)
