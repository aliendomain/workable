using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Workable.Development;

internal record Account(string Name, string Role, bool Disabled = false, string[]? Organizations = null);
internal record DirectoryData(Dictionary<string,Account> Users, Dictionary<string,string[]> Roles);
internal record Client(string Secret, string Resource, string Redirect, string[] Scopes, string[]? Targets = null, string? MachineAudience = null);
internal record Login(string Client, string User, string Challenge, string Scope, string Org, string Sid);

internal static class Simulator
{
    internal static string RandomId() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    internal static void Map(WebApplication app, string issuer)
    {
        var settings = app.Configuration;
        var rotateRefreshTokens = settings.GetValue<bool>("RotateRefreshTokens");
        var environmentAudience = settings["EnvironmentClientId"] ?? "client_development";
        var org = settings["Organization"] ?? throw new InvalidOperationException();
        var apiKey = settings["ApiKey"] ?? throw new InvalidOperationException();
        var clients = settings.GetSection("Clients").Get<Dictionary<string,Client>>()!;
        if (string.IsNullOrWhiteSpace(apiKey) || clients.Values.Any(c => string.IsNullOrWhiteSpace(c.Secret) ||
            !new Uri(c.Redirect).IsLoopback)) throw new InvalidOperationException("Invalid development client.");
        var codes = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var panel = new ConsolePanel();
        app.Lifetime.ApplicationStopped.Register(() => { codes.Dispose(); panel.Dispose(); });
        var jwt = new JsonWebTokenHandler();
        var jwks = issuer + "/jwks";
        DirectoryData Directory() => JsonSerializer.Deserialize<DirectoryData>(File.ReadAllText(settings["Directory"]!))!;
        bool Member(Account account,string tenant) => account.Organizations?.Contains(tenant) ?? tenant==org;
        panel.Map(app,issuer,()=>new { organization=org, users=Directory().Users, roles=Directory().Roles,
            clients=clients.Select(c=>new {id=c.Key,c.Value.Resource,c.Value.Scopes,c.Value.Targets}), grantsAndCodes=codes.Count },codes.Clear);
        app.MapGet("/.well-known/openid-configuration", () => new { issuer, jwks_uri=jwks,
            authorization_endpoint=issuer+"/oauth2/authorize",token_endpoint=issuer+"/oauth2/token" });
        app.MapGet("/jwks", () => {
            var key=panel.Key;
            var parameters=key.Rsa.ExportParameters(false);
            return new {keys=new[]{new {kty="RSA",use="sig",alg="RS256",kid=key.KeyId,
                n=Base64UrlEncoder.Encode(parameters.Modulus!),e=Base64UrlEncoder.Encode(parameters.Exponent!)}}};
        });
        bool Known(string id) => id==org || Directory().Users.Values.Any(a=>Member(a,id));
        app.MapGet("/user_management/organization_memberships", (HttpRequest request,string user_id,string organization_id) =>
        {
            if (request.Headers.Authorization != "Bearer "+apiKey || !Known(organization_id)) return Results.Unauthorized();
            var users = Directory().Users;
            if (!users.TryGetValue(user_id, out var account) || !Member(account,organization_id)) return Results.Ok(new {data=Array.Empty<object>()});
            return Results.Ok(new {data=new[]{new {user_id,organization_id,status=account.Disabled?"inactive":"active",
                role=new {slug=account.Role}}}});
        });
        app.MapGet("/authorization/organizations/{organization}/roles/{role}", (HttpRequest request,string organization,string role) =>
            request.Headers.Authorization == "Bearer "+apiKey && Known(organization)
            ? Results.Ok(new {permissions=Directory().Roles[role]}) : Results.Unauthorized());
        app.MapMethods("/oauth2/authorize", ["GET","POST"], async (HttpContext http) =>
        {
            var req = http.Request;
            var authorization = ReadAuthorization(clients, req.Query);
            if (authorization == null) return Results.BadRequest();
            var users = Directory().Users;
            if (HttpMethods.IsGet(req.Method))
            {
                var buttons = string.Join("",users.Where(u=>!u.Value.Disabled).SelectMany(u=>(u.Value.Organizations??[org]).Select(tenant=>
                    $"<button name=user value=\"{WebUtility.HtmlEncode(tenant==org?u.Key:tenant+"|"+u.Key)}\">{WebUtility.HtmlEncode(u.Value.Name)} <small>{WebUtility.HtmlEncode(tenant+" · "+u.Value.Role)}</small></button>")));
                http.Response.Headers.ContentSecurityPolicy="default-src 'none'; form-action https://localhost:*; frame-ancestors 'none'; style-src 'unsafe-inline'";
                return Results.Content("<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Local sign in</title>"+
                    "<style>body{background:#10192a;color:white;font:16px system-ui;margin:10vh auto;max-width:380px;padding:20px}button{padding:14px;margin:8px 0;width:100%;font:inherit;cursor:pointer;text-align:left;border:0;border-radius:8px}small{float:right;color:#375176}p{color:#76ebce}</style>"+
                    $"<p>LOCAL DEVELOPMENT ONLY</p><h1>Sign in</h1>{WebUtility.HtmlEncode(org)} · {WebUtility.HtmlEncode(authorization.Client)}<form method=post>{buttons}</form>","text/html");
            }
            if (req.Headers.Origin != issuer) return Results.BadRequest();
            var user = (await req.ReadFormAsync())["user"].ToString();
            var tenant=org;
            if(user.Contains('|')) {var pair=user.Split('|',2);tenant=pair[0];user=pair[1];}
            if (!users.TryGetValue(user,out var account) || account.Disabled || !Member(account,tenant)) return Results.Unauthorized();
            var code = RandomId();
            codes.Set("code/"+code,new Login(authorization.Client,user,authorization.Challenge,authorization.Scope,tenant,RandomId()),new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(1)));
            return Results.Redirect(QueryHelpers.AddQueryString(authorization.Redirect,new Dictionary<string,string?> {["code"]=code,["state"]=authorization.State}));
        });
        app.MapPost("/oauth2/revoke",async (HttpRequest req) =>
        {
            var form=await req.ReadFormAsync();
            var id=form["client_id"].ToString();
            if(!clients.TryGetValue(id,out var client)||form["client_secret"]!=client.Secret) return Results.Unauthorized();
            var key="refresh/"+form["token"];
            lock(codes)
            {
                if(codes.TryGetValue<Login>(key,out var saved) && saved!.Client!=id) return Results.BadRequest();
                codes.Remove(key);
            }
            return Results.Ok();
        });
        app.MapPost("/oauth2/token", async (HttpRequest req) =>
        {
            var form = await req.ReadFormAsync();
            var id = form["client_id"].ToString();
            if (!clients.TryGetValue(id, out var client) || form["client_secret"] != client.Secret)
                return Results.Unauthorized();

            // Select a grant handler only after authenticating the client. Each handler proves its own grant.
            var key = panel.Key;
            var expiry = DateTime.UtcNow.AddSeconds(panel.Lifetime > 0 ? panel.Lifetime : settings.GetValue("TokenSeconds",1800));
            return form["grant_type"].ToString() switch
            {
                "client_credentials" => MachineToken(id, client, key, expiry),
                "authorization_code" => BrowserToken(id, client, form, key, expiry, renew: false),
                "refresh_token" => BrowserToken(id, client, form, key, expiry, renew: true),
                "urn:ietf:params:oauth:grant-type:token-exchange" => await Exchange(id, client, form, key, expiry),
                _ => Results.BadRequest()
            };
        });

