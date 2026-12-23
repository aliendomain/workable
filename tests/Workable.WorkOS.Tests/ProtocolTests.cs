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
    const string Issuer="https://localhost:7273", Site="https://localhost:7300", Api="https://localhost:7271", Resource=Api+"/api";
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
            ["Port"]=new Uri(mode=="Studio"?Site:Issuer).Port.ToString(),["Authority"]=Issuer,["Resource"]=Resource,
            ["Scopes"]="read",["ClientId"]="web",["ClientSecret"]="demo",["Web"]="http://127.0.0.1:3000",["Api"]=Api
        });
        File.WriteAllText(file,"""{"Users":{"alice":{"Name":"Test user","Role":"viewer"}},"Roles":{"viewer":["read"]}}""");
        return builder;
    }

    [Fact]
    public void CommandLineRejectsMissingFilesAndInvalidModes()
    {
        DevelopmentHost.Main(["--version"]);
        Assert.Throws<FileNotFoundException>(()=>DevelopmentHost.Main(["start","--config",file+".missing"]));
        foreach(var args in new[]{Array.Empty<string>(),new[]{"--Mode=invalid"},new[]{"--Mode=invalid","--Port=12345","--Other=0"}})
            Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Main(args));
        var invalid=Options("Studio");
        invalid.Configuration["Api"]=null;
        Assert.Throws<InvalidOperationException>(()=>DevelopmentHost.Build(invalid));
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

    private static async Task<HttpResponseMessage> PostForm(HttpClient client, string path, Dictionary<string,string> fields)
    {
        using var body = new FormUrlEncodedContent(fields);
        return await client.PostAsync(path, body);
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
        var builder=Options();
        builder.Configuration["Clients:service:Secret"]="service-test";
        builder.Configuration["Clients:service:Resource"]=Resource;
        builder.Configuration["Clients:service:Redirect"]=Site+"/auth/callback";
        builder.Configuration["Clients:service:Targets:0"]=Resource;
        builder.Configuration["Clients:service:Scopes:0"]="read";
        await using var app=DevelopmentHost.Build(builder);
        await app.StartAsync();
        using var c=Client(app,Issuer);
        Assert.Equal(HttpStatusCode.BadRequest,(await c.GetAsync(new UriBuilder(Issuer){Scheme="http",Path="/jwks"}.Uri)).StatusCode);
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
        var invalidQueries = query.Keys.Select(key => new Dictionary<string,string?>(query) { [key] = "bad" });
        foreach (var bad in invalidQueries)
        {
            using var rejected = await c.GetAsync(QueryHelpers.AddQueryString("/oauth2/authorize",bad));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        var url=QueryHelpers.AddQueryString("/oauth2/authorize",query);
        Assert.Contains("Test user",await c.GetStringAsync(url));
        Task<HttpResponseMessage> Choose(string user)=>PostForm(c,url,new(){{"user",user}});
        using(var other=app.GetTestClient())
        {
            other.BaseAddress=new Uri(Issuer);
            Assert.Equal(HttpStatusCode.BadRequest,(await other.PostAsync(url,null)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized,(await Choose("unknown")).StatusCode);
        async Task<string> Code()=>QueryHelpers.ParseQuery((await Choose("alice")).Headers.Location!.Query)["code"].ToString();
        var request=new Dictionary<string,string>{{"client_id","web"},{"client_secret","demo"},{"grant_type","authorization_code"},
            {"redirect_uri",Site+"/auth/callback"},{"code_verifier",verifier},{"code",await Code()}};
        Task<HttpResponseMessage> Send(Dictionary<string,string> form)=>PostForm(c,"/oauth2/token",form);
        foreach(var key in new[]{"client_id","client_secret","redirect_uri","code_verifier"})
        {
            var bad=new Dictionary<string,string>(request){["code"]=await Code(),[key]="wrong"};
            Assert.False((await Send(bad)).IsSuccessStatusCode);
        }
        async Task<string> Access()=> (await (await Send(request)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        var omitted=await Access();
        Assert.Equal("client_development",Assert.Single(new JsonWebToken(omitted).Audiences));
        request["code"]=await Code();
        request["resource"]=Resource;
        Assert.Equal(HttpStatusCode.BadRequest,(await Send(new(request){["code"]=await Code(),["resource"]=Resource+"/wrong"})).StatusCode);
        var original=await Access();
        Assert.Equal(Resource, Assert.Single(new JsonWebToken(original).Audiences));
        Assert.Equal(HttpStatusCode.BadRequest,(await Send(request)).StatusCode);
        request["grant_type"]="urn:ietf:params:oauth:grant-type:token-exchange";
        request["subject_token_type"]="urn:ietf:params:oauth:token-type:access_token";
        request["scope"]="read write"; request["resource"]=Resource; request["subject_token"]=original;
        foreach(var key in new[]{"grant_type","scope","resource","subject_token_type","subject_token"})
            Assert.False((await Send(new(request){[key]="wrong"})).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Send(new(request){["subject_token"]=omitted})).StatusCode);
        var first=await Access();
        request["subject_token"]=first;
        var second=new JsonWebToken(await Access());
        Assert.Equal("alice",second.Subject);
        Assert.Equal("read",second.GetClaim("scope").Value);
        Assert.Contains("web",second.GetClaim("act").Value);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(second.GetClaim("act").Value).TryGetProperty("act",out _));
        Assert.True(second.ValidTo<=new JsonWebToken(original).ValidTo);
        app.Configuration["TokenSeconds"]="60";
        using var nextHop=await Send(new(request){["client_id"]="service",["client_secret"]="service-test"});
        var nextBody=await nextHop.Content.ReadFromJsonAsync<JsonElement>();
        var delegated=new JsonWebToken(nextBody.GetProperty("access_token").GetString());
        var actor=JsonSerializer.Deserialize<JsonElement>(delegated.GetClaim("act").Value);
        Assert.Equal("service",actor.GetProperty("sub").GetString());
        Assert.Equal("web",actor.GetProperty("act").GetProperty("sub").GetString());
        Assert.Equal("web",delegated.GetClaim("client_id").Value);
        Assert.True(delegated.ValidTo<second.ValidTo);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimulatorRotatesKeysLimitsCallsAndSeparatesOrganizationsAndClients(bool rotate)
    {
        var builder=Options();
        if(rotate) builder.Configuration["RotateRefreshTokens"]="true";
        builder.Configuration["EnvironmentClientId"]="env-test";
        builder.Configuration["Clients:batch:MachineAudience"]=Resource;
        builder.Configuration["Clients:batch:Secret"]="batch-secret";
        builder.Configuration["Clients:batch:Resource"]=Resource;
        builder.Configuration["Clients:batch:Redirect"]=Site+"/auth/callback";
        builder.Configuration["Clients:batch:Scopes:0"]="read";
        builder.Configuration["Clients:batch:Targets:0"]=Resource;

        File.WriteAllText(file,"""{"Users":{"alice":{"Name":"Reader","Role":"viewer","Organizations":["acme","other"]}},"Roles":{"viewer":["read"]}}""");
        await using var app=DevelopmentHost.Build(builder);
        await app.StartAsync();
        using var client=Client(app,Issuer);
        Task<HttpResponseMessage> Post(string path,Dictionary<string,string> data)=>PostForm(client,path,data);
        Task<HttpResponseMessage> Action(string value)=>Post("/dev",new(){{"action",value}});
        const string token="/oauth2/token", revoke="/oauth2/revoke";
        var panel=await client.GetStringAsync("/dev");
        var machineLogin = QueryHelpers.AddQueryString("/oauth2/authorize",new Dictionary<string,string?>{
            ["client_id"]="batch", ["redirect_uri"]=Site+"/auth/callback", ["resource"]=Resource,
            ["response_type"]="code", ["code_challenge_method"]="S256", ["scope"]="read",
            ["state"]=new string('s',32), ["code_challenge"]=new string('c',43) });
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(machineLogin)).StatusCode);
        Assert.Contains("Reader",panel);
        Assert.DoesNotContain("batch-secret",panel);
        using(var unauthenticated=app.GetTestClient())
        {
            unauthenticated.BaseAddress=new Uri(Issuer);
            Assert.Equal(HttpStatusCode.BadRequest,(await unauthenticated.PostAsync("/dev",null)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest,(await Action("bad")).StatusCode);
        var jwks=await client.GetStringAsync("/jwks");
        await Action("rotate");
        Assert.NotEqual(jwks,await client.GetStringAsync("/jwks"));
        await Action("limit");
        Assert.Equal(HttpStatusCode.TooManyRequests,(await client.GetAsync("/jwks")).StatusCode);
        await Action("down");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,(await client.GetAsync("/jwks")).StatusCode);
        await Action("delay");await Action("reset");
        await Action("expire");
        var machine=new Dictionary<string,string>{{"client_id","batch"},{"client_secret","batch-secret"},{"grant_type","client_credentials"}};
        var web=new Dictionary<string,string>{{"client_id","web"},{"client_secret","demo"}};
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,new(web){["grant_type"]="client_credentials"})).StatusCode);
        async Task<JsonElement> Grant(Dictionary<string,string> d)=>await (await Post(token,d)).Content.ReadFromJsonAsync<JsonElement>();
        var m=await Grant(machine);
        Assert.InRange(m.GetProperty("expires_in").GetInt32(),0,5);
        var machineJwt=new JsonWebToken(m.GetProperty("access_token").GetString());
        Assert.Equal("batch",machineJwt.Subject);
        Assert.False(machineJwt.TryGetClaim("sid",out _));
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,new(machine){
            ["grant_type"]="urn:ietf:params:oauth:grant-type:token-exchange",["resource"]=Resource,
            ["subject_token_type"]="urn:ietf:params:oauth:token-type:access_token",["scope"]="read",["subject_token"]=machineJwt.EncodedToken})).StatusCode);
        await Action("reset");
        var verifier=Simulator.RandomId();
        var url=QueryHelpers.AddQueryString("/oauth2/authorize",new Dictionary<string,string?>{
            ["client_id"]="web",["redirect_uri"]=Site+"/auth/callback",["response_type"]="code",
            ["resource"]=Resource,["state"]=Simulator.RandomId(),["scope"]="read offline_access",
            ["code_challenge_method"]="S256",["code_challenge"]=Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)))});
        Assert.Contains("other|alice",await client.GetStringAsync(url));
        Assert.Equal(HttpStatusCode.Unauthorized,(await Post(url,new(){{"user","unknown|alice"}})).StatusCode);
        var response=await Post(url,new(){{"user","other|alice"}});
        var code=QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].ToString();
        var grant=await Grant(new(web){["code"]=code,["grant_type"]="authorization_code",["redirect_uri"]=Site+"/auth/callback",["code_verifier"]=verifier,["resource"]=Resource});
        var initial = new JsonWebToken(grant.GetProperty("access_token").GetString());
        Assert.Equal(Resource,Assert.Single(initial.Audiences));
        var handle=grant.GetProperty("refresh_token").GetString()!;
        using var unknown = await Post(token,new(web){["grant_type"]="unknown"});
        Assert.Equal(HttpStatusCode.BadRequest,unknown.StatusCode);
        using var delegated = await Post(token,new(web){
            ["grant_type"]="urn:ietf:params:oauth:grant-type:token-exchange",["resource"]=Resource,
            ["scope"]="read offline_access",["subject_token_type"]="urn:ietf:params:oauth:token-type:access_token",
            ["subject_token"]=initial.EncodedToken});
        Assert.Equal(HttpStatusCode.OK,delegated.StatusCode);
        var delegatedBody=await delegated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("read",delegatedBody.GetProperty("scope").GetString());
        Assert.Equal(JsonValueKind.Null,delegatedBody.GetProperty("refresh_token").ValueKind);
        var refresh=new Dictionary<string,string>(web){["refresh_token"]=handle,["grant_type"]="refresh_token"};
        using var invalidCode = await Post(token,new(web){["grant_type"]="authorization_code",["code"]=handle,
            ["redirect_uri"]=Site+"/auth/callback",["code_verifier"]=verifier});
        Assert.Equal(HttpStatusCode.BadRequest,invalidCode.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,new(machine){["grant_type"]="refresh_token",["refresh_token"]=handle})).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(revoke,new(machine){["token"]=handle})).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,new(refresh){["resource"]="https://elsewhere.invalid"})).StatusCode);
        var fallback=await Grant(refresh);
        Assert.Equal("env-test",Assert.Single(new JsonWebToken(fallback.GetProperty("access_token").GetString()).Audiences));
        if(rotate) Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,refresh)).StatusCode);
        refresh["refresh_token"]=fallback.GetProperty("refresh_token").GetString()!;
        Assert.Equal(rotate,handle!=refresh["refresh_token"]);
        refresh["resource"]=Resource;
        var next=await Grant(refresh);
        var renewed=new JsonWebToken(next.GetProperty("access_token").GetString());
        Assert.Equal(Resource,Assert.Single(renewed.Audiences));
        Assert.Equal("other",renewed.GetClaim("org_id").Value);
        foreach(var name in new[]{"sub","org_id","client_id","scope","sid"})
            Assert.Equal(initial.GetClaim(name).Value,renewed.GetClaim(name).Value);
        if(rotate) Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,refresh)).StatusCode);
        var latest=next.GetProperty("refresh_token").GetString()!;
        Assert.Equal(rotate,latest!=refresh["refresh_token"]);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Post(revoke,new())).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await Post(revoke,new(web){["token"]=latest})).StatusCode);
        refresh["refresh_token"]=latest;
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(token,refresh)).StatusCode);
        await Action("revoke");
        await app.StopAsync();
    }

    [Fact]
    public async Task SessionSerializesRefreshAndRevokesTheRotatedGrant()
    {
        using var backend=new Backend();
        using var client=new HttpClient(backend);
        BrowserSession Session()=>new(JsonSerializer.SerializeToElement(new {access_token="old",refresh_token="one",expires_in=0}),Resource);
        Assert.Throws<InvalidDataException>(()=>new BrowserSession(JsonSerializer.SerializeToElement(new{access_token=""}),Resource));
        var current=Session();
        Task<string?> Use(bool logout=false)=>current.Use(client,Issuer,"web","demo",logout,default);
        var values=await Task.WhenAll(Use(),Use());
        Assert.All(values,v=>Assert.Equal("new",v));
        Assert.Equal(1,backend.Refreshes);
        Assert.Null(await Use(true));
        Assert.Null(await Use());
        Assert.Equal(1,backend.Revocations);
        current=Session();
        backend.Deny=true;
        Assert.Null(await Use());
        current=new BrowserSession(JsonSerializer.SerializeToElement(new {access_token="x",expires_in=0}),Resource);
        Assert.Null(await Use());
    }

    private sealed class Backend : HttpMessageHandler
    {
        public bool Deny;
        public string? Check;
        public string? ExpectedAccess;
        public string? Replacement="two";
        public int Refreshes,Revocations;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            Assert.False(request.Headers.Contains("Cookie"));
            var origin=uri.GetLeftPart(UriPartial.Authority);
            if(origin==Issuer && !Deny && request.Content is FormUrlEncodedContent form)
            {
                var data=await form.ReadAsStringAsync(token);
                if(uri.AbsolutePath=="/oauth2/revoke"){
                    Assert.DoesNotContain("resource=",data);
                    Assert.Contains("token="+(Replacement??"one"),data);Revocations++;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                Assert.Equal(Resource,QueryHelpers.ParseQuery(data)["resource"].Single());
                if(Check!=null)
                {
                    var renewing=data.Contains("grant_type=refresh_token");
                    if(renewing) Refreshes++;
                    var wrong=Check==(renewing?"bad-refresh":"bad-code");
                    ExpectedAccess=new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor{Audience=wrong?"environment":Resource});
                    return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new {
                        access_token=ExpectedAccess,refresh_token=Check=="missing"?null:"one",expires_in=1800})};
                }
                if(data.Contains("grant_type=refresh_token")){
                    Assert.Contains("refresh_token=one",data);
                    Refreshes++;
                    return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{access_token="new",refresh_token=Replacement,expires_in=300})};
                }
            }
            if(origin==Issuer)
                return new HttpResponseMessage(Deny?HttpStatusCode.Unauthorized:HttpStatusCode.OK)
                    {Content=JsonContent.Create(new {access_token="test-only"})};
            Assert.Equal(origin==Api?ExpectedAccess??"test-only":null,request.Headers.Authorization?.Parameter);
            if(uri.AbsolutePath=="/empty")return new HttpResponseMessage(HttpStatusCode.NoContent);
            var result=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("page")};
            if (uri.AbsolutePath == "/workable/mcp")
            {
                Assert.Equal("client-session",request.Headers.GetValues("Mcp-Session-Id").Single());
                Assert.Equal("2025-06-18",request.Headers.GetValues("MCP-Protocol-Version").Single());
            }
            else
            {
                Assert.False(request.Headers.Contains("Mcp-Session-Id"));
                Assert.False(request.Headers.Contains("MCP-Protocol-Version"));
            }
            result.Headers.Add("Mcp-Session-Id","server-session");
            result.Headers.Add("MCP-Protocol-Version","2025-06-18");
            if(uri.AbsolutePath=="/same")result.Headers.Location=new Uri("/internal",UriKind.Relative);
            if(uri.AbsolutePath=="/outside")result.Headers.Location=new Uri("https://external.invalid");
            if(origin==Api)result.Headers.ETag=new("\"v1\"");
            return result;
        }
    }

    [Theory]
    [InlineData("one")]
    [InlineData(null)]
    public async Task SessionRetainsUsableHandleWhenRefreshDoesNotRotate(string? replacement)
    {
        using var backend=new Backend{Replacement=replacement};
        using var client=new HttpClient(backend);
        var session=new BrowserSession(JsonSerializer.SerializeToElement(new {access_token="old",refresh_token="one",expires_in=0}),Resource);
        Assert.Equal("new",await session.Use(client,Issuer,"web","demo",false,default));
        Assert.Null(await session.Use(client,Issuer,"web","demo",true,default));
        Assert.Equal(1,backend.Revocations);
    }

    [Theory]
    [InlineData("bad-code",0)]
    [InlineData("missing",0)]
    [InlineData("bad-refresh",1)]
    [InlineData("success",1)]
    public async Task VerificationRequiresBothAudiencesAndARealRefresh(string scenario,int renewals)
    {
        var builder=Options("Studio");
        builder.Configuration["VerifyRefresh"]="true";
        using var backend=new Backend{Check=scenario};
        builder.Services.PostConfigure<HttpClientFactoryOptions>("loopback",o=>
            o.HttpMessageHandlerBuilderActions.Add(b=>b.PrimaryHandler=backend));
        await using var app=DevelopmentHost.Build(builder);
        await app.StartAsync();
        using var client=Client(app,Site);
        var login=await client.GetAsync("/auth/login");
        var query=QueryHelpers.ParseQuery(login.Headers.Location!.Query);
        Assert.Equal(Resource,query["resource"].Single());
        client.DefaultRequestHeaders.Add("Cookie",login.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        var result=await client.GetAsync("/auth/callback?code=test&state="+query["state"]);
        Assert.Equal(renewals,backend.Refreshes);
        if(scenario=="success")
        {
            Assert.Equal(HttpStatusCode.Redirect,result.StatusCode);
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Add("Cookie",result.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
            Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/me")).StatusCode);
            Assert.Equal(1,backend.Refreshes);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Unauthorized,result.StatusCode);
            Assert.False(result.Headers.Contains("Set-Cookie"));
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
        using var headRequest = new HttpRequestMessage(HttpMethod.Head,"/");
        using var headResponse = await client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK,headResponse.StatusCode);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        Assert.Equal("\"v1\"",(await client.PostAsJsonAsync("/api/me",new {a=1})).Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK,(await client.PostAsync("/api/me",null)).StatusCode);
        client.DefaultRequestHeaders.Add("Mcp-Session-Id","client-session");
        client.DefaultRequestHeaders.Add("MCP-Protocol-Version","2025-06-18");
        builder.Configuration["Admin"]="true";
        foreach(var route in new[]{"/workable/mcp","/api/workable/mcp"})
        {
            using var reply = await client.PostAsync(route,null);
            Assert.Equal(HttpStatusCode.OK,reply.StatusCode);
            Assert.Equal("server-session",reply.Headers.GetValues("Mcp-Session-Id").Single());
            Assert.Equal("2025-06-18",reply.Headers.GetValues("MCP-Protocol-Version").Single());
        }
        foreach(var route in new[]{"/workable/host","/workable/mcp-other","/"})
        {
            using var reply = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK,reply.StatusCode);
            Assert.False(reply.Headers.Contains("Mcp-Session-Id"));
            Assert.False(reply.Headers.Contains("MCP-Protocol-Version"));
        }
        Assert.Equal(HttpStatusCode.NoContent,(await client.GetAsync("/api/auth/entra/workable-token")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/workable/host")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await client.PostAsync("/workable/realtime/negotiate",null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api/other")).StatusCode);
        builder.Configuration["Admin"]="false";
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
