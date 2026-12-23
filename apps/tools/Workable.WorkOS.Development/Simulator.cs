using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Workable.Development;

internal record Account(string Name, string Role, bool Disabled = false);
internal record DirectoryData(Dictionary<string,Account> Users, Dictionary<string,string[]> Roles);
internal record Client(string Secret, string Resource, string Redirect, string[] Scopes, string[] Targets);
internal record Login(string Client, string User, string Challenge, string Scope);

internal static class Simulator
{
    internal static string RandomId() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    internal static void Map(WebApplication app, string issuer)
    {
        var settings = app.Configuration;
        var org = settings["Organization"] ?? throw new InvalidOperationException();
        var apiKey = settings["ApiKey"] ?? throw new InvalidOperationException();
        var clients = settings.GetSection("Clients").Get<Dictionary<string,Client>>()!;
        if (string.IsNullOrWhiteSpace(apiKey) || clients.Values.Any(c => string.IsNullOrWhiteSpace(c.Secret) ||
            !new Uri(c.Redirect).IsLoopback)) throw new InvalidOperationException("Invalid development client.");
        var codes = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = RandomId() };
        app.Lifetime.ApplicationStopped.Register(() => { codes.Dispose(); rsa.Dispose(); });
        var parameters = rsa.ExportParameters(false);
        var jwt = new JsonWebTokenHandler();
        var jwks = issuer + "/jwks";
        DirectoryData Directory() => JsonSerializer.Deserialize<DirectoryData>(File.ReadAllText(settings["Directory"]!))!;
        app.MapGet("/.well-known/openid-configuration", () => new { issuer, jwks_uri=jwks,
            authorization_endpoint=issuer+"/oauth2/authorize",token_endpoint=issuer+"/oauth2/token" });
        app.MapGet("/jwks", () => new {keys=new[]{new {kty="RSA",use="sig",alg="RS256",kid=key.KeyId,
            n=Base64UrlEncoder.Encode(parameters.Modulus!),e=Base64UrlEncoder.Encode(parameters.Exponent!)}}});
        app.MapGet("/user_management/organization_memberships", (HttpRequest request,string user_id,string organization_id) =>
        {
            if (request.Headers.Authorization != "Bearer "+apiKey || organization_id != org) return Results.Unauthorized();
            var users = Directory().Users;
            if (!users.TryGetValue(user_id, out var account)) return Results.Ok(new {data=Array.Empty<object>()});
            return Results.Ok(new {data=new[]{new {user_id,organization_id,status=account.Disabled?"inactive":"active",
                role=new {slug=account.Role}}}});
        });
        app.MapGet("/authorization/organizations/{organization}/roles/{role}", (HttpRequest request,string organization,string role) =>
            request.Headers.Authorization == "Bearer "+apiKey && organization == org
            ? Results.Ok(new {permissions=Directory().Roles[role]}) : Results.Unauthorized());
        app.MapMethods("/oauth2/authorize", ["GET","POST"], async (HttpContext http) =>
        {
            var req = http.Request;
            var q = req.Query;
            string id = q["client_id"].ToString();
            var challenge = q["code_challenge"].ToString();
            if (!clients.TryGetValue(id,out var client) || q["redirect_uri"] != client.Redirect ||
                q["resource"] != client.Resource || q["response_type"] != "code" || q["code_challenge_method"] != "S256" ||
                challenge.Length != 43 || q["state"].ToString().Length < 32) return Results.BadRequest();
            var scopes = q["scope"].ToString().Split(' ');
            if (scopes.Except(client.Scopes).Any()) return Results.BadRequest();
            var users = Directory().Users;
            if (HttpMethods.IsGet(req.Method))
            {
                var buttons = string.Join("",users.Where(u=>!u.Value.Disabled).Select(u=>
                    $"<button name=user value=\"{WebUtility.HtmlEncode(u.Key)}\">{WebUtility.HtmlEncode(u.Value.Name)} <small>{WebUtility.HtmlEncode(u.Value.Role)}</small></button>"));
                http.Response.Headers.ContentSecurityPolicy="default-src 'none'; form-action https://localhost:*; frame-ancestors 'none'; style-src 'unsafe-inline'";
                return Results.Content("<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Local sign in</title>"+
                    "<style>body{background:#10192a;color:white;font:16px system-ui;margin:10vh auto;max-width:380px;padding:20px}button{padding:14px;margin:8px 0;width:100%;font:inherit;cursor:pointer;text-align:left;border:0;border-radius:8px}small{float:right;color:#375176}p{color:#76ebce}</style>"+
                    $"<p>LOCAL DEVELOPMENT ONLY</p><h1>Sign in</h1>{WebUtility.HtmlEncode(org)} · {WebUtility.HtmlEncode(id)}<form method=post>{buttons}</form>","text/html");
            }
            if (req.Headers.Origin != issuer) return Results.BadRequest();
            var user = (await req.ReadFormAsync())["user"].ToString();
            if (!users.TryGetValue(user,out var account) || account.Disabled) return Results.Unauthorized();
            var code = RandomId();
            codes.Set(code,new Login(id,user,challenge,string.Join(' ',scopes)),new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(1)));
            return Results.Redirect(QueryHelpers.AddQueryString(client.Redirect,new Dictionary<string,string?> {["code"]=code,["state"]=q["state"]}));
        });
        app.MapPost("/oauth2/token", async (HttpRequest req) =>
        {
            var form = await req.ReadFormAsync();
            var id = form["client_id"].ToString();
            if (!clients.TryGetValue(id,out var client) || form["client_secret"] != client.Secret) return Results.Unauthorized();
            var expiry = DateTime.UtcNow.AddSeconds(settings.GetValue("TokenSeconds",1800));
            string user, resource, scope, original, sid;
            object? actor=null;
            if (form["grant_type"]=="authorization_code")
            {
                var code = form["code"].ToString();
                Login? login;
                lock (codes) { codes.TryGetValue(code,out login); codes.Remove(code); }
                var challenge = Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                if (login == null || login.Client != id || form["redirect_uri"] != client.Redirect || challenge != login.Challenge)
                    return Results.BadRequest();
                user=login.User; scope=login.Scope; resource=client.Resource; original=id; sid=RandomId();
            }
            else
            {
                resource = form["resource"].ToString();
                if (form["grant_type"] != "urn:ietf:params:oauth:grant-type:token-exchange" ||
                    form["subject_token_type"] != "urn:ietf:params:oauth:token-type:access_token" ||
                    !client.Targets.Contains(resource)) return Results.BadRequest();
                var result = await jwt.ValidateTokenAsync(form["subject_token"].ToString(),new TokenValidationParameters {
                    ValidIssuer=issuer,IssuerSigningKey=key,ValidAudience=client.Resource,ValidAlgorithms=["RS256"],
                    IgnoreTrailingSlashWhenValidatingAudience=false,ClockSkew=TimeSpan.Zero});
                if (!result.IsValid) return Results.Unauthorized();
                var source = (JsonWebToken)result.SecurityToken;
                if (source.ValidTo < expiry) expiry=source.ValidTo;
                user=source.Subject; original=source.GetClaim("client_id").Value; sid=source.GetClaim("sid").Value;
                var allowed = source.GetClaim("scope").Value.Split(' ').Intersect(client.Scopes);
                scope = string.Join(' ',form["scope"].ToString().Split(' ').Intersect(allowed));
                if (scope.Length == 0) return Results.BadRequest();
                actor=source.TryGetClaim("act",out var previous)
                    ? new {sub=id,act=JsonSerializer.Deserialize<JsonElement>(previous.Value)} : new {sub=id};
            }
            if (!Directory().Users.TryGetValue(user,out var current) || current.Disabled) return Results.Unauthorized();
            var claims = new Dictionary<string,object>{{"sub",user},{"org_id",org},{"client_id",original},{"sid",sid},{"scope",scope}};
            if (actor != null) claims.Add("act",JsonSerializer.SerializeToElement(actor));
            var token = jwt.CreateToken(new SecurityTokenDescriptor {Issuer=issuer,Audience=resource,Claims=claims,Expires=expiry,
                SigningCredentials=new SigningCredentials(key,SecurityAlgorithms.RsaSha256)});
            return Results.Ok(new {access_token=token,token_type="Bearer",scope,expires_in=(int)(expiry-DateTime.UtcNow).TotalSeconds});
        });
    }
}
