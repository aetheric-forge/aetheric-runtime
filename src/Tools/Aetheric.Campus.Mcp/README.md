# Campus MCP — AIP I

The stateless server defaults to `http://127.0.0.1:5185/mcp`. The existing
loopback Host and no-Origin checks still apply. All MCP operations, including
initialization and notifications, require a signed, unexpired bearer JWT from
`https://sso.aethericforge.ca/realms/int.aethericforge.ca` for audience
`campus-mcp`. ASP.NET Core uses HTTPS discovery and issuer signing keys.
Keep clocks synchronized because lifetime validation uses zero skew.

Missing or invalid credentials return 401. A valid token without the exact
realm permission `campus:identity:read` in the multivalued `realm_access.roles` claim returns 403. The
`campus_whoami` tool returns JSON with the validated `sub`, `azp` and
`scope`. The optional institution argument selects an affiliation. See
[resolution and offline registration](../../../docs/CAMPUS-PARTICIPATION.md).
Capabilities reports transport tools and unevaluated institutional permissions.

## Bridge

The stdio bridge posts the client credentials grant for `campus-agent-athena`
without requesting an OAuth scope to the issuer's `/protocol/openid-connect/token`
endpoint. It reads the client secret from
`/home/athena/.config/campus/client-secret` on acquisition. Restrict file
access to the bridge account. The token stays in process memory and refreshes
on the first request within 10% of expiry (at most 30 seconds early).
The bridge sends MCP requests only to `https://mcp.aethericforge.ca/mcp`.
Both connections use Python's default certificate and hostname verification
with proxies and redirects disabled. Acquisition failures stop forwarding.

## Local verification

Run from this directory with .NET 10 and Python 3.9 or newer.

```sh
export DOTNET_PROCESSOR_COUNT=1 MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
dotnet restore Tests --disable-parallel -m:1
dotnet test Tests -c Release --no-restore -m:1 -p:UseSharedCompilation=false
python3 -B -m unittest discover -s Tests -v
```

After package restore, tests use local RSA keys, in-memory issuer metadata
and mocked HTTP responses and secret reads. They require no SSO connection.

For an optional live smoke check, start `dotnet run -c Release --no-build` and run
`python3 smoke.py` in a second interactive terminal. The script checks
unauthenticated and forbidden requests first. At the hidden prompt supply
a short-lived access token for the bridge client, never the client secret.
The server needs access to issuer metadata and signing keys. The script
checks initialization, notifications, tool discovery and all three tools.
