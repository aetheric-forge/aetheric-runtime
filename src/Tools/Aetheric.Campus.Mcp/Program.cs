using System.ComponentModel;
using ModelContextProtocol.Server;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5185");
}

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<CampusTools>();

var app = builder.Build();
// This disposable probe accepts local, non-browser clients only.
app.Use(async (context, next) =>
{
    if (context.Request.Headers.ContainsKey("Origin") ||
        context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next();
});
app.MapMcp("/mcp");
app.Run();

internal sealed class CampusTools
{
    [McpServerTool(Name = "campus_ping", ReadOnly = true)]
    [Description("Check that the Campus prototype responds.")]
    public static string Ping() => "pong";

    [McpServerTool(Name = "campus_capabilities", ReadOnly = true)]
    [Description("List the anonymous prototype tools.")]
    public static string Capabilities() => "campus_ping, campus_capabilities, campus_whoami";

    [McpServerTool(Name = "campus_whoami", ReadOnly = true)]
    [Description("Report the fixed anonymous identity of this unauthenticated prototype.")]
    public static string WhoAmI() => "anonymous";
}