        IResult MachineToken(string id, Client client, RsaSecurityKey key, DateTime expiry)
        {
            if (client.MachineAudience is null) return Results.BadRequest();
            var machine = new SecurityTokenDescriptor
            {
                Issuer=issuer, Audience=client.MachineAudience, Expires=expiry,
                SigningCredentials=new(key,SecurityAlgorithms.RsaSha256),
                Claims=new Dictionary<string,object>{{"sub",id},{"client_id",id},{"org_id",org},{"scope",string.Join(' ',client.Scopes)}}
            };
            return Results.Ok(new { access_token=jwt.CreateToken(machine), token_type="Bearer", expires_in=(int)(expiry-DateTime.UtcNow).TotalSeconds });
        }

        IResult BrowserToken(string id, Client client, IFormCollection form, RsaSecurityKey key, DateTime expiry, bool renew)
        {
            // Authorization does not carry a resource over to either browser token request.
            var audience = environmentAudience;
            if (form.TryGetValue("resource",out var requested))
            {
                if (requested != client.Resource) return Results.BadRequest();
                audience = client.Resource;
            }

            Login? login;
            string? refresh = null;
            if (renew)
            {
                var handle = form["refresh_token"].ToString();
                lock (codes)
                {
                    if (!codes.TryGetValue<Login>("refresh/"+handle, out login) || login!.Client != id)
                        return Results.BadRequest();
                    if (rotateRefreshTokens) codes.Remove("refresh/"+handle);
                    else refresh = handle;
                }
            }
            else
            {
                var code = "code/"+form["code"];
                lock (codes)
                {
                    codes.TryGetValue(code, out login);
                    codes.Remove(code);
                }
                var challenge = Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                if (login == null || login.Client != id || form["redirect_uri"] != client.Redirect || challenge != login.Challenge)
                    return Results.BadRequest();
            }
            return UserToken(login, audience, key, expiry, refresh:refresh);
        }

