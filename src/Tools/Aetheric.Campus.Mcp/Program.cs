using AethericForge.Runtime.Institutions.Campus.Participation;
using System.ComponentModel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Server;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5185");
}

const string issuer = "https://sso.aethericforge.ca/realms/int.aethericforge.ca";
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = issuer;
        options.MapInboundClaims = false;
        options.IncludeErrorDetails = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = "campus-mcp",
            IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });
var compareMember = builder.Configuration.GetValue<bool>("Campus:CompareMemberRole");
var requireMember = builder.Configuration.GetValue<bool>("Campus:RequireMemberRole");
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("CampusIdentity", policy => policy
        .RequireAuthenticatedUser()
        .RequireAssertion(context =>
        {
            if (context.User.Identities.ToArray() is not [var identity]) return false;
            if (identity.IsAuthenticated && identity.FindAll("groups").Any(c => c.Value is "/forge-admins" or "forge-admins"))
                return true;
            var roles = RealmRoles.Read(identity);
            if (!roles.Contains("campus:identity:read", StringComparer.Ordinal)) return false;
            var member = roles.Contains("campus-member", StringComparer.Ordinal);
            if (compareMember && !member && context.Resource is HttpContext http)
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Campus.Entry")
                    .LogWarning("MCP identity permission without campus-member");
            return !requireMember || member;
        }));
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<WorkflowClient>();
builder.Services.AddSingleton<ICampusIdentity>(_ => new CampusIdentity(builder.Configuration["Campus:Journal"]));
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<CampusTools>();

var app = builder.Build();
// This adapter accepts local, non-browser clients only.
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
app.UseAuthentication();
app.UseAuthorization();
app.MapMcp("/mcp").RequireAuthorization("CampusIdentity");
app.Run();

internal sealed class CampusTools
{
    [McpServerTool(Name = "campus_ping", ReadOnly = true)]
    [Description("Check that the Campus prototype responds.")]
    public static string Ping() => "pong";

    [McpServerTool(Name = "campus_capabilities", ReadOnly = true)]
    [Description("Supply an institution to discover eligible capabilities and contracts. Invocation requires fresh authorization. Omit for transport tools.")]
    public static async Task<object> Capabilities(IHttpContextAccessor accessor, WorkflowClient workflow,
        CancellationToken cancellationToken, string? institution = null)
    {
        if (institution == null) return new
        {
            tools = new[] { "campus_ping", "campus_capabilities", "campus_whoami", "campus_query", "campus_execute" },
            institutionalPermissions = "NotEvaluated"
        };
        return await workflow.Call(accessor.HttpContext!, WorkflowClient.Operation.Discover, institution, cancellationToken);
    }

    [McpServerTool(Name = "campus_query", ReadOnly = true)]
    [Description("Run a discovered query. Supply parameters as described by its input contract.")]
    public static Task<object> Query(IHttpContextAccessor accessor, WorkflowClient workflow, string institution,
        string capability, CancellationToken cancellationToken, System.Text.Json.JsonElement? parameters = null) =>
        workflow.Call(accessor.HttpContext!, WorkflowClient.Operation.Query, institution, cancellationToken, capability, parameters);

    [McpServerTool(Name = "campus_execute", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("Submit the discovered command object once. Follow its operation ID and retry constraints.")]
    public static Task<object> Execute(IHttpContextAccessor accessor, WorkflowClient workflow, string institution,
        string capability, System.Text.Json.JsonElement command, CancellationToken cancellationToken) =>
        workflow.Call(accessor.HttpContext!, WorkflowClient.Operation.Execute, institution, cancellationToken, capability, command);

    [McpServerTool(Name = "campus_whoami", ReadOnly = true)]
    [Description("Resolve your institutional identity. Supply institution when multiple affiliations exist.")]
    public static async Task<object> WhoAmI(IHttpContextAccessor accessor, ICampusIdentity campus,
        CancellationToken cancellationToken, string? institution = null)
    {
        var http = accessor.HttpContext!;
        var user = http.User;
        var subjects = user.FindAll("sub").ToArray();
        var sub = subjects.Length == 1 ? subjects[0].Value : null;
        var azp = user.FindFirst("azp")?.Value;
        var authentication = new Authentication(new(user.FindFirst("iss")!.Value, sub ?? ""),
            azp, user.FindFirst("sid")?.Value, http.TraceIdentifier);
        var result = await campus.ResolveAsync(authentication, institution, cancellationToken);
        var member = result.Participant;
        return new
        {
            sub, azp,
            scope = string.Join(" ", user.FindAll("scope").Select(c => c.Value)),
            resolution = result.Status.ToString(),
            principalId = result.Principal?.Id,
            principalStatus = result.Principal?.State.ToString(),
            participant = member == null ? null : new
            {
                member.Id, member.Institution, classification = member.Classification.ToString(),
                status = member.State.ToString(), member.Sponsor, member.Operator
            }
        };
    }
}

public partial class Program { }
