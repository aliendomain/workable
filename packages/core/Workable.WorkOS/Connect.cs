using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Workable;

/// <summary>Verified provenance for one call. Client is the original application, ActingClient the latest exchanger.</summary>
public sealed record WorkOSIdentity(string Issuer, string Organization, string User, string Client, string ActingClient, string? Delegation = null, bool IsMachine = false);
internal sealed record Machine(string Organization, string Audience, string Path, string[] Scopes);

internal sealed record Audience(string Resource, string[] Clients);
internal sealed record Destination(string Resource, string[] Scopes);
internal sealed record ConnectOptions(string Authority, string? Organization, string ClientId, string ClientSecret,
    string ApiKey, Audience[] Audiences)
{
    // Allow configuration binding when only the organization allowlist is supplied.
    public ConnectOptions() : this("", null, "", "", "", []) { }
    public string[] Organizations { get; init; } = [];
    public Dictionary<string,Machine> Machines { get; init; } = [];
    public int MaxDepth { get; init; } = 4;
    public int TimeoutSeconds { get; init; } = 10;
    public int MaxConcurrency { get; init; } = 32;
    internal bool Accepts(string org) => Organization == org || Organizations.Contains(org, StringComparer.Ordinal);
    internal string Actor(WorkOSIdentity id) => id.IsMachine ? $"service:{id.Organization}:{id.Client}"
        : Organizations.Length > 0 ? $"user:{id.Organization}:{id.User}" : id.User;
    public Dictionary<string,Destination> Destinations { get; init; } = [];
    public int PermissionCacheSeconds { get; init; }
    internal string Api => new Uri(Authority).IsLoopback ? Authority : "https://api.workos.com";

    internal void Validate(bool development)
    {
        var issuer = Address(Authority);
        if (issuer.GetLeftPart(UriPartial.Authority) != Authority || issuer.IsLoopback && !development ||
            PermissionCacheSeconds is < 0 or > 300 || Audiences.Length == 0 ||
            MaxDepth is < 1 or > 16 || TimeoutSeconds is < 1 or > 120 || MaxConcurrency is < 1 or > 1024 ||
            (string.IsNullOrWhiteSpace(Organization) == (Organizations.Length == 0)) ||
            Organizations.Any(id => string.IsNullOrWhiteSpace(id) || id.Contains(':')) || Organization?.Contains(':') == true ||
            new[] { ClientId, ClientSecret, ApiKey }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Invalid WorkOS host configuration.");
        foreach (var (client,machine) in Machines)
        {
            if (!Accepts(machine.Organization) || string.IsNullOrWhiteSpace(client) || string.IsNullOrWhiteSpace(machine.Audience)
                || !machine.Path.StartsWith('/') || machine.Scopes.Length == 0 || machine.Scopes.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("Invalid WorkOS service binding.");
        }
        foreach (var (audience, chains) in Audiences)
        {
            Address(audience);
            if (chains.Length == 0 || chains.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("Provide allowed client chains.");
        }
        foreach (var dest in Destinations.Values)
        {
            Address(dest.Resource);
            if (dest.Scopes.Length == 0 || dest.Scopes.Any(s => string.IsNullOrWhiteSpace(s) || s.Any(char.IsWhiteSpace)))
                throw new InvalidOperationException("Provide explicit downstream scopes.");
        }
    }

    internal static Uri Address(string value)
    {
        var uri = new Uri(value, UriKind.Absolute);
        if (uri.Scheme != "https" || uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0)
            throw new InvalidOperationException("Use HTTPS without credentials, fragments or queries.");
        return uri;
    }
}

/// <summary>Opt-in ASP.NET Core bearer scheme and Workable group integration for a single WorkOS deployment.</summary>
public static class WorkOSRegistration
{
    /// <summary>Register Connect validation, current organization permissions, and named exchanges from the WorkOS section.</summary>
    public static IServiceCollection AddWorkableWorkOS(this IServiceCollection services, IConfiguration section, IHostEnvironment environment)
    {
        var options = section.Get<ConnectOptions>() ?? throw new InvalidOperationException("WorkOS configuration required.");
        options.Validate(environment.IsDevelopment());
        services.AddSingleton(options);
        services.AddHttpContextAccessor();
        services.AddSingleton<ProviderCapacity>();
        services.AddTransient<ProviderHandler>();
        services.AddSingleton<Permissions>();
        services.AddSingleton<IWorkOSPermissionCache>(sp=>sp.GetRequiredService<Permissions>());
        services.AddMemoryCache();
        services.AddHttpClient("workos-connect", c => {
            c.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
            c.MaxResponseContentBufferSize = 262144;
        }).AddHttpMessageHandler<ProviderHandler>().RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddAuthentication("Bearer").AddJwtBearer(o =>
        {
            o.Authority = options.Authority;
            o.MapInboundClaims = false;
            o.SaveToken = false;
            o.IncludeErrorDetails = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = options.Authority, ValidAudiences = options.Audiences.Select(x => x.Resource).Concat(options.Machines.Values.Select(x=>x.Audience)),
                IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = TimeSpan.Zero
            };
            o.Events.OnAuthenticationFailed = failure =>
            {
                WorkOSDiagnostics.Report("authentication",failure.Exception is SecurityTokenExpiredException ? "expired" : "invalid_token");
                return Task.CompletedTask;
            };
            o.Events.OnForbidden = _ =>
            {
                WorkOSDiagnostics.Report("authorization","forbidden");
                return Task.CompletedTask;
            };
            o.Events.OnTokenValidated = Authenticate;
        });
        services.AddWorkableAspNetCoreAuthorization(o =>
        {
            o.ActorIdClaimTypes = ["sub"];
            o.GroupClaimTypes = ["roles"];
            o.GroupClaimValueSeparators = [];
        });
        return services;
    }

    private static async Task Authenticate(TokenValidatedContext context)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var options = services.GetRequiredService<ConnectOptions>();
        try
        {
            var principal = context.Principal!;
            var identity = Verify(principal, options, http.Request.Path);
            var granted = identity.IsMachine ? options.Machines[identity.Client].Scopes
                : await services.GetRequiredService<Permissions>().For(identity.Organization,identity.User, http.RequestAborted);
            var groups = Required(principal, "scope").Split(' ').Intersect(granted, StringComparer.Ordinal).ToArray();
            // Never pass raw scopes, JWT roles, alternate identities or arbitrary group claims through.
            var claims = new ClaimsIdentity("Bearer");
            var actor = options.Actor(identity);
            claims.AddClaim(new("sub", actor));
            http.Features.Set(new WorkOSContext(identity,actor,Array.AsReadOnly(groups)));
            WorkOSDiagnostics.Report("authentication",identity.IsMachine ? "machine" : "user");
            foreach (var group in groups) claims.AddClaim(new("roles", group));
            context.Principal = new ClaimsPrincipal(claims);
            var bearer = http.Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();
            http.Features.Set(new WorkOSSession(identity, options, services.GetRequiredService<IHttpClientFactory>(),
                bearer, context.SecurityToken.ValidTo, http.RequestAborted) {Scopes=Required(principal,"scope").Split(' ')});
        }
        catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
        {
            WorkOSDiagnostics.Report("authentication","rejected");
            context.Fail("Invalid WorkOS identity or permissions.");
        }
    }

    internal static WorkOSIdentity Verify(ClaimsPrincipal user, ConnectOptions options, PathString path)
    {
        var org = Required(user, "org_id");
        var subject = Required(user, "sub");
        var client = Required(user, "client_id");
        var audience = Required(user, "aud");
        if (subject.Contains(':') || Required(user, "iss") != options.Authority || !options.Accepts(org))
            throw Deny("issuer_or_organization");
        if (!user.HasClaim(c => c.Type == "sid"))
        {
            if (subject != client || !options.Machines.TryGetValue(client,out var machine) ||
                machine.Organization != org || audience != machine.Audience ||
                !path.StartsWithSegments(machine.Path) || user.HasClaim(c=>c.Type=="act"))
                throw Deny("machine");
            return new(options.Authority,org,subject,client,client,IsMachine:true);
        }
        _ = Required(user,"sid");
        // A separate resource for the built-in MCP endpoint must never authorize ordinary HTTP calls.
        var selected = options.Audiences.Single(a => path.StartsWithSegments(
            new PathString(new Uri(a.Resource).AbsolutePath.TrimEnd('/'))));
        if (selected.Resource != audience) throw Deny("audience");
        var allowed = selected.Clients;
        List<string> chain = [client];
        if (user.FindAll("act").SingleOrDefault() is { } actor)
        {
            var current = JsonSerializer.Deserialize<JsonElement>(actor.Value);
            do
            {
                var id = current.GetProperty("sub").GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Contains('>')) throw new UnauthorizedAccessException();
                if (chain.Count > options.MaxDepth) throw Deny("depth");
                chain.Insert(1, id);
            } while (current.TryGetProperty("act", out current));
        }
        if (client.Contains('>') || !allowed.Contains(string.Join('>', chain), StringComparer.Ordinal))
            throw Deny("client");
        return new(options.Authority, org, subject, client, chain[^1], chain.Count>1 ? string.Join('>',chain) : null);
    }

    private static UnauthorizedAccessException Deny(string reason)
    {
        WorkOSDiagnostics.Report("authorization",reason);
        return new UnauthorizedAccessException();
    }

    private static string Required(ClaimsPrincipal user, string claim)
    {
        var value = user.FindAll(claim).Single().Value;
        return !string.IsNullOrWhiteSpace(value) ? value : throw new UnauthorizedAccessException();
    }
}
