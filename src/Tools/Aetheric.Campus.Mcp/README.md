# Campus MCP — AIP I

The stateless server defaults to `http://127.0.0.1:5185/mcp`. The existing
loopback Host and no-Origin checks still apply. All MCP operations, including
initialization and notifications, require a signed, unexpired bearer JWT from
`https://sso.aethericforge.ca/realms/int.aethericforge.ca` for audience
`campus-mcp`. ASP.NET Core uses HTTPS discovery and issuer signing keys.
Keep clocks synchronized because lifetime validation uses zero skew.

Missing or invalid credentials return 401. Outside the root group, a valid token without the exact
realm permission `campus:identity:read` in the multivalued `realm_access.roles` claim returns 403. The
`campus_whoami` tool returns JSON with the validated `sub`, `azp` and
`scope`. The optional institution argument selects an affiliation. See
[resolution and offline registration](../../../docs/CAMPUS-PARTICIPATION.md).
Without an institution, `campus_capabilities` lists transport tools and makes
no authority claim. With an institution it asks the workflow owner for the
caller's current capabilities.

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
checks initialization, notifications, tool discovery and the three unscoped calls.

## Institutional operations

Configure `Campus__WorkflowEndpoint` with the trusted Admin HTTPS origin.
Use an internal HTTP/2 route with a trusted certificate and no redirects.
This is a bearer destination. Keep it under deployment control. The original
access token must have both `campus-mcp` and `campus-governance` audiences.
No token, actor override, endpoint or delegation is accepted as a tool argument.
Missing configuration leaves identity calls working and scoped calls unavailable.

With the standard deployment keys, use these read-only tool arguments.

| Tool | Arguments |
| --- | --- |
| campus_capabilities | `{"institution":"governance"}` |
| campus_query | `{"institution":"governance","capability":"governance.councils"}` |
| campus_capabilities | `{"institution":"external-relations"}` |
| campus_query | `{"institution":"external-relations","capability":"federation.actions"}` |

Discovery returns `result.Version` and `result.capabilities`. Use the exact
`Definition.Name`, institution and target from this response. Only currently
authorized operations appear. Query results contain `Version` and `data`.
For an explicitly approved change, `campus_execute` accepts institution,
capability and a command object matching the advertised Input. Use a listed Id
(the zero UUID for creation), the exact Action and the discovered Version.
Principal denotes the target of an appointment change, never the caller.
The result includes the new version and Target.

Check for an `error` field before consuming `result`. Both carry a top-level
`correlation` UUID. PermissionDenied covers inaccessible targets and actions.
FailedPrecondition indicates a conflict. InvalidArgument indicates malformed input.
After a timeout or lost response, inspect state before doing anything further.
Correlation identifies a call and gives no replay guarantee.

The wire contract in workflow.proto matches Admin's Workflow/workflow.proto.
Compare both files before release. Keep the bridge's fixed public HTTPS route.
Only the gateway-to-owner hop uses gRPC.

## Institution owner routing

Set `Campus__WorkflowOwners__<institution-id>` to a trusted HTTPS gRPC origin to route all three operations for that exact institution. For the World Forge pilot use `Campus__WorkflowOwners__world-forge` with the full Campus Web gRPC origin. Unmapped institutions continue to use `Campus__WorkflowEndpoint`. Only deployment configuration can choose an origin. The original bearer token goes to that owner, so verify the origin, trust chain and token audiences before enabling it. There is no fallback after an owner error. The owner discovers its own mounted capabilities and enforces authorization on every call.

## Campus entry migration

The Keycloak root group satisfies the MCP entry check without either
realm permission. Map full group paths into the signed access token.
The existing group values `/forge-admins` and `forge-admins` are accepted
exactly. Realm roles with those names grant no exception. Keep all
credential checks and the downstream owner's operation authorization.
Refresh credentials when membership changes.

`Campus__RequireMemberRole=true` additionally requires the exact effective
`campus-member` realm role on ordinary MCP requests. The default is off.
Retain `campus:identity:read`, the existing audience and individual tool
checks. Verify both roles in fresh tokens and coordinate activation with
the Web host's matching setting (see Web docs/MODULE-QUERIES.md).

Before enforcing membership, enable `Campus__CompareMemberRole=true` to
warn under Campus.Entry when callers with the identity permission lack the
entry role. This defaults off and leaves the authorization result unchanged.
The comparison message contains no subject, token or tool arguments.
