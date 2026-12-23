# WorkOS Connect and Workable

Use [Workable.WorkOS](../../packages/core/Workable.WorkOS) in an ASP.NET Core API that accepts user access tokens. Each deployment trusts one issuer and either a single organization or an explicit organization allowlist. Workable systems still group operations. The application owns workspace membership, data access and any further authorization.

```csharp
builder.Services.AddWorkableWorkOS(builder.Configuration.GetSection("WorkOS"), builder.Environment);
builder.Services.AddAuthorization();
// Register your Workable system with RequireAuthorization() and explicit work grants.
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
// Map protected endpoints with RequireAuthorization().
```

## Settings

Provide the following structure through ASP.NET Core configuration. Inject `WorkOS__ClientSecret` and `WorkOS__ApiKey` separately on the server. Never put real secrets in source, work inputs, URLs or browser bundles.

```json
{
  "WorkOS": {
    "Authority": "https://login.example.invalid",
    "Organization": "org_example",
    "ClientId": "client_service",
    "PermissionCacheSeconds": 0,
    "TimeoutSeconds": 10,
    "MaxConcurrency": 32,
    "MaxDepth": 4,
    "Audiences": [
      { "Resource": "https://service.example.invalid/api", "Clients": ["client_service", "client_app>client_app"] }
    ],
    "Destinations": {
      "search": { "Resource": "https://catalog.example.invalid/workable/mcp", "Scopes": ["catalog.read"] }
    }
  }
}
```

- `Authority` is the exact HTTPS issuer origin without a trailing slash. Loopback issuers require Development. Discovery supplies signing keys. The bearer scheme validates RS256, signature and lifetime with zero clock skew. Use a single nonempty value for each of `iss`, `aud`, `sub`, `org_id`, `client_id`, `sid` and `scope`.
- Give each audience a distinct non-overlapping path prefix. Exactly one prefix must match the request path, and the whole resource must equal the audience. Use HTTPS without query, fragment or user information. `Clients` lists complete allowed chains. Start with the original client ID, then append each exchanger in chronological order separated by `>`. The newest exchanger is the outer `act.sub`. A client exchanging its own user's initial token appears twice.
- The adapter checks one active membership for the user and organization through `/user_management/organization_memberships`. It reads the permissions of each assigned role through `/authorization/organizations/{organization}/roles/{slug}`. Grant the management key those reads. A remote issuer uses `https://api.workos.com` for these calls. The simulator serves them locally. Lookup failure denies access.
- For `Organization` the user actor is `sub`. Workable groups and reconstructed `roles` claims are the intersection of token scopes and current organization permissions. A grant in either source alone is insufficient. `PermissionCacheSeconds` defaults to zero. Values from 1 to 300 trade fewer directory calls for a possible revocation delay of that many seconds. There is no background refresh.
- `Destinations` defaults to empty. Each named destination has a precise resource and explicit scope list. On an authenticated request obtain `http.Features.Get<WorkOSSession>()`. Its `Identity` contains issuer, organization, user, original client, latest acting client, full delegation chain for exchanged tokens and a machine flag. Call `await session.Exchange("search", resource, actorId, cancellationToken)` with a trusted configured endpoint and the Workable actor. The adapter checks subject, expiry and resource before requesting a delegated token. Send it only to that resource with redirects disabled. Keep the session and bearer in memory for this request. Reauthorize resumed work with a new request and compare provenance before invoking tools.

## Identity boundaries

For a hosted service, replace `Organization` with `"Organizations": ["org_one", "org_two"]`. Set exactly one form. Multi-organization actors are `user:<org_id>:<sub>`. Treat switching modes as an actor ID migration. The adapter rejects colons in subject and organization identifiers. Select the organization from verified `http.Features.Get<WorkOSContext>()`. It carries the identity, actor ID and effective permissions. Enforce organization ownership on every application read, write and work grant. The same permission name in two organizations has the same group spelling. Simply enabling an allowlist does not isolate application data.

Machine access is opt-in. Add this property inside the server's WorkOS settings for a dedicated service client.

```json
"Machines": {
  "client_batch": {
    "Organization": "org_example",
    "Audience": "client_environment",
    "Path": "/jobs",
    "Scopes": ["jobs.submit"]
  }
}
```

