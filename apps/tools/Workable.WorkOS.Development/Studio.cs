using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;

namespace Workable.Development;

// Local browser adapter for a server-side Connect client. Tokens never go to the Next server or browser.
internal static class Studio
{
    private static readonly HashSet<string> RequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Language", "RSC", "Next-Router-State-Tree", "Next-Url", "If-Match"
    };
    private static readonly HashSet<string> McpHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mcp-Session-Id", "MCP-Protocol-Version"
    };

    internal static void Map(WebApplication app)
    {
        var config = app.Configuration;
        string Need(string key) => config[key] ?? throw new InvalidOperationException(key);
        var issuer = Need("Authority");
        var client = Need("ClientId");
        var resource = Need("Resource");
        var origin = "https://localhost:" + Need("Port");
        var redirect = origin+"/auth/callback";
        var api = new Uri(Need("Api"));
        var web = new Uri(Need("Web"));
        if (!api.IsLoopback || api.Scheme!="https" || !web.IsLoopback || new Uri(issuer).Scheme!="https")
            throw new InvalidOperationException("Invalid development host.");
        var store = new MemoryCache(new MemoryCacheOptions { SizeLimit=256 });
        var http = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("loopback");
        app.Lifetime.ApplicationStopped.Register(()=>{http.Dispose();store.Dispose();});
        var prefix = "__Host-studio-"+Need("Port");
        CookieOptions Cookie(int minutes) => new() { HttpOnly=true, Secure=true, SameSite=SameSiteMode.Lax,
            Path="/", MaxAge=TimeSpan.FromMinutes(minutes) };
        app.MapGet("/auth/login", (HttpContext ctx) =>
        {
            var state = Simulator.RandomId();
            var verifier = Simulator.RandomId();
            store.Set("flow/"+state,verifier,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
            ctx.Response.Cookies.Append(prefix+"-flow",state,Cookie(5));
            return Results.Redirect(QueryHelpers.AddQueryString(issuer+"/oauth2/authorize", new Dictionary<string,string?>
            {
                ["response_type"]="code", ["client_id"]=client, ["redirect_uri"]=redirect, ["state"]=state,
                ["resource"]=resource, ["scope"]=Need("Scopes")+" offline_access", ["code_challenge_method"]="S256",
                ["code_challenge"]=Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            }));
        });
        app.MapGet("/auth/callback", async (HttpContext ctx,string state,string code) =>
        {
            if (ctx.Request.Cookies[prefix+"-flow"]!=state) return Results.BadRequest();
            string? verifier;
            lock(store){store.TryGetValue("flow/"+state,out verifier);store.Remove("flow/"+state);}
            if (verifier==null) return Results.BadRequest();
            using var form = new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["grant_type"]="authorization_code",["client_id"]=client,["client_secret"]=Need("ClientSecret"),
                ["code"]=code,["redirect_uri"]=redirect,["code_verifier"]=verifier,["resource"]=resource
            });
            using var response = await http.PostAsync(issuer+"/oauth2/token",form,ctx.RequestAborted);
            if (!response.IsSuccessStatusCode) return Results.Unauthorized();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
            var session = new BrowserSession(data, resource);
            // Opt-in interoperability check. Exercise the normal renewal path without waiting for expiry.
            if (config.GetValue<bool>("VerifyRefresh"))
            {
                if (!session.HasExpectedAudience()) return Results.Unauthorized();
                var refreshed = await session.Use(http,issuer,client,Need("ClientSecret"),false,ctx.RequestAborted,forceRefresh:true);
                if (refreshed == null || !session.HasExpectedAudience()) return Results.Unauthorized();
            }
            var id = Simulator.RandomId();
            store.Set("session/"+id,session,
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(8)));
            ctx.Response.Cookies.Append(prefix,id,Cookie(480));
            return Results.Redirect(config["Home"] ?? "/");
        });
        async Task<IResult> Logout(HttpContext ctx)
        {
            if (ctx.Request.Headers.Origin!=origin) return Results.BadRequest();
            var key="session/"+ctx.Request.Cookies[prefix];
            store.TryGetValue<BrowserSession>(key,out var current);
            store.Remove(key);
            ctx.Response.Cookies.Append(prefix,"",Cookie(0));
            if(current!=null)await current.Use(http,issuer,client,Need("ClientSecret"),true,CancellationToken.None);
            return Results.NoContent();
        }
        app.MapPost("/auth/logout",(Func<HttpContext,Task<IResult>>)Logout);
        if(config.GetValue<bool>("Admin"))app.MapPost("/api/auth/logout",(Func<HttpContext,Task<IResult>>)Logout);
        app.Map("/{**path}",async (HttpContext ctx) =>
        {
            var req=ctx.Request;
            var admin=config.GetValue<bool>("Admin");
            var backend=req.Path.StartsWithSegments("/api") || admin && req.Path.StartsWithSegments("/workable");
            var key="session/"+req.Cookies[prefix];
            var bearer=store.TryGetValue<BrowserSession>(key,out var session)
                ? await session!.Use(http,issuer,client,Need("ClientSecret"),false,ctx.RequestAborted) : null;
            if (bearer==null)
            {
                if (backend) ctx.Response.StatusCode=401;
                else ctx.Response.Redirect("/auth/login");
                return;
            }
            // The admin UI probes for client-side credentials. The gateway owns its bearer.
            if (admin && req.Path=="/api/auth/entra/workable-token")
            {
                ctx.Response.StatusCode=204;
                return;
            }
            var get = HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method);
            if (!get && (!backend || req.Headers.Origin!=origin))
            {
                ctx.Response.StatusCode=403;
                return;
            }
            if (!backend && config.GetValue<bool>("ApiOnly"))
            {
                await ctx.Response.WriteAsync("Local session ready.");
                return;
            }
            var host=backend?api:web;
            var path=admin && req.Path.StartsWithSegments("/api/workable",out var remainder)
                ? new PathString("/workable")+remainder : req.Path;
            var target=new Uri(host.GetLeftPart(UriPartial.Authority)+path.ToUriComponent()+req.QueryString);
            if (target.Authority!=host.Authority || backend && !target.AbsolutePath.StartsWith(admin?"/workable/":"/api/",StringComparison.Ordinal))
            {
                ctx.Response.StatusCode=400;
                return;
            }
            using var request=new HttpRequestMessage(new HttpMethod(req.Method),target);
            if (!get)
            {
                request.Content=new StreamContent(req.Body);
                if (req.ContentType!=null) request.Content.Headers.ContentType=MediaTypeHeaderValue.Parse(req.ContentType);
            }
            if (backend) request.Headers.Authorization=new("Bearer",bearer);
            var mcp = admin && path == "/workable/mcp";
            var forwarded = req.Headers.Where(header => RequestHeaders.Contains(header.Key)
                || (mcp && McpHeaders.Contains(header.Key)));
            foreach (var (name, values) in forwarded)
                request.Headers.TryAddWithoutValidation(name, values.ToArray());

            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ctx.RequestAborted);
            if (mcp)
            {
                foreach (var (name, values) in response.Headers.Where(header => McpHeaders.Contains(header.Key)))
                    ctx.Response.Headers[name] = values.ToArray();
            }
            ctx.Response.StatusCode=(int)response.StatusCode;
            if (response.Headers.Location is { } location)
            {
                var resolved = new Uri(target,location);
                if (resolved.Authority == host.Authority) ctx.Response.Headers.Location=resolved.PathAndQuery;
            }
            ctx.Response.ContentType=response.Content.Headers.ContentType?.ToString();
            if (response.Headers.ETag!=null) ctx.Response.Headers.ETag=response.Headers.ETag.ToString();
            if (!HttpMethods.IsHead(req.Method)) await response.Content.CopyToAsync(ctx.Response.Body,ctx.RequestAborted);
        });
    }
}
