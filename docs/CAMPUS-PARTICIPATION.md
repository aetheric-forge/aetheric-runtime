# Campus participation

## Resolution contract

A trusted adapter validates authentication before calling `ICampusIdentity.ResolveAsync`.
The MCP policy requires the effective realm role `campus:identity:read`. For identity lookup only the optional
`institution` argument comes from tool input. The validated issuer and single
subject form an exact, case-sensitive key. Runtime IdentitySubject trims
identifiers, so Campus keeps the external pair intact alongside the durable
principal. Identity lookup keeps client, correlation and session identifiers in request memory. Successful workflow commands retain client and correlation in the institutional audit.
The register uses Runtime IdentityState and deployment InstitutionId strings.

| resolution | Meaning |
| --- | --- |
| InvalidIdentity | Missing or ambiguous subject, or missing issuer |
| UnknownPrincipal | No binding, including an unconfigured prototype |
| InactivePrincipal | Bound principal suspended or retired |
| NoParticipation | No matching affiliation |
| InstitutionRequired | Multiple affiliations, including inactive records, and no selection |
| InactiveParticipant | Matching affiliation suspended or retired |
| Active | Both active, participation context available |

Only Active yields a ParticipationContext. Campus returns registration metadata
internally. MCP projects the caller's claims, resolution, principal ID and state,
and matching participant ID, institution, classification, state and relationship
IDs. It excludes other participants' profiles, other bindings and audit records.
For scoped calls the [MCP gateway](../src/Tools/Aetheric.Campus.Mcp/README.md)
forwards the validated bearer to the institutional workflow host. The host
resolves the identity independently and checks active affiliation, exact realm
permissions and current controls. Neither sponsorship nor an operator link
authorizes impersonation or a proxy ballot.


## Aggregate and storage

One register per environment enforces unique principal and participant GUIDs
within their respective sets, one owner per external pair, and one affiliation
per principal and institution. Multiple bindings can survive credential changes.
Participant classification initially follows principal kind. Human and service
participants can be admitted without sponsors. Agents require a sponsor and
can have an operator. Each assignment must reference another active participant
with an active principal in the same institution. They may fill both roles.
Later suspension or retirement preserves those links without cascading changes.
Review ongoing sponsor eligibility and reassignment policy with Governance.

Principals and participants start Active, can move between Active and Suspended,
and can enter terminal Retired from either. No ordinary operation deletes history.
Use actions principalState or participantState with Id and State, or assign with
Id, Sponsor and Operator to replace both relationships. Supply explicit nulls
where appropriate. Retired participants cannot be reassigned.

The offline writer links provisioning FileStorage for private file creation,
exclusive locking, flush and atomic rename. Version 1 participation.json stores
ordered accepted changes with UTC timestamp and OS administrator. Revision is
the entry count. Writers check it under lock and replay the entire proposed
batch before replacement. Readers replay one complete snapshot per request.
Configured missing or invalid state fails the call. No automatic registration,
outbound events, bearer tokens or client secrets are required. Keep backups
and restrict access to the journal and input files as sensitive identity data.

This local single-host design assumes trusted administrators and reliable
filesystem locks. History is editable by filesystem owners. Full replay and
rewrite suit a small pilot. Review a shared transactional store, tamper-resistant
audit, binding revocation and institution catalog validation before scaling.

## Offline Athena registration

Council currently exposes membership without a participation administration
decision API. Limit write access to authorized administrators using individual
OS accounts on an isolated host. Give the MCP host a read-only directory mount
with its runtime UID able to read the owner-only file. Mount the directory so
atomic replacements become visible. Never install the writer in the gateway.
Use a separate directory per environment and verify the institution against
deployment records before admission.

The following synthetic batch illustrates a new register with a human sponsor
who also operates the agent. Save it as changes.json in a private directory.
For an existing register omit the first two changes and use the approved
sponsor and operator participant IDs. Generate fresh GUIDs for new records,
substitute the exact institution ID throughout, and explicitly select both
relationships. For Athena use the verified service-account subject of
`campus-agent-athena` from an authorized issuer administrator and the issuer
`https://sso.aethericforge.ca/realms/int.aethericforge.ca`. Never substitute
the client ID, username, token or secret. No Keycloak change is needed.

