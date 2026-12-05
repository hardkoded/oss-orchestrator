using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OssOrchestrator.Agent;

/// <summary>The MCP server for local agents. It has no login, so it only listens on loopback.</summary>
public static class McpServer
{
    public const string DefaultUrl = "http://127.0.0.1:5391/mcp";

    public static async Task<WebApplication> StartAsync(string url, OrcContext orc)
    {
        var uri = new Uri(url);
        if (!uri.IsLoopback) throw new InvalidOperationException($"the MCP server only listens on loopback, not on {url}");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // A web page that points its own name at 127.0.0.1 (DNS rebinding) sends another Host, which is rejected.
        builder.Configuration["AllowedHosts"] = "127.0.0.1;localhost;[::1]";
        builder.WebHost.UseUrls(uri.GetLeftPart(UriPartial.Authority));
        // The default lifetime takes over Ctrl+C and stops only the server, so the agent would keep running.
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.Services.AddSingleton(orc);
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<OrcTools>();
        var app = builder.Build();
        // Only browsers send Origin, and no web page has business here.
        app.Use((context, next) =>
        {
            if (!context.Request.Headers.ContainsKey("Origin")) return next(context);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        app.MapMcp(uri.AbsolutePath);
        await app.StartAsync();
        return app;
    }

    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
