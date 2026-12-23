# Agentic Institutional Participation (AIP)

Status: Proposed roadmap. An anonymous transport prototype is available. Authenticated integration remains unverified.

## Objective

Enable Athena and other artificial participants to contribute to Campus workflows through authenticated, authorized and auditable domain operations, preserving institutional sovereignty and provider independence.

## Architecture

ChatGPT and other agents connect through a separately deployable Campus MCP gateway. Keycloak establishes authentication; Campus application services enforce capability authorization and Governance mandates. The gateway adapts protocol and propagates request context, but owns neither institutional state nor domain logic. SentinelX remains the separate infrastructure and engineering interface.

## Roadmap

### Iteration 0 — Integration feasibility

- Verify current private MCP integration requirements, OAuth flows and client registration support.
- Validate Keycloak compatibility and deploy a minimal authenticated MCP endpoint.
- Connect ChatGPT and invoke a harmless authenticated operation.

Acceptance: an authenticated operation succeeds against Forge-controlled infrastructure. This is the go/no-go gate before substantial implementation.

#### Iteration 0.1 — Disposable anonymous probe

The standalone [.NET 10 project](../src/Tools/Aetheric.Campus.Mcp) uses the official C# SDK and stateless Streamable HTTP at `http://127.0.0.1:5185/mcp`. It exposes three argument-free tools. `campus_ping` returns `pong`, `campus_capabilities` lists those three tools and `campus_whoami` always returns `anonymous`. No tool reads credentials, contacts Campus or persists data. This checks transport feasibility only. The authenticated Iteration 0 gate remains open.

From the repository root, start the server with `dotnet run -c Release --project src/Tools/Aetheric.Campus.Mcp`. Leave URL overrides unset. Once listening, run the following from another terminal with Python 3.9 or later.

```sh
python3 src/Tools/Aetheric.Campus.Mcp/smoke.py
```

The script checks rejection of unexpected Host and Origin headers, initializes MCP, sends the initialized notification, verifies the exact tool list and calls each tool. The probe rejects all requests carrying Origin, so use a non-browser client. Stop the server with Ctrl+C before testing the container.

For a disposable deployment, use a single-user test host with no untrusted containers, institutional network access, credentials or data. Build and run from the repository root.

```sh
docker build -t campus-mcp:probe src/Tools/Aetheric.Campus.Mcp
docker run --rm --read-only --cap-drop ALL --security-opt no-new-privileges \
  -p 127.0.0.1:5185:5185 campus-mcp:probe --urls http://0.0.0.0:5185
```

The wildcard listener is confined to the container network namespace for Docker port forwarding. Keep the host mapping on loopback. Do not use host networking, shared application networks, mounts, tunnels or public ingress. Repeat the smoke test, then press Ctrl+C to remove the container. Remove the local image with `docker image rm campus-mcp:probe` when finished.

#### Next experiment — Authenticated ping

1. Verify private client connectivity, redirect URIs, registration options and OAuth discovery against an isolated test issuer before changing Keycloak. Plan a private HTTPS resource with protected resource metadata and a bearer challenge pointing to it. Evaluate authorization code with PKCE for delegated access. Test independent software identities separately.
2. Require authentication on the entire MCP route, including discovery of tools. Validate access token signature, issuer, Campus resource audience and lifetime. Reject missing or invalid tokens with HTTP 401 and insufficient scope with HTTP 403. Start with only `campus.ping` scope and `campus_ping`. Test expired and wrong-audience tokens and missing scope before accepting a successful call.
3. Derive principal and client from validated claims. Keep the operator, sponsor and mandate distinct. Pass attribution to Campus for capability checks before adding domain operations. Record correlation ID, principal, client, tool and decision without tokens. Require a successful attributable ping from the intended client to close Iteration 0.

### Iteration I — Institutional identity

Define principal (authenticated identity), participant (recognized institutional actor), operator (human or software exercising a capability), sponsor (authorizing party), mandate (scope of institutional authority), and session (interaction context). Support independently authenticated agents and human-delegated access without conflating the two.

Acceptance: Campus identifies who authenticated, who performed the operation, and under whose authority it occurred.

### Iteration II — Campus MCP gateway

Implement a separately deployable adapter to existing application contracts, token validation, request attribution and structured errors. Proposed initial tools: `campus.whoami`, `campus.capabilities`, `campus.authority`, `campus.health`.

Acceptance: an authenticated agent discovers identity and permitted capabilities without privileged infrastructure access.

### Iteration III — Institutional discovery

Expose read-only External Relations operations: `subjects.search`, `subjects.get`, `observations.list`, `interests.list`, `outreach.list`, `engagements.list`. Tool names are provisional and must follow existing domain contracts.

Acceptance: Athena conducts an informed research session using live institutional records.

### Iteration IV — Controlled participation

Introduce narrowly scoped writes: `observations.record`, `interests.propose`, `outreach.draft`, `outreach.revise`, `engagements.journal.append`. Preserve aggregate invariants, attribution and provenance; use proposals or drafts pending approval where appropriate. No external communications, commitments or independent mandate issuance.

Acceptance: Athena makes a persistent institutional contribution reviewable in Campus.

### Iteration V — Governance integration

Enforce contextual authority in application services, not solely in the gateway. Support scoped mandates, temporal restrictions, revocation and approval checkpoints. Evaluate principal, participant, capability, mandate and domain constraints; permit, require approval or deny, with attributable audit records. Baseline authorization applies from the first authenticated operation; this iteration extends it to contextual delegation.

Acceptance: agent authority can be granted, restricted or revoked without modifying the agent or integration.

### Iteration VI — Delegated workflows

Define persistent assignments containing objectives, deliverables, assigned participant, mandate, permitted capabilities and resources, approval checkpoints, completion criteria and outcomes. Campus owns work state across sessions. Autonomous background execution requires a separate suitable runtime or scheduler; MCP alone does not provide it.

Acceptance: an assignment can be initiated, worked across sessions and completed with a coherent institutional record.

## Principles

- Institutional sovereignty and provider independence.
- Semantic domain operations rather than arbitrary database mutations.
- Explicit authority distinct from capability access and authentication.
- Attributable human delegation and approval; durable provenance.
- Independent revocation of access and authority.
- Separation of infrastructure administration from institutional participation.

## First end-to-end demonstration

Investigate a university as a prospective collaborator: retrieve its subject record, research new information, record sourced observations and prepare a proposed institutional interest for human review in Campus. No manual copying, direct database access or shell-based credential handling.

## Planning envelope and open decisions

Indicative six-week envelope: feasibility and identity in week one, gateway in week two, discovery in week three, controlled participation in week four, governance in week five and delegation in week six. This is not a delivery commitment.

Gateway language, final repository placement, OAuth configuration and agent identity representation remain open pending feasibility and review of existing Runtime contracts. ChatGPT private MCP and Keycloak compatibility is the primary unresolved dependency. AIP is a provisional initiative name.
