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
    internal static void Map(WebApplication app)
    {
        var config = app.Configuration;
        string Need(string key) => config[key] ?? throw new InvalidOperationException(key);
        var issuer = Need("Authority");
        var client = Need("ClientId");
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
                ["resource"]=Need("Resource"), ["scope"]=Need("Scopes"), ["code_challenge_method"]="S256",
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
                ["code"]=code,["redirect_uri"]=redirect,["code_verifier"]=verifier
            });
            using var response = await http.PostAsync(issuer+"/oauth2/token",form,ctx.RequestAborted);
            if (!response.IsSuccessStatusCode) return Results.Unauthorized();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
            var id = Simulator.RandomId();
            store.Set("session/"+id,data.GetProperty("access_token").GetString(),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(30)));
            ctx.Response.Cookies.Append(prefix,id,Cookie(30));
            return Results.Redirect(config["Home"] ?? "/");
        });
        app.MapPost("/auth/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.Origin!=origin) return Results.BadRequest();
            store.Remove("session/"+ctx.Request.Cookies[prefix]);
            ctx.Response.Cookies.Append(prefix,"",Cookie(0));
            return Results.NoContent();
        });
        app.Map("/{**path}",async (HttpContext ctx) =>
        {
            var req=ctx.Request;
            var backend=req.Path.StartsWithSegments("/api");
            if (!store.TryGetValue<string>("session/"+req.Cookies[prefix],out var bearer))
            {
                if (backend) ctx.Response.StatusCode=401;
                else ctx.Response.Redirect("/auth/login");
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
            var target=new Uri(host.GetLeftPart(UriPartial.Authority)+req.Path.ToUriComponent()+req.QueryString);
            if (target.Authority!=host.Authority || backend && !target.AbsolutePath.StartsWith("/api/",StringComparison.Ordinal))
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
            foreach (var name in new[]{"Accept","Accept-Language","RSC","Next-Router-State-Tree","Next-Url","If-Match"})
                if(req.Headers.TryGetValue(name,out var value)) request.Headers.TryAddWithoutValidation(name,value.ToArray());
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ctx.RequestAborted);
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