```json
[
  {"action":"principal","Id":"11111111-1111-4111-8111-111111111111","Kind":"Human"},
  {"action":"admit","Id":"22222222-2222-4222-8222-222222222222","PrincipalId":"11111111-1111-4111-8111-111111111111","Institution":"example","DisplayName":"Sponsor","Description":"","Sponsor":null,"Operator":null},
  {"action":"principal","Id":"33333333-3333-4333-8333-333333333333","Kind":"Agentic"},
  {"action":"bind","PrincipalId":"33333333-3333-4333-8333-333333333333","Identity":{"Issuer":"https://issuer.example","Subject":"synthetic-subject"}},
  {"action":"admit","Id":"44444444-4444-4444-8444-444444444444","PrincipalId":"33333333-3333-4333-8333-333333333333","Institution":"example","DisplayName":"Athena","Description":"Campus agent","Sponsor":"22222222-2222-4222-8222-222222222222","Operator":"22222222-2222-4222-8222-222222222222"}
]
```

After the [targeted Release build and tests](../src/Tools/Aetheric.Campus.Mcp/README.md),
run from the repository root with a private absolute directory in CAMPUS_DIR.
Use revision zero only for initialization.

```sh
dotnet src/Tools/Aetheric.Campus.Admin/bin/Release/net10.0/Aetheric.Campus.Admin.dll "${CAMPUS_DIR:?}" 0 < changes.json
```

Record the printed revision for the next batch. On retry inspect Entries and
compare the intended IDs and bindings before proceeding. Duplicate registration
or a stale revision fails atomically. To bind an additional identity submit
only a bind action against the existing principal. Configure
`Campus__Journal` with the absolute reader path to participation.json.
Verify campus_whoami returns Active and the approved IDs in the target environment.
Keep the existing HTTPS issuer discovery, private loopback bridge and Host and
Origin restrictions. Build the image from repository root with
`docker build -f src/Tools/Aetheric.Campus.Mcp/Dockerfile -t campus-mcp .`.

## Admit an existing Campus agent to another office

On the journal host, prepare a private admission.json with verified identifiers.
Sponsor and optional Operator are active participant UUIDs in the target institution.
Generate a fresh participant UUID. Reuse the existing agent principal.

```json
{
  "PrincipalId": "<existing agent principal UUID>",
  "ParticipantId": "<fresh UUID>",
  "Institution": "external-relations",
  "DisplayName": "Athena",
  "Sponsor": "<approved External Relations participant UUID>",
  "Operator": null,
  "SyncedIdentity": null
}
```

```sh
dotnet src/Tools/Aetheric.Campus.Admin/bin/Release/net10.0/Aetheric.Campus.Admin.dll \
  "${CAMPUS_DIR:?}" "${EXPECTED_REVISION:?}" admit-agent < admission.json
```

Leave SyncedIdentity null for an existing binding. To add an identity already
synced from LDAP, provide an object with Issuer and Subject verified in Keycloak.
The administrator must verify ownership. The writer checks for collisions and
commits binding and admission together. It does not query LDAP or Keycloak.
Never match by name, email, LDAP DN or client ID. For later sync use bind alone.
Verify campus_whoami with an explicit institution. The MCP service account and
the synced user may have different subjects. Assign permissions separately.

## Institutional operation checks

Use `ICampusIdentity.ResolveParticipantAsync(authentication, institution, ct)` for actions open to human and agentic participants. Construct Authentication from the trusted adapter and supply the institution from the operation. A null context or failed lookup must deny the action. Check the action permission and resource scope separately. Use the returned principal for authorship and preserve the participant and authentication for audit. Resolve again on each operation.

Keep `ResolveAsync` for identity diagnostics such as campus_whoami, which must distinguish inactive, missing and ambiguous affiliations. Service principals may resolve for diagnostics but cannot pass the institutional operation check.
