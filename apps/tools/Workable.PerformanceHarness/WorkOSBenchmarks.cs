using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Workable.PerformanceHarness;

[MemoryDiagnoser]
public class WorkOSBenchmarks
{
    private const string Issuer="https://issuer.invalid",Resource="https://service.invalid/api",Target="https://tools.invalid/mcp";
    private WebApplication app=null!;
    private HttpClient client=null!;
    private RSA rsa=null!;
    private Backend directory=null!;

    [Params(0,30)]
    public int CacheSeconds { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        rsa=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa){KeyId="bench"};
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
            ["WorkOS:Authority"]=Issuer,["WorkOS:Organization"]="sample",["WorkOS:ClientId"]="service",
            ["WorkOS:ApiKey"]="test",["WorkOS:ClientSecret"]="test",["WorkOS:Audiences:0:Resource"]=Resource,
            ["WorkOS:Audiences:0:Clients:0"]="studio",["WorkOS:PermissionCacheSeconds"]=CacheSeconds.ToString(),
            ["WorkOS:Destinations:tools:Resource"]=Target,["WorkOS:Destinations:tools:Scopes:0"]="read"});
        builder.Services.AddWorkableWorkOS(builder.Configuration.GetSection("WorkOS"),builder.Environment);
        builder.Services.AddAuthorization();
        var metadata=new OpenIdConnectConfiguration{Issuer=Issuer};
        metadata.SigningKeys.Add(key);
        builder.Services.PostConfigure<JwtBearerOptions>("Bearer",o=>
            o.ConfigurationManager=new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
        directory=new Backend();
        builder.Services.PostConfigure<HttpClientFactoryOptions>("workos-connect",o=>
            o.HttpMessageHandlerBuilderActions.Add(b=>b.PrimaryHandler=directory));
        app=builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/{count:int}",async (HttpContext ctx,int count)=>{
            var session=ctx.Features.Get<WorkOSSession>()!;
            if(!ctx.User.HasClaim("roles","read"))throw new InvalidOperationException();
            for(int i=0;i<count;i++)
                if(await session.Exchange("tools",Target,"synthetic",ctx.RequestAborted)!="delegated")throw new InvalidOperationException();
            return Results.NoContent();
        }).RequireAuthorization();
        await app.StartAsync();
        client=app.GetTestClient();
        var jwt=new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor{
            Issuer=Issuer,Audience=Resource,Expires=DateTime.UtcNow.AddHours(1),
            Claims=new Dictionary<string,object>{{"sub","synthetic"},{"org_id","sample"},{"client_id","studio"},{"scope","read"},{"sid","test"}},
            SigningCredentials=new(key,SecurityAlgorithms.RsaSha256)});
        client.DefaultRequestHeaders.Authorization=new("Bearer",jwt);
        await Authenticate();
        await DelegateTwice();
        if(directory.Reads!=(CacheSeconds==0?4:2)||directory.Exchanges!=1)throw new InvalidOperationException("Unexpected provider count");
    }

    [Benchmark(Baseline=true)] public Task Authenticate()=>Request("/api/0");
    [Benchmark] public Task DelegateOnce()=>Request("/api/1");
    [Benchmark] public Task DelegateTwice()=>Request("/api/2");

    private async Task Request(string path)
    {
        using var response=await client.GetAsync(path);
        if(response.StatusCode!=HttpStatusCode.NoContent)throw new InvalidOperationException(response.StatusCode.ToString());
    }

    [GlobalCleanup]
    public async Task Stop()
    {
        client.Dispose();
        await app.DisposeAsync();
        directory.Dispose();
        rsa.Dispose();
    }

    private sealed class Backend:HttpMessageHandler
    {
        public int Reads,Exchanges;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            Task.FromResult(Respond(request));

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if(request.Method==HttpMethod.Get)Reads++;else Exchanges++;
            object result=request.RequestUri!.AbsolutePath switch{
                "/oauth2/token"=>new{access_token="delegated",expires_in=300,scope="read"},
                "/user_management/organization_memberships"=>new{data=new[]{new {organization_id="sample",user_id="synthetic",status="active",role=new{slug="reader"}}}},
                "/authorization/organizations/sample/roles/reader"=>new{permissions=new[]{"read"}},
                _=>throw new InvalidOperationException()};
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(result)};
        }
    }
}
