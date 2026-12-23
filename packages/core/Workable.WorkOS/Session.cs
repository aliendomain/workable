using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Workable;

internal sealed class Permissions(ConnectOptions options, IHttpClientFactory factory, IMemoryCache cache)
{
    internal async Task<string[]> For(string subject, CancellationToken token)
    {
        var key = (options.Authority, options.Organization, subject);
        if (cache.TryGetValue<string[]>(key, out var value)) return value!;
        using var client = factory.CreateClient("workos-connect");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        var org = Uri.EscapeDataString(options.Organization);
        var url = $"{options.Api}/user_management/organization_memberships?user_id={Uri.EscapeDataString(subject)}&organization_id={org}";
        var membership = (await Read(url)).GetProperty("data").EnumerateArray().Single();
        if (membership.GetProperty("user_id").GetString() != subject ||
            membership.GetProperty("organization_id").GetString() != options.Organization ||
            membership.GetProperty("status").GetString() != "active") throw new UnauthorizedAccessException();
        var roles = membership.TryGetProperty("roles", out var many)
            ? many.EnumerateArray().ToArray() : [membership.GetProperty("role")];
        HashSet<string> permissions = new(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var slug = role.GetProperty("slug").GetString()!;
            if (string.IsNullOrWhiteSpace(slug) || slug is "." or "..") throw new InvalidDataException();
            var info = await Read($"{options.Api}/authorization/organizations/{org}/roles/{Uri.EscapeDataString(slug)}");
            permissions.UnionWith(info.GetProperty("permissions").Deserialize<string[]>()!);
        }
        var result = permissions.ToArray();
        if (options.PermissionCacheSeconds > 0) cache.Set(key, result, TimeSpan.FromSeconds(options.PermissionCacheSeconds));
        return result;

        async Task<JsonElement> Read(string uri)
        {
            using var response = await client.GetAsync(uri, token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(token);
        }
    }
}

/// <summary>A live request's delegation authority. Never place this object in work inputs or durable storage.</summary>
public sealed class WorkOSSession
{
    private readonly ConnectOptions options;
    private readonly IHttpClientFactory clients;
    private readonly string token;
    private readonly DateTime expires;
    private readonly CancellationToken aborted;

    internal WorkOSSession(WorkOSIdentity identity, ConnectOptions options, IHttpClientFactory clients, string token,
        DateTime expires, CancellationToken aborted)
    {
        Identity = identity;
        this.options = options;
        this.clients = clients;
        this.token = token;
        this.expires = expires;
        this.aborted = aborted;
    }

    /// <summary>Verified provenance without secrets.</summary>
    public WorkOSIdentity Identity { get; }

    /// <summary>Exchange only for an exact configured resource and actor. Returns a short-lived bearer for that resource.</summary>
    public async Task<string> Exchange(string destination, string resource, string actor, CancellationToken cancellationToken)
    {
        var target = options.Destinations[destination];
        if (target.Resource != resource || Identity.User != actor || expires <= DateTime.UtcNow)
            throw new UnauthorizedAccessException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, cancellationToken);
        using var client = clients.CreateClient("workos-connect");
        using var body = new FormUrlEncodedContent(new Dictionary<string,string>
        {
            ["client_id"] = options.ClientId, ["client_secret"] = options.ClientSecret,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["subject_token"] = token, ["resource"] = resource, ["scope"] = string.Join(' ',target.Scopes)
        });
        using var response = await client.PostAsync(options.Authority+"/oauth2/token",body,linked.Token);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(linked.Token);
        var result = data.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidDataException();
        return result;
    }
}
