using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Workable.Development;
using Xunit;

namespace Workable.Tests;

public sealed class ProtocolTests : IDisposable
{
    const string Issuer="https://localhost:7273", Site="https://localhost:7300", Resource="https://localhost:7271/api";
    readonly string file=Path.GetTempFileName();
    public void Dispose()=>File.Delete(file);

    WebApplicationBuilder Options(string mode="Simulator",string environment="Development")
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=environment});
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Mode"]=mode,["Directory"]=file,["Organization"]="acme",["ApiKey"]="directory",
            ["Clients:web:Redirect"]=Site+"/auth/callback",["Clients:web:Secret"]="demo",
            ["Clients:web:Resource"]=Resource,["Clients:web:Scopes:0"]="read",["Clients:web:Targets:0"]=Resource,
            ["Port"]=mode=="Studio"?"7300":"7273",["Authority"]=Issuer,["Resource"]=Resource,
            ["Scopes"]="read",["ClientId"]="web",["ClientSecret"]="demo",["Web"]="http://127.0.0.1:3000",["Api"]="https://localhost:7271"
        });
        File.WriteAllText(file,"""{"Users":{"alice":{"Name":"Test user","Role":"viewer"}},"Roles":{"viewer":["read"]}}""");
        return builder;
    }

    [Fact]
    public void RejectUnsafeLocalDeployment()
    {
        Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Build(Options("Simulator","Production")));
        Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Build(Options("unknown")));
        foreach(var (key,value) in new[]{("Kestrel:Endpoints","bad"),("Kestrel:Endpoints:Http:Url","http://*:1234"),
            ("Organization",null!),("ApiKey",null!),("ApiKey"," "),("Clients:web:Secret"," "),("Clients:web:Redirect","https://example.invalid/")})
        {
            var builder=Options();
            builder.Configuration[key]=value;
            Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Build(builder));
        }
        foreach(var (key,value) in new[]{("Api","https://example.invalid"),("Api","http://localhost"),("Web","https://example.invalid"),("Authority","http://localhost")})
        {
            var builder=Options("Studio");
            builder.Configuration[key]=value;
            Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Build(builder));
        }
    }

    private static HttpClient Client(WebApplication app,string url)
    {
        var client=app.GetTestClient();
        client.BaseAddress=new Uri(url);
        client.DefaultRequestHeaders.Add("Origin",url);
        return client;
    }

    [Fact]
    public async Task OneUseCodesNarrowScopesAndRejectRevokedSessions()
    {
        await using var app=DevelopmentHost.Build(Options());
        await app.StartAsync();
        using var c=Client(app,Issuer);
        Assert.Equal(HttpStatusCode.BadRequest,(await c.GetAsync("http://localhost:7273/jwks")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await c.GetAsync("https://elsewhere.invalid/jwks")).StatusCode);
        Assert.Equal(Issuer,(await c.GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration")).GetProperty("issuer").GetString());
        Assert.DoesNotContain("\"d\":",await c.GetStringAsync("/jwks"));
        const string membership="/user_management/organization_memberships?user_id=alice&organization_id=";
        const string role="/authorization/organizations/acme/roles/viewer";
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync(membership+"acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync(role)).StatusCode);
        c.DefaultRequestHeaders.Authorization=new("Bearer","directory");
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync(membership+"other")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync(role.Replace("acme","other"))).StatusCode);
        Assert.Contains("read",await c.GetStringAsync(role));
        Assert.Contains("active",await c.GetStringAsync(membership+"acme"));
        Assert.Contains("[]",await c.GetStringAsync(membership.Replace("alice","unknown")+"acme"));
        c.DefaultRequestHeaders.Authorization=null;
        var verifier=Simulator.RandomId();
        var query=new Dictionary<string,string?>{["client_id"]="web",["redirect_uri"]=Site+"/auth/callback",
            ["response_type"]="code",["resource"]=Resource,["state"]=Simulator.RandomId(),["scope"]="read",
            ["code_challenge_method"]="S256",["code_challenge"]=Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)))};
        foreach(var key in query.Keys)
        {
            var bad=new Dictionary<string,string?>(query){[key]="bad"};
            Assert.Equal(HttpStatusCode.BadRequest,(await c.GetAsync(QueryHelpers.AddQueryString("/oauth2/authorize",bad))).StatusCode);
        }
        var url=QueryHelpers.AddQueryString("/oauth2/authorize",query);
        Assert.Contains("Test user",await c.GetStringAsync(url));
        Task<HttpResponseMessage> Choose(string user)=>c.PostAsync(url,new FormUrlEncodedContent(new Dictionary<string,string>{{"user",user}}));
        using(var other=app.GetTestClient())
        {
            other.BaseAddress=new Uri(Issuer);
            Assert.Equal(HttpStatusCode.BadRequest,(await other.PostAsync(url,null)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized,(await Choose("unknown")).StatusCode);
        async Task<string> Code()=>QueryHelpers.ParseQuery((await Choose("alice")).Headers.Location!.Query)["code"].ToString();
        var request=new Dictionary<string,string>{{"client_id","web"},{"client_secret","demo"},{"grant_type","authorization_code"},
            {"redirect_uri",Site+"/auth/callback"},{"code_verifier",verifier},{"code",await Code()}};
        Task<HttpResponseMessage> Send(Dictionary<string,string> form)=>c.PostAsync("/oauth2/token",new FormUrlEncodedContent(form));
        foreach(var key in new[]{"client_id","client_secret","redirect_uri","code_verifier"})
        {
            var bad=new Dictionary<string,string>(request){["code"]=await Code(),[key]="wrong"};
            Assert.False((await Send(bad)).IsSuccessStatusCode);
        }
        async Task<string> Access()=> (await (await Send(request)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        var original=await Access();
        Assert.Equal(HttpStatusCode.BadRequest,(await Send(request)).StatusCode);
        request["grant_type"]="urn:ietf:params:oauth:grant-type:token-exchange";
        request["subject_token_type"]="urn:ietf:params:oauth:token-type:access_token";
        request["scope"]="read write"; request["resource"]=Resource; request["subject_token"]=original;
        foreach(var key in new[]{"grant_type","scope","resource","subject_token_type","subject_token"})
            Assert.False((await Send(new(request){[key]="wrong"})).IsSuccessStatusCode);
        var first=await Access();
        request["subject_token"]=first;
        var second=new JsonWebToken(await Access());
        Assert.Equal("alice",second.Subject);
        Assert.Equal("read",second.GetClaim("scope").Value);
        Assert.Contains("web",second.GetClaim("act").Value);
        Assert.True(second.ValidTo<=new JsonWebToken(original).ValidTo);
        File.WriteAllText(file,"""{"Users":{"alice":{"Name":"Test user","Role":"viewer","Disabled":true}},"Roles":{}}""");
        Assert.Equal(HttpStatusCode.Unauthorized,(await Send(request)).StatusCode);
        c.DefaultRequestHeaders.Authorization=new("Bearer","directory");
        Assert.Contains("inactive",await c.GetStringAsync(membership+"acme"));
        Assert.Equal(HttpStatusCode.Unauthorized,(await Choose("alice")).StatusCode);
        File.WriteAllText(file,"""{"Users":{},"Roles":{}}""");
        Assert.Equal(HttpStatusCode.Unauthorized,(await Send(request)).StatusCode);
        File.WriteAllText(file,"invalid");
        Assert.Equal(HttpStatusCode.BadGateway,(await c.GetAsync(url)).StatusCode);
    }

    private sealed class Backend : HttpMessageHandler
    {
        public bool Deny;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            Assert.False(request.Headers.Contains("Cookie"));
            if(uri.Port==7273)
                return Task.FromResult(new HttpResponseMessage(Deny?HttpStatusCode.Unauthorized:HttpStatusCode.OK)
                    {Content=JsonContent.Create(new {access_token="test-only"})});
            Assert.Equal(uri.Port==7271?"test-only":null,request.Headers.Authorization?.Parameter);
            var result=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("page")};
            if(uri.AbsolutePath=="/empty")return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if(uri.AbsolutePath=="/same")result.Headers.Location=new Uri("/internal",UriKind.Relative);
            if(uri.AbsolutePath=="/outside")result.Headers.Location=new Uri("https://external.invalid");
            if(uri.Port==7271)result.Headers.ETag=new("\"v1\"");
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task BrowserBindsCallbackAndForwardsOnlyToApi()
    {
        var builder=Options("Studio");
        using var backend=new Backend();
        builder.Services.PostConfigure<HttpClientFactoryOptions>("loopback",o=>
            o.HttpMessageHandlerBuilderActions.Add(b=>b.PrimaryHandler=backend));
        await using var app=DevelopmentHost.Build(builder);
        await app.StartAsync();
        using var client=Client(app,Site);
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/api/me")).StatusCode);
        Assert.Equal("/auth/login",(await client.GetAsync("/")).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/auth/callback?state=unknown&code=bad")).StatusCode);
        async Task<HttpResponseMessage> Login()
        {
            var login=await client.GetAsync("/auth/login");
            var state=QueryHelpers.ParseQuery(login.Headers.Location!.Query)["state"];
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Add("Cookie",login.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
            var url="/auth/callback?code=test&state="+state;
            var response=await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(url)).StatusCode);
            return response;
        }
        backend.Deny=true;
        Assert.Equal(HttpStatusCode.Unauthorized,(await Login()).StatusCode);
        backend.Deny=false;
        var complete=await Login();
        var cookie=complete.Headers.GetValues("Set-Cookie").Single();
        Assert.DoesNotContain("test-only",cookie);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie",cookie.Split(';')[0]);
        Assert.Equal("page",await client.GetStringAsync("/"));
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync("/empty")).StatusCode);
        Assert.Null((await client.GetAsync("/outside")).Headers.Location);
        Assert.Equal("/internal",(await client.GetAsync("/same")).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsync("/admin",null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await client.SendAsync(new(HttpMethod.Head,"/"))).StatusCode);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        Assert.Equal("\"v1\"",(await client.PostAsJsonAsync("/api/me",new {a=1})).Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK,(await client.PostAsync("/api/me",null)).StatusCode);
        builder.Configuration["ApiOnly"]="true";
        Assert.Equal("Local session ready.",await client.GetStringAsync("/"));
        client.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsync("/api/me",null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsync("/auth/logout",null)).StatusCode);
        client.DefaultRequestHeaders.Add("Origin",Site);
        Assert.Equal(HttpStatusCode.NoContent,(await client.PostAsync("/auth/logout",null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/api/me")).StatusCode);
    }
}
