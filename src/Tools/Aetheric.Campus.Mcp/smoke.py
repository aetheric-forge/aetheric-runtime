"""Run against the disposable loopback server with Python 3."""
import json
from urllib.error import HTTPError
from urllib.request import build_opener, ProxyHandler, Request

client = build_opener(ProxyHandler({}))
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
for invalid in ({"Origin": "https://example.invalid"}, {"Host": "example.invalid"}):
    try:
        rpc("initialize", init, 0, **invalid)
    except HTTPError as error:
        assert error.code == 403
    else:
        raise AssertionError("Expected forbidden request")

server = rpc("initialize", init, 1)
assert "tools" in server["capabilities"]
headers["MCP-Protocol-Version"] = server["protocolVersion"]
rpc("notifications/initialized", {})
expected = {"campus_ping": "pong", "campus_whoami": "anonymous",
            "campus_capabilities": "campus_ping, campus_capabilities, campus_whoami"}
assert sorted(tool["name"] for tool in rpc("tools/list", {}, 2)["tools"]) == sorted(expected)
for number, (name, answer) in enumerate(expected.items(), 3):
    result = rpc("tools/call", {"name": name, "arguments": {}}, number)
    assert not result.get("isError") and result["content"][0]["text"] == answer, result
print("PASS", server["protocolVersion"], *expected)
