using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Workable.Development;

internal sealed class ConsolePanel : IDisposable
{
    private readonly ConcurrentQueue<string> log = new();
    private readonly List<RSA> keys = new();
    private volatile RsaSecurityKey active;

    internal ConsolePanel() => active = NewKey();

    private RsaSecurityKey NewKey()
    {
        // Retain previous keys for requests still signing with them. Rotation holds the keys lock.
        var rsa = RSA.Create(2048);
        try
        {
            var key = new RsaSecurityKey(rsa) { KeyId = Simulator.RandomId() };
            keys.Add(rsa);
            return key;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    internal RsaSecurityKey Key => active;
    internal volatile int Lifetime;
    private volatile int delay;
    private volatile int error;
    public void Dispose()
    {
        foreach (var key in keys) key.Dispose();
    }

    internal void Map(WebApplication app,string issuer,Func<object> snapshot,Action clear)
    {
        app.Use(async (ctx,next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/dev"))
            {
                var path=ctx.Request.Path.Value!;
                log.Enqueue($"{DateTime.UtcNow:T} {ctx.Request.Method} {path.Split('/')[1]}");
                if (log.Count>24) log.TryDequeue(out _);
                await Task.Delay(delay,ctx.RequestAborted);
                int status=error;
                if (status!=0) {ctx.Response.StatusCode=status; return;}
            }
            await next();
        });
        app.MapGet("/dev", (HttpContext ctx) =>
        {
            ctx.Response.Headers.ContentSecurityPolicy="default-src 'none'; form-action 'self'; frame-ancestors 'none'; style-src 'unsafe-inline'";
            var state=JsonSerializer.Serialize(new { directory=snapshot(),delay,error,Lifetime,recent=log.ToArray() },
                new JsonSerializerOptions{WriteIndented=true});
            return Results.Content("""
                <!doctype html><meta charset=utf-8><title>WorkOS simulator</title>
                <style>body{font:16px system-ui;max-width:850px;margin:4rem auto;color:#163455}button,pre{background:#eef5f8;border:none;border-radius:6px;padding:12px;margin:4px;cursor:pointer}pre{cursor:auto;overflow:auto}</style>
                <h1>WorkOS simulator</h1><p>Local development only. Edit the directory JSON to change memberships or grants.</p>
                <form method=post><button name=action value=reset>Reset faults</button><button name=action value=delay>500 ms latency</button>
                <button name=action value=limit>Rate limit</button><button name=action value=down>Unavailable</button>
                <button name=action value=expire>Issue 5 second tokens</button><button name=action value=rotate>Rotate signing key</button>
                <button name=action value=revoke>Clear grants and codes</button></form><pre>
                """+WebUtility.HtmlEncode(state)+"</pre>","text/html");
        });
        app.MapPost("/dev",async (HttpRequest req) =>
        {
            if(req.Headers.Origin!=issuer) return Results.BadRequest();
            switch((await req.ReadFormAsync())["action"].ToString())
            {
                case "reset": delay=error=Lifetime=0; break;
                case "delay": delay=500; break;
                case "limit": error=429; break;
                case "down": error=503; break;
                case "expire": Lifetime=5; break;
                case "rotate":
                    lock(keys)
                    {
                        if(keys.Count>=32) return Results.Conflict();
                        active=NewKey();
                    }
                    break;
                case "revoke": clear(); break;
                default: return Results.BadRequest();
            }
            return Results.Redirect("/dev");
        });
    }
}
