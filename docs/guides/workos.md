# WorkOS Connect and Workable

Use [Workable.WorkOS](../../packages/core/Workable.WorkOS) in an ASP.NET Core API that accepts user access tokens. Each deployment trusts one issuer and one organization. Workable systems still group operations. The application owns workspace membership, data access and any further authorization.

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
- The actor is `sub`. Workable groups and reconstructed `roles` claims are the intersection of token scopes and current organization permissions. A grant in either source alone is insufficient. `PermissionCacheSeconds` defaults to zero. Values from 1 to 300 trade fewer directory calls for a possible revocation delay of that many seconds. There is no background refresh.
- `Destinations` defaults to empty. Each named destination has a precise resource and explicit scope list. On an authenticated request obtain `http.Features.Get<WorkOSSession>()`. Its `Identity` contains issuer, organization, user, original client and latest acting client. Call `await session.Exchange("search", resource, actorId, cancellationToken)` with a trusted configured endpoint and the Workable actor. The adapter checks subject, expiry and resource before requesting a delegated token. Send it only to that resource with redirects disabled. Keep the session and bearer in memory for this request. Reauthorize resumed work with a new request and compare provenance before invoking tools.

## Offline development

[Workable.WorkOS.Development](../../apps/tools/Workable.WorkOS.Development) is a separate executable. Run in Development with trusted localhost HTTPS, no Kestrel endpoint overrides, and synthetic data. The tool binds to `https://localhost:{Port}` (default 7273). It rejects other hosts.

| Mode | Configuration | Behavior |
| --- | --- | --- |
| Simulator | `Organization`, `ApiKey`, `Directory` JSON path and `Clients:{id}` with `Secret`, `Resource`, `Redirect`, `Scopes` and `Targets` | Local user chooser, single-use authorization codes, PKCE, discovery, ephemeral RSA signing, delegated exchange and directory reads |
| Studio | `Port`, `Authority`, `ClientId`, `ClientSecret`, `Scopes` separated by spaces, `Resource`, HTTPS `Api` and loopback `Web`. Optional `Home` and `ApiOnly` | Server-side OAuth client, `/auth/login`, `/auth/callback` and same-origin `POST /auth/logout`. The browser receives an opaque secure HTTP-only cookie. Only the API receives the access token. |

Example directory file

```json
{"Users":{"alice":{"Name":"Alice","Role":"reader","Disabled":false}},"Roles":{"reader":["catalog.read"]}}
```

Directory changes apply on fresh reads. Restarting loses codes, keys and sessions. Sign in again after expiry. Anyone with local access can select a simulated identity. This tool covers the protocol subset used in development. It cannot prove real Connect configuration, customer SSO, refresh, revocation events or production readiness.

Run `dotnet test tests/Workable.WorkOS.Tests` for [adapter and protocol tests](../../tests/Workable.WorkOS.Tests). See also [MCP](../adapters/mcp.md) and [registration](registration.md).
