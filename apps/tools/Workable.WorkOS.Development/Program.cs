namespace Workable.Development;

internal static class DevelopmentHost
{
    public static void Main(string[] args)
    {
        if (args is ["--version"]) { Console.WriteLine(System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(DevelopmentHost).Assembly)!.InformationalVersion.Split('+')[0]); return; }
        if (args is ["start","--config",var config])
        {
            var builder=WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName="Development" });
            builder.Configuration.AddJsonFile(Path.GetFullPath(config),false,false).AddEnvironmentVariables("WORKOS_DEV_");
            Build(builder).Run();
            return;
        }
        Build(WebApplication.CreateBuilder(args)).Run();
    }

    internal static WebApplication Build(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (!builder.Environment.IsDevelopment() || config["Kestrel:Endpoints"] != null ||
            config.GetSection("Kestrel:Endpoints").Exists())
            throw new InvalidOperationException("Only supported on a development loopback host.");
        var port = config.GetValue("Port",7273);
        builder.WebHost.UseUrls($"https://localhost:{port}");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddHttpClient("loopback").RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });
        var app = builder.Build();
        app.Use(async (http,next) =>
        {
            if (http.Request.Host.Value != $"localhost:{port}" || !http.Request.IsHttps)
            {
                http.Response.StatusCode = 400;
                return;
            }
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers["Referrer-Policy"]="strict-origin";
            try { await next(); }
            catch (Exception) when (!http.Response.HasStarted)
            {
                http.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        });
        if (config["Mode"] == "Studio") Studio.Map(app);
        else if (config["Mode"] == "Simulator") Simulator.Map(app,$"https://localhost:{port}");
        else throw new InvalidOperationException("Specify Simulator or Studio.");
        return app;
    }
}
