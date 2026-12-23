# Agentic Institutional Participation (AIP)

Status: Proposed roadmap. Implementation and integration feasibility remain unverified.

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
