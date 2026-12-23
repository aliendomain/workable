using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Workable;

/// <summary>Explicitly evict local membership and role mappings after a trusted directory change.</summary>
public interface IWorkOSPermissionCache
{
    void Invalidate();
}

/// <summary>Authenticated request metadata. Never use a saved snapshot to authorize another request.</summary>
public sealed record WorkOSContext(WorkOSIdentity Identity, string ActorId, IReadOnlyList<string> Permissions);

internal static class WorkOSDiagnostics
{
    internal static readonly Meter Meter = new("Workable.WorkOS");
    internal static readonly ActivitySource Trace = new("Workable.WorkOS");
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("workos.events");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("workos.duration","ms");

    internal static void Report(string operation, string outcome, long start = 0)
    {
        TagList tags = new() { { "operation", operation }, { "outcome", outcome } };
        Events.Add(1, tags);
        if (start != 0) Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tags);
    }
}

internal sealed class ProviderCapacity(ConnectOptions options) : IDisposable
{
    internal SemaphoreSlim Slots { get; } = new(options.MaxConcurrency);
    public void Dispose() => Slots.Dispose();
}

internal sealed class ProviderHandler(ProviderCapacity capacity) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var operation = request.Method == HttpMethod.Get ? "directory" : "exchange";
        var start = Stopwatch.GetTimestamp();
        using var activity = WorkOSDiagnostics.Trace.StartActivity(operation);
        if (!capacity.Slots.Wait(0, token))
        {
            WorkOSDiagnostics.Report(operation,"capacity");
            throw new HttpRequestException("WorkOS capacity exhausted.");
        }
        var outcome = "unavailable";
        try
        {
            var response = await base.SendAsync(request, token);
            outcome = response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "rate_limited",
                >= HttpStatusCode.InternalServerError => "unavailable",
                _ when response.IsSuccessStatusCode => "success",
                _ => "denied"
            };
            return response;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled_or_timeout";
            throw;
        }
        finally
        {
            capacity.Slots.Release();
            activity?.SetTag("outcome",outcome);
            WorkOSDiagnostics.Report(operation,outcome,start);
        }
    }
}

public static class WorkOSHttpClients
{
    /// <summary>Attach request-bound delegation to a named or typed client. Redirects are disabled.</summary>
    public static IHttpClientBuilder AddWorkableDelegation(this IHttpClientBuilder builder, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        return builder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
            .AddHttpMessageHandler(sp => new DelegatingAccess(sp.GetRequiredService<IHttpContextAccessor>(),
                sp.GetRequiredService<ConnectOptions>().Destinations[destination],destination));
    }
}

internal sealed class DelegatingAccess(IHttpContextAccessor accessor, Destination target, string name) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var session = accessor.HttpContext?.Features.Get<WorkOSSession>() ?? throw new UnauthorizedAccessException();
        var uri = request.RequestUri!;
        var allowed = new Uri(target.Resource);
        if (uri.GetLeftPart(UriPartial.Authority) != allowed.GetLeftPart(UriPartial.Authority)
            || uri.UserInfo.Length != 0
            || !new PathString(uri.AbsolutePath).StartsWithSegments(new PathString(allowed.AbsolutePath.TrimEnd('/')), StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await session.Exchange(name,target.Resource,session.ActorId,token));
        try { return await base.SendAsync(request,token); }
        finally { request.Headers.Authorization = null; }
    }
}
