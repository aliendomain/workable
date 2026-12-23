using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Workable;

internal sealed class Permissions(ConnectOptions options, IHttpClientFactory factory, IMemoryCache cache) : IWorkOSPermissionCache
{
    private readonly ConcurrentDictionary<(long Version,string Org,string User),Lazy<Task<string[]>>> pending = new();
    private long generation;

    public void Invalidate() => Interlocked.Increment(ref generation);
    internal Task<string[]> For(string subject, CancellationToken token) => For(options.Organization!,subject,token);
    internal async Task<string[]> For(string organization,string subject,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (Volatile.Read(ref generation),organization,subject);
        var cacheKey = (options.Authority,key);
        if (cache.TryGetValue<string[]>(cacheKey,out var cached))
        {
            WorkOSDiagnostics.Report("permission","hit");
            return cached!;
        }
        var item = pending.GetOrAdd(key,_=> new Lazy<Task<string[]>>(Load));
        var result = await item.Value.WaitAsync(token);
        if (key.Item1!=Volatile.Read(ref generation)) throw new UnauthorizedAccessException();
        return result;

        async Task<string[]> Load()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
            try
            {
                var values = await ReadGrants(organization,subject,deadline.Token);
                if (options.PermissionCacheSeconds>0)
                    cache.Set(cacheKey,values,TimeSpan.FromSeconds(options.PermissionCacheSeconds));
                return values;
            }
            finally { pending.TryRemove(key,out _); }
        }
    }

    private async Task<string[]> ReadGrants(string organization,string subject,CancellationToken token)
    {
        using var client = factory.CreateClient("workos-connect");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        var org = Uri.EscapeDataString(organization);
        var url = $"{options.Api}/user_management/organization_memberships?user_id={Uri.EscapeDataString(subject)}&organization_id={org}";
        var membership = (await Read(url)).GetProperty("data").EnumerateArray().Single();
        if (membership.GetProperty("user_id").GetString() != subject ||
            membership.GetProperty("organization_id").GetString() != organization ||
            membership.GetProperty("status").GetString() != "active")
        {
            WorkOSDiagnostics.Report("permission","inactive_or_mismatch");
            throw new UnauthorizedAccessException();
        }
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
        return permissions.ToArray();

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
    private readonly SemaphoreSlim exchangeGate = new(1,1);
    private readonly Dictionary<string,(string Token,DateTime Until)> issued = new();
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private DateTime Now => Clock.GetUtcNow().UtcDateTime;
    internal string[]? Scopes { get; init; }
    public string ActorId => options.Actor(Identity);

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
        if (target.Resource != resource || ActorId != actor || Identity.IsMachine ||
            expires <= Now || (Scopes != null && target.Scopes.Except(Scopes).Any()))
            throw new UnauthorizedAccessException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, cancellationToken);
        await exchangeGate.WaitAsync(linked.Token);
        try
        {
            if (expires <= Now) throw new UnauthorizedAccessException();
            if (issued.TryGetValue(destination,out var previous) && previous.Until > Now.AddSeconds(5))
            {
                WorkOSDiagnostics.Report("exchange","hit");
                return previous.Token;
            }
            var start = Now;
            var data = await Request(target,resource,linked.Token);
            // The inbound grant can expire while the provider is processing the exchange.
            if (expires <= Now) throw new UnauthorizedAccessException();
            var value = data.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException();
            if (data.TryGetProperty("scope",out var granted) &&
                !target.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(granted.GetString()!.Split(' ')))
                throw new UnauthorizedAccessException();
            if (data.TryGetProperty("expires_in",out var ttl))
            {
                var until=start.AddSeconds(ttl.GetInt32());
                if (until <= Now) throw new UnauthorizedAccessException();
                issued[destination]=(value,until < expires ? until : expires);
            }
            return value;
        }
        finally { exchangeGate.Release(); }
    }

    private async Task<JsonElement> Request(Destination target,string resource,CancellationToken cancellation)
    {
        using var client = clients.CreateClient("workos-connect");
        using var body = new FormUrlEncodedContent(new Dictionary<string,string>
        {
            ["client_id"] = options.ClientId, ["client_secret"] = options.ClientSecret,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["subject_token"] = token, ["resource"] = resource, ["scope"] = string.Join(' ',target.Scopes)
        });
        using var response = await client.PostAsync(options.Authority+"/oauth2/token",body,cancellation);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellation);
    }
}