A machine must have matching issuer, organization, audience and request path, identical `sub` and `client_id`, no `sid` or `act`, and a configured client entry. The actor is `service:<org_id>:<client_id>`. Service groups come from the intersection of token scopes and that binding. There is no user directory lookup or user delegation for a machine. Provision the service credential at the caller. The API only validates the resulting token.

## Outbound calls and durable work

```csharp
builder.Services.AddHttpClient("search")
    .RemoveAllLoggers()
    .AddWorkableDelegation("search");
```

Send an absolute URL at or below the configured resource path. The handler checks the destination before attaching a token and disables cookies and redirects. Do not replace its primary handler. Use separate clients per destination. Each exchange requires the requested scopes to be present in the incoming grant. If that grant expires while waiting for another exchange or a provider response, the adapter denies the request and discards any late result. The target must independently verify its own current permissions. The issuer's returned scopes, when present, must match. Within one session repeated exchanges for the same destination reuse a token with more than five seconds remaining, bounded by the inbound expiry. Tokens without an expiry interval are never cached. `MaxDepth` limits nested actors to 4 by default (1–16).

Persist only trusted provenance, never a bearer, refresh token, session or HTTP context. Approval, retry, restart and resume must recheck current grants and compare the original identity including organization, client chain and actor type. An approval decision grants no additional downstream scopes. A disconnected worker must wait for a newly authorized request or use a separately authorized service identity under an explicit application policy.

## Availability and observability

Concurrent directory reads share one in-flight lookup per organization and subject. Cancelling one waiter does not cancel the shared lookup. Inject `IWorkOSPermissionCache` and call `Invalidate()` after a trusted membership change to invalidate the local cache and reject stale in-flight results. Other processes must receive their own invalidation. Keep the default zero TTL for sensitive workloads.

`TimeoutSeconds` defaults to 10 (1–120) and `MaxConcurrency` to 32 (1–1024) for the shared directory and exchange HTTP client. Saturation fails immediately. Timeouts, provider errors and 429 responses never cause a stale permission fallback or automatic replay of token exchanges. A failed authentication yields 401. A valid identity that fails a required authorization policy yields 403. A consumer controls how outbound exchange failures are exposed.

