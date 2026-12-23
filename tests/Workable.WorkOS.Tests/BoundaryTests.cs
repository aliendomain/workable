using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Workable.Tests;

public sealed class BoundaryTests
{
    const string Authority="https://login.invalid",Api="https://host.invalid/api";
    static readonly Machine Machine=new("org","environment","/jobs",["submit"]);
    static ConnectOptions Settings=>new(Authority,null,"web","test","test",
        [new(Api,["web","web>first>last"])])
    {
        Organizations=["org","other"],Machines=new(){["batch"]=Machine},
        Destinations=new(){["api"]=new(Api,["read"])}
    };
    static WorkOSIdentity Verify(string client="batch",string sub="batch",string path="/jobs",string aud="environment",
        string org="org",string? act=null,bool user=false,int depth=4)
    {
        var claims=new ClaimsIdentity([new("client_id",client),new("sub",sub),new("iss",Authority),new("aud",aud),new("org_id",org)]);
        if(user)claims.AddClaim(new("sid","sid"));
        if(act!=null)claims.AddClaim(new("act",act));
        return WorkOSRegistration.Verify(new ClaimsPrincipal(claims),Settings with { MaxDepth=depth },path);
    }

    [Fact]
    public void PartitionIdentitiesAndRejectWrongMachineOrChain()
    {
        var o=Settings;
        o.Validate(false);
        var service=Verify();
        Assert.True(service.IsMachine);
        Assert.Equal("service:org:batch",o.Actor(service));
        const string act="""{"sub":"last","act":{"sub":"first"}}""";
        var user=Verify("web","amy","/api",Api,"other",act,true);
        Assert.Equal("user:other:amy",o.Actor(user));
        Assert.Equal("web>first>last",user.Delegation);
        Assert.Throws<UnauthorizedAccessException>(()=>Verify("web","amy","/api",Api,"other",
            """{"sub":"last","act":{"sub":"unlisted"}}""",true));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify("web","amy:other","/api",Api,"org",user:true));
        Assert.Throws<InvalidOperationException>(()=>(o with{Organizations=["org:other"]}).Validate(false));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify("web","amy","/api",Api,"org",act,true,1));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify(sub:"amy"));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify(org:"other"));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify("unknown","unknown"));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify(path:"/jobs2"));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify(aud:Api));
        Assert.Throws<UnauthorizedAccessException>(()=>Verify(act:act));
        foreach(var invalid in new[] {o with{Organization="org"},o with{Organizations=[" "]},o with{MaxDepth=0},
            o with{MaxDepth=17},o with{TimeoutSeconds=0},o with{TimeoutSeconds=121},o with{MaxConcurrency=0},o with{MaxConcurrency=1025},
            o with{Machines=new(){[" "]=Machine}}})
            Assert.Throws<InvalidOperationException>(()=>invalid.Validate(false));
        foreach(var binding in new[]{Machine with{Organization="foreign"},Machine with{Audience=""},
            Machine with{Path="jobs"},Machine with{Scopes=[]},Machine with{Scopes=[""]}})
            Assert.Throws<InvalidOperationException>(()=>(o with{Machines=new(){["batch"]=binding}}).Validate(false));
    }

    private sealed class Backend : HttpMessageHandler,IHttpClientFactory
    {
        public int Calls;
        public HttpStatusCode Status=HttpStatusCode.OK;
        public TaskCompletionSource? Block;
        public string Scope="read";
        public int Ttl=120;
        public HttpClient CreateClient(string name)=>new(this,false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if(Block!=null)await Block.Task.WaitAsync(ct);
            object body=req.RequestUri!.AbsolutePath switch
            {
                "/oauth2/token"=>new{access_token="ok",scope=Scope,expires_in=Ttl},
                "/user_management/organization_memberships"=>new{data=new[]{new{user_id="alice",organization_id="org",status="active",role=new{slug="reader"}}}},
                "/api/read"=>new {token=req.Headers.Authorization?.Parameter},
                _=>new{permissions=new[]{"read"}}
            };
            return new(Status){Content=JsonContent.Create(body)};
        }
    }

    [Fact]
    public async Task SharedDirectoryReadHonorsInvalidationAndCallerCancellation()
    {
        using var b=new Backend {Block=new()};
        using var memory=new MemoryCache(new MemoryCacheOptions());
        var grants=new Permissions(Settings with {PermissionCacheSeconds=30},b,memory);
        var first=grants.For("org","alice",default);
        var second=grants.For("org","alice",default);
        using var stop=new CancellationTokenSource();
        var cancelled=grants.For("org","alice",stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancelled);
        Assert.Equal(1,b.Calls);
        grants.Invalidate();
        b.Block.SetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>first);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>second);
        Assert.Equal(["read"],await grants.For("org","alice",default));
        Assert.Equal(["read"],await grants.For("org","alice",default));
        Assert.Equal(4,b.Calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>grants.For("other","alice",default));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ExpiredAuthorityStopsInFlightAndWaitingExchanges()
    {
        using var backend = new Backend { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var clock = new ManualClock();
        var identity = new WorkOSIdentity(Authority,"org","amy","web","web");
        var session = new WorkOSSession(identity, Settings, backend, "source",
            clock.Now.AddSeconds(10).UtcDateTime, default) { Clock = clock, Scopes = ["read"] };
        Task<string> Exchange() => session.Exchange("api", Api, session.ActorId, default);

        var active = Exchange();
        var waiting = Exchange();
        Assert.Equal(1, backend.Calls);
        clock.Now = clock.Now.AddSeconds(10);
        backend.Block.SetResult();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => active);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => waiting);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task CachedDelegationCannotOutliveTheInboundGrant()
    {
        using var backend = new Backend { Ttl = 120 };
        var clock = new ManualClock();
        var identity = new WorkOSIdentity(Authority,"org","amy","web","web");
        var session = new WorkOSSession(identity, Settings, backend, "source",
            clock.Now.AddSeconds(10).UtcDateTime, default) { Clock = clock, Scopes = ["read"] };
        Task<string> Exchange() => session.Exchange("api", Api, session.ActorId, default);

        Assert.Equal("ok", await Exchange());
        Assert.Equal("ok", await Exchange());
        Assert.Equal(1, backend.Calls);
        clock.Now = clock.Now.AddSeconds(6);
        Assert.Equal("ok", await Exchange());
        Assert.Equal(2, backend.Calls);
        clock.Now = clock.Now.AddSeconds(4);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Exchange());
        Assert.Equal(2, backend.Calls);
    }

    [Fact]
    public async Task DelegationBindsActorResourceLifetimeAndScope()
    {
        using var b=new Backend();
        var o=Settings;
        var user=new WorkOSIdentity(Authority,"org","amy","web","web");
        WorkOSSession Session(WorkOSIdentity id,string scope="read")=>new(id,o,b,"source",DateTime.UtcNow.AddMinutes(3),default){Scopes=[scope]};
        Task<string> Call(WorkOSSession s)=>s.Exchange("api",Api,s.ActorId,default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Call(Session(Verify())));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Call(Session(user,"other")));
        var session=Session(user);
        b.Block=new();
        var calls=Enumerable.Range(0,12).Select(_=>Call(session)).ToArray();
        b.Block.SetResult();
        Assert.All(await Task.WhenAll(calls),x=>Assert.Equal("ok",x));
        Assert.Equal(1,b.Calls);
        b.Scope="read write";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Call(Session(user)));
        b.Scope="read";b.Ttl=0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Call(Session(user)));
        b.Ttl=1;
        var shortSession=Session(user);
        await Call(shortSession); await Call(shortSession);
        Assert.Equal(5,b.Calls);
        var http=new HttpContextAccessor();
        var services=new ServiceCollection();
        services.AddSingleton(o);
        services.AddSingleton<IHttpContextAccessor>(http);
        services.AddHttpClient("delegated").AddWorkableDelegation("api").ConfigurePrimaryHttpMessageHandler(()=>b);
        using var provider=services.BuildServiceProvider();
        using var client=provider.GetRequiredService<IHttpClientFactory>().CreateClient("delegated");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.GetAsync(Api+"/read"));
        http.HttpContext=new DefaultHttpContext();
        http.HttpContext.Features.Set(session);
        foreach(var invalid in new[]{"https://other.invalid/api","https://user@host.invalid/api",Api+"2"})
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.GetAsync(invalid));
        Assert.Contains("ok",await client.GetStringAsync(Api+"/read"));
        http.HttpContext=null;
    }

    [Fact]
    public async Task CapacityAndTelemetryDoNotLeakTheSubject()
    {
        var traces = new System.Collections.Concurrent.ConcurrentBag<System.Diagnostics.Activity>();
        using var traceListener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source == WorkOSDiagnostics.Trace,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = traces.Add
        };
        System.Diagnostics.ActivitySource.AddActivityListener(traceListener);
        var outcomes=new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener=new MeterListener();
        listener.InstrumentPublished=(i,l)=>{if(i.Meter.Name=="Workable.WorkOS")l.EnableMeasurementEvents(i);};
        listener.SetMeasurementEventCallback<long>((_,_,tags,_)=>{
            foreach(var tag in tags)outcomes.Add(tag.Value!.ToString()!);
        });
        listener.Start();
        using var capacity=new ProviderCapacity(Settings with { MaxConcurrency=1 });
        using var b=new Backend{Block=new()};
        using var c=new HttpClient(new ProviderHandler(capacity){InnerHandler=b});
        using var stop=new CancellationTokenSource();
        var busy=c.GetAsync(Api+"/secret-subject",stop.Token);
        await Assert.ThrowsAsync<HttpRequestException>(()=>c.GetAsync(Api));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>busy);
        b.Block.SetResult();
        foreach(var status in new[]{HttpStatusCode.TooManyRequests,HttpStatusCode.Forbidden,HttpStatusCode.BadGateway,HttpStatusCode.OK})
        {
            b.Status=status;
            using var result=await c.PostAsync(Api,null);
            Assert.Equal(status,result.StatusCode);
        }
        foreach(var outcome in new[]{"capacity","rate_limited","denied","success","unavailable","cancelled_or_timeout"})
            Assert.Contains(outcome,outcomes);
        Assert.DoesNotContain(outcomes,s=>s.Contains("secret-subject"));
        Assert.Contains(traces, trace => trace.OperationName == "directory" &&
            Equals(trace.GetTagItem("outcome"), "cancelled_or_timeout"));
        Assert.DoesNotContain(traces.SelectMany(trace => trace.Tags),
            tag => tag.Value?.Contains("secret-subject") == true);
    }
}