        async Task<IResult> Exchange(string id, Client client, IFormCollection form, RsaSecurityKey key, DateTime expiry)
        {
            var exchange = ReadExchange(client, form);
            if (exchange == null) return Results.BadRequest();
            var result = await jwt.ValidateTokenAsync(exchange.SubjectToken,new TokenValidationParameters {
                ValidIssuer=issuer, IssuerSigningKey=key, ValidAudience=client.Resource, ValidAlgorithms=["RS256"],
                IgnoreTrailingSlashWhenValidatingAudience=false, ClockSkew=TimeSpan.Zero});
            if (!result.IsValid) return Results.Unauthorized();
            var source = (JsonWebToken)result.SecurityToken;
            if (!source.TryGetClaim("sid",out var sid)) return Results.BadRequest();
            var allowed = source.GetClaim("scope").Value.Split(' ').Intersect(client.Scopes);
            var scope = string.Join(' ',exchange.Scopes.Intersect(allowed));
            if (scope.Length == 0) return Results.BadRequest();
            object actor = new {sub=id};
            if (source.TryGetClaim("act",out var previous))
            {
                var prior = JsonSerializer.Deserialize<JsonElement>(previous.Value);
                actor = prior.GetProperty("sub").GetString()!=id ? new {sub=id,act=prior} : prior;
            }
            var login = new Login(source.GetClaim("client_id").Value, source.Subject, "", scope,
                source.GetClaim("org_id").Value, sid.Value);
            return UserToken(login, exchange.Target, key, source.ValidTo < expiry ? source.ValidTo : expiry, actor);
        }

        IResult UserToken(Login login, string resource, RsaSecurityKey key, DateTime expiry,
            object? actor = null, string? refresh = null)
        {
            if (!Directory().Users.TryGetValue(login.User,out var current) || current.Disabled || !Member(current,login.Org))
                return Results.Unauthorized();
            var claims = new Dictionary<string,object>
            {
                {"sub",login.User},{"org_id",login.Org},{"client_id",login.Client},{"sid",login.Sid},{"scope",login.Scope}
            };
            if (actor != null) claims.Add("act",JsonSerializer.SerializeToElement(actor));
            var token = jwt.CreateToken(new SecurityTokenDescriptor {Issuer=issuer,Audience=resource,Claims=claims,Expires=expiry,
                SigningCredentials=new SigningCredentials(key,SecurityAlgorithms.RsaSha256)});
            // Reuse leaves the original expiry intact. Delegated access never creates a browser grant.
            if (refresh == null && actor == null && login.Scope.Split(' ').Contains("offline_access"))
            {
                refresh=RandomId();
                codes.Set("refresh/"+refresh,login,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(8)));
            }
            return Results.Ok(new {access_token=token,refresh_token=refresh,token_type="Bearer",scope=login.Scope,expires_in=(int)(expiry-DateTime.UtcNow).TotalSeconds});
        }
    }

    private sealed record ExchangeRequest(string Target, string SubjectToken, string[] Scopes);

    private static ExchangeRequest? ReadExchange(Client client, IFormCollection form)
    {
        if (form["subject_token_type"] != "urn:ietf:params:oauth:token-type:access_token") return null;
        var target = client.Targets?.FirstOrDefault(value => value == form["resource"]);
        if (target == null) return null;
        return new(target, form["subject_token"].ToString(), form["scope"].ToString().Split(' '));
    }

    private sealed record Authorization(string Client, string Redirect, string Challenge, string Scope, string State);

    private static Authorization? ReadAuthorization(Dictionary<string, Client> clients, IQueryCollection query)
    {
        var id = query["client_id"].ToString();
        if (!clients.TryGetValue(id, out var client) || client.MachineAudience != null ||
            query["redirect_uri"] != client.Redirect || query["resource"] != client.Resource)
            return null;

        var challenge = query["code_challenge"].ToString();
        var state = query["state"].ToString();
        if (query["response_type"] != "code" || query["code_challenge_method"] != "S256" ||
            challenge.Length != 43 || state.Length < 32) return null;

        var scope = query["scope"].ToString();
        if (scope.Split(' ').Except(client.Scopes.Append("offline_access")).Any()) return null;
        return new(id, client.Redirect, challenge, scope, state);
    }
}
