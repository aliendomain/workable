using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Workable.Tests;

public sealed class AuthorizationTests
{
    private const string Authority="https://example.invalid";
    private const string Resource="https://app.invalid/api";
    private static ConnectOptions Options => new(Authority,"org","service","testing","testing",
        [new(Resource,["browser","browser>api>assistant"])])
        { Destinations = new() { ["remote"]=new("https://remote.invalid/mcp",["work.read"]) } };

    [Fact]
    public async Task JwtMapsOnlyScopedOrganizationPermissions()
    {
        using var rsa=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa){KeyId="dev"};
        using var remote=new Remote();
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        builder.WebHost.UseTestServer();
        var config=builder.Configuration;
        Assert.Throws<InvalidOperationException>(()=>builder.Services.AddWorkableWorkOS(config.GetSection("Missing"),builder.Environment));
        const string authority="https://localhost:7273";
        config.AddInMemoryCollection(new Dictionary<string,string?>{
            ["Connect:Authority"]=authority, ["Connect:Organizations:0"]="org", ["Connect:Organizations:1"]="tenant",
            ["Connect:Machines:batch:Organization"]="org", ["Connect:Machines:batch:Audience"]="environment",
            ["Connect:Machines:batch:Path"]="/api", ["Connect:Machines:batch:Scopes:0"]="submit",["Connect:ClientId"]="service",
            ["Connect:ClientSecret"]="demo",["Connect:ApiKey"]="testing",["Connect:Audiences:0:Resource"]=Resource,
            ["Connect:Audiences:0:Clients:0"]="browser"});
        builder.Services.AddWorkableSystem(b=>b.StartWithHost().RequireAuthorization());
        builder.Services.AddWorkableWorkOS(config.GetSection("Connect"),builder.Environment);
        builder.Services.PostConfigure<HttpClientFactoryOptions>("workos-connect",o=>
            o.HttpMessageHandlerBuilderActions.Add(b=>b.PrimaryHandler=remote));
        builder.Services.Configure<JwtBearerOptions>("Bearer",o=>{
            var metadata=new OpenIdConnectConfiguration{Issuer=authority};
            metadata.SigningKeys.Add(key);
            o.ConfigurationManager=new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        });
        await using var app=builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/me",(System.Security.Claims.ClaimsPrincipal principal)=>
            string.Join(",",principal.FindAll("roles").Select(c=>c.Value))).RequireAuthorization();
        app.MapGet("/api/actor",(Microsoft.AspNetCore.Http.HttpContext http)=>
            http.Features.Get<WorkOSContext>()!.ActorId).RequireAuthorization();
        app.MapGet("/api/admin",()=>"ok").RequireAuthorization(p=>p.RequireClaim("roles","admin"));
        await app.StartAsync();
        using var c=app.GetTestClient();
        void Login(string org,string audience,int minutes)
        {
            var jwt=new JwtSecurityToken(authority,audience,[new Claim("sub","alice"),new("org_id",org),
              new("sid","active"),new("scope","read admin"),new("client_id","browser"),new("roles","admin")],
              expires:DateTime.UtcNow.AddMinutes(minutes),signingCredentials:new(key,SecurityAlgorithms.RsaSha256));
            c.DefaultRequestHeaders.Authorization=new("Bearer",new JwtSecurityTokenHandler().WriteToken(jwt));
        }
        var batch = new JwtSecurityToken(authority,"environment",[new Claim("sub","batch"),new("org_id","org"),
            new("client_id","batch"),new("scope","submit admin")],expires:DateTime.UtcNow.AddMinutes(1),
            signingCredentials:new(key,SecurityAlgorithms.RsaSha256));
        c.DefaultRequestHeaders.Authorization=new("Bearer",new JwtSecurityTokenHandler().WriteToken(batch));
        Assert.Equal("service:org:batch",await c.GetStringAsync("/api/actor"));
        Assert.Equal("submit",await c.GetStringAsync("/api/me"));
        Assert.Equal(HttpStatusCode.Forbidden,(await c.GetAsync("/api/admin")).StatusCode);
        Login("org",Resource,-1);
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync("/api/me")).StatusCode);
        Login("org",Resource+"/other",1);
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync("/api/me")).StatusCode);
        Login("other",Resource,1);
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync("/api/me")).StatusCode);
        Assert.Equal(0,remote.Calls);
        Login("org",Resource,1);
        Assert.Equal("read",await c.GetStringAsync("/api/me"));
        Assert.Equal("user:org:alice",await c.GetStringAsync("/api/actor"));
        remote.Status="inactive";
        Assert.Equal(HttpStatusCode.Unauthorized,(await c.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public void ValidateBoundaries()
    {
        var o=Options;
        o.Validate(false);
        (o with { PermissionCacheSeconds=300 }).Validate(false);
        (o with { Authority="https://localhost:7231" }).Validate(true);
        foreach (var invalid in new[] {
            o with {Authority="https://localhost:7231"}, o with {Authority=Authority+"/path"},
            o with {Authority="http://host.invalid"},o with {Authority="https://secret@host.invalid"},
            o with {Authority=Authority+"?key=value"}, o with {Authority=Authority+"#fragment"},
            o with {PermissionCacheSeconds=-1},o with {PermissionCacheSeconds=301},
            o with {Audiences=[]},o with {ClientSecret=""},o with {Audiences=[new(Resource,[])]},
            o with {Audiences=[new(Resource,[" "])]},
            o with {Destinations=new(){["x"]=new(Resource,[])}},
            o with {Destinations=new(){["x"]=new(Resource,[""])}},
            o with {Destinations=new(){["x"]=new(Resource,["a b"])}}
        }) Assert.Throws<InvalidOperationException>(()=>invalid.Validate(false));
    }

    [Fact]
    public void BindPathIssuerSubjectConsentOrganizationAndActorChain()
    {
        var o=Options;
        WorkOSIdentity Verify(string change="",string value="",string path="/api/list")
        {
            var fields=new Dictionary<string,string>{{"sub","alice"},{"iss",Authority},{"sid","consent"},
                {"org_id","org"},{"client_id","browser"},{"aud",Resource}};
            if (change!="")fields[change]=value;
            var identity=new ClaimsIdentity(fields.Select(pair=>new Claim(pair.Key,pair.Value)),"Bearer");
            return WorkOSRegistration.Verify(new ClaimsPrincipal(identity),o,path);
        }
        Assert.Equal(new WorkOSIdentity(Authority,"org","alice","browser","browser"),Verify());
        Assert.Equal("assistant",Verify("act","""{"sub":"assistant","act":{"sub":"api"}}""").ActingClient);
        foreach(var claim in new[]{"org_id","iss","aud","client_id"})
            Assert.Throws<UnauthorizedAccessException>(()=>Verify(claim,"other"));
        foreach(var claim in new[]{"sub","sid","org_id","client_id"})
            Assert.Throws<UnauthorizedAccessException>(()=>Verify(claim," "));
        foreach(var actor in new[]{"api","api>assistant",""})
            Assert.Throws<UnauthorizedAccessException>(()=>Verify("act","{\"sub\":\""+actor+"\"}"));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify("client_id","browser>api>assistant"));
        Assert.Throws<InvalidOperationException>(()=>Verify(path:"/apis"));
    }

    private sealed class Remote : HttpMessageHandler,IHttpClientFactory
    {
        public HttpClient CreateClient(string name)=>new(this,false);
        private const string User = "alice";
        public string Org="org",Status="active",Slug="read",Token="delegated";
        public int Calls;
        public bool Multi;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message,CancellationToken token)
        {
            Calls++;
            var uri=message.RequestUri!;
            if(uri.AbsolutePath=="/oauth2/token")
            {
                Assert.Equal(Authority,uri.GetLeftPart(UriPartial.Authority));
                var body=await message.Content!.ReadAsStringAsync(token);
                Assert.Contains("scope=work.read",body);
                Assert.Contains("subject_token=original",body);
                Assert.Contains("resource=https%3A%2F%2Fremote.invalid%2Fmcp",body);
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new {access_token=Token})};
            }
            Assert.Equal("Bearer testing",message.Headers.Authorization!.ToString());
            if(uri.AbsolutePath.EndsWith("memberships",StringComparison.Ordinal))
            {
                var membership=new Dictionary<string,object>{{"user_id",User},{"organization_id",Org},{"status",Status},{"role",new {slug=Slug}}};
                if(Multi) membership["roles"]=new[]{new {slug="read"},new {slug="write"}};
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new {data=new[]{membership}})};
            }
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new {permissions=new[]{uri.Segments.Last()}})};
        }
    }

    [Fact]
    public async Task RechecksAndCachesMembershipOnlyInScope()
    {
        using var remote=new Remote();
        using var cache=new MemoryCache(new MemoryCacheOptions());
        var permissions=new Permissions(Options,remote,cache);
        Assert.Equal(["read"],await permissions.For("alice",default));
        remote.Status="inactive";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>permissions.For("alice",default));
        remote.Status="active"; remote.Org="other";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>permissions.For("alice",default));
        remote.Org="org";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>permissions.For("another",default));
        foreach(var slug in new[]{" ",".",".."})
        {
            remote.Slug=slug;
            await Assert.ThrowsAsync<InvalidDataException>(()=>permissions.For("alice",default));
        }
        remote.Multi=true;
        var cached=new Permissions(Options with {PermissionCacheSeconds=30},remote,cache);
        Assert.Equal(["read","write"],await cached.For("alice",default));
        var calls=remote.Calls;
        Assert.Equal(["read","write"],await cached.For("alice",default));
        Assert.Equal(calls,remote.Calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>cached.For("another",default));
    }

    [Fact]
    public async Task ExactTargetAndLiveOwnerRequiredBeforeExchange()
    {
        using var remote=new Remote();
        const string url="https://remote.invalid/mcp";
        WorkOSSession Session(int seconds)=>new(new(Authority,"org","alice","browser","browser"),
            Options,remote,"original",DateTime.UtcNow.AddSeconds(seconds),default);
        var session=Session(30);
        Assert.Equal("org",session.Identity.Organization);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>session.Exchange("remote",url+"2","alice",default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>session.Exchange("remote",url,"other",default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Session(-1).Exchange("remote",url,"alice",default));
        Assert.Equal(0,remote.Calls);
        Assert.Equal("delegated",await session.Exchange("remote",url,"alice",default));
        remote.Token="";
        await Assert.ThrowsAsync<InvalidDataException>(()=>session.Exchange("remote",url,"alice",default));
    }
}