Subscribe to the `Workable.WorkOS` meter and activity source. `workos.events` counts results and `workos.duration` measures provider HTTP handler time in milliseconds. Tags use operation and outcome, including hits, invalid or expired tokens, capacity, rate limiting and unavailability. Keep bearer values, request bodies, query strings and user identifiers out of telemetry. See the [local benchmark](../../apps/tools/Workable.PerformanceHarness/README.md#workos-connect).

## Offline development

[Workable.WorkOS.Development](../../apps/tools/Workable.WorkOS.Development) is a separate .NET tool. Follow [local packaging](releasing.md) to install it. Use `workos-dev --version` or `workos-dev start --config <absolute-json-path>`. The latter sets Development and accepts `WORKOS_DEV_` environment overrides. The default launcher also accepts normal ASP.NET configuration with Development explicitly selected. Use trusted localhost HTTPS, no Kestrel endpoint overrides and only synthetic identities. The tool binds to `https://localhost:{Port}` (default 7273) and rejects other hosts.

| Mode | Configuration | Behavior |
| --- | --- | --- |
| Simulator | `Organization`, `ApiKey`, `Directory` JSON path and `Clients:{id}` with `Secret`, `Resource`, loopback `Redirect`, `Scopes`, optional exchange `Targets` and optional `MachineAudience`. Optional simulator settings `EnvironmentClientId`, `RotateRefreshTokens` | User chooser, S256 PKCE, discovery, ephemeral signing keys, directory reads, exchange, refresh and revocation. A machine client uses client credentials. |
| Studio | `Port`, `Authority`, `ClientId`, `ClientSecret`, space-separated `Scopes`, `Resource`, loopback HTTPS `Api` and loopback `Web`. Optional `Home`, `ApiOnly`, `Admin`, `VerifyRefresh` | Server-side OAuth client with `/auth/login`, `/auth/callback` and same-origin `POST /auth/logout`. Admin mode also maps the Workable proxy and admin logout. |

Example directory file

```json
{"Users":{"alice":{"Name":"Alice","Role":"reader","Disabled":false,"Organizations":["org_example"]}},"Roles":{"reader":["catalog.read"]}}
```

Directory changes apply on fresh reads. Visit `/dev` on the simulator to inspect synthetic assignments. Controls simulate 500 ms delay, 429, 503, five-second token lifetime, key rotation or clearing outstanding grants. Reset clears delay, error and lifetime overrides. `TokenSeconds` defaults to 1800. Keys, grants and sessions are memory-only. Anyone with local access can select a simulated user. Keep this tool off shared networks.

In admin mode the gateway forwards `Mcp-Session-Id` and `MCP-Protocol-Version` between client and server only for `/workable/mcp` and its `/api/workable/mcp` alias. Use the returned session ID and negotiated version for follow-up requests. The gateway supplies its own bearer for each protected request. Other routes receive neither MCP header.

### Browser grants and resource audiences

Set `Resource` to the receiving API's exact identifier. The gateway sends it as `resource` on authorization, code redemption **and every refresh**. A later on-behalf-of exchange uses its own destination. The MCP resource identifies the protected tool server. Its URL in WorkOS does not install tools, upload tool definitions or grant access to them.

In Staging, omitting the resource on either browser token request returned HTTP 200 with the environment client ID as `aud`, even after authorization included a resource. An API expecting its own resource must reject that token. Keep the audience check strict. In the simulator the fallback is `EnvironmentClientId` (default `client_development`). A conflicting explicit browser resource fails. Machine audiences and exchange allowlists are independent.

The gateway requests `offline_access`. The browser receives an opaque secure HTTP-only cookie. Server sessions last up to eight hours. When a refresh token is present the next request within 15 seconds of expiry refreshes under a session lock. A rejected refresh requires login. Logout removes the local session and requests revocation of the refresh token. A previously issued access token may remain valid until expiry. API requests and delegated work have no independent background refresh.

[WorkOS Connect refresh grants](https://workos.com/docs/reference/workos-connect/token#refresh-token-grant) normally reuse the handle for confidential clients. The gateway saves a replacement when supplied and keeps the existing handle when omitted. Our two confidential Staging clients returned the same handle on immediate refresh. The simulator authenticates the client before selecting a token grant. Authorization codes and refresh handles have separate keys. Delegated tokens cannot issue browser refresh grants. The simulator defaults to reuse and keeps a local eight-hour grant lifetime. Set `RotateRefreshTokens` to `true` to exercise single-use handles and rejection of replay. The simulator's time limit is a local development choice.

## Verification

Run `dotnet test tests/Workable.WorkOS.Tests` for [protocol and authorization tests](../../tests/Workable.WorkOS.Tests). Follow the [SampleHost guide](../../apps/samples/Workable.SampleHost/README.md#workos-admin-demo) for the browser test. See also [MCP](../adapters/mcp.md) and [registration](registration.md).

For an explicit development integration check, enable `VerifyRefresh` on a Studio gateway (default false). The callback requires the expected audience before and after an immediate refresh, then stores the refreshed session. A missing or rejected refresh grant or a different audience prevents sign-in. The decoded audience is a test assertion only. Complete the check by making an authorized API call so the API verifies the signature, claims and current grants. Turn the switch off for ordinary use. Automated tests use local fakes and do not require a WorkOS account.

Before production, verify a synthetic organization in WorkOS Staging. Use a dedicated `.test` domain with a preconfigured password for this check. The [Test SSO organization](https://workos.com/docs/sso/test-sso) uses `example.com`, which can route a sign-in into an unexpected profile or organization. WorkOS [drops outbound email](https://workos.com/docs/email) to `.test`. Compare the issuer's [claims](https://workos.com/docs/authkit/connect/token-claims), directory role permissions, resource audiences, nested [token exchanges](https://workos.com/docs/reference/workos-connect/token/token-exchange-grant), [refresh](https://workos.com/docs/reference/workos-connect/token#refresh-token-grant) and [revocation](https://workos.com/docs/reference/workos-connect/revocation) against the configured bindings. Exercise a denied role, removed membership and a machine token. The local simulator cannot establish provider interoperability, SSO or revocation propagation.
