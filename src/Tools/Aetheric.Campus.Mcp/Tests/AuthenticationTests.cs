using Aetheric.Campus.Admin;
using AethericForge.Runtime.Institutions.Campus.Participation;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public class AuthenticationTests : IDisposable
{
    const string Issuer = "https://sso.aethericforge.ca/realms/int.aethericforge.ca";
    const string Scope = "profile groups email";
    readonly RSA key = RSA.Create(2048);
    readonly WebApplicationFactory<Program> factory;
    readonly HttpClient client;
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();

    public AuthenticationTests()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("Campus:RequireMemberRole", "true").UseSetting("Campus:WorkflowEndpoint", "").UseSetting("Campus:Journal", Path.Combine(directory.FullName, "participation.json")).ConfigureServices(services => services.Configure<JwtBearerOptions>("Bearer", options =>
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer,
                    SigningKeys = { new RsaSecurityKey(key.ExportParameters(false)) }
                })));
        client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
    }

    string Token(string scenario)
    {
        using var other = RSA.Create(2048);
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> { ["sub"] = "test-sub", ["azp"] = "test-client" };
        claims["scope"] = scenario == "scope only" ? "campus:identity:read" : Scope;
        if (scenario is "/forge-admins" or "forge-admins" or "/unit/forge-admins" or "/forge-admin")
            claims["groups"] = new[] { scenario };
        else if (scenario == "legacy claim")
            claims["campus_permission"] = new[] { "campus:identity:read" };
        else if (scenario is not ("missing permission" or "scope only"))
            claims["realm_access"] = scenario switch
            {
                "admin role only" => new Dictionary<string, object> { ["roles"] = new[] { "forge-admin", "forge-admins" } },
                "scalar roles" => new Dictionary<string, object> { ["roles"] = "campus:identity:read" },
                "permission only" => new Dictionary<string, object> { ["roles"] = new[] { "campus:identity:read" } },
                "composite only" => new Dictionary<string, object> { ["roles"] = new[] { "campus-member" } },
                "similar permission" => new Dictionary<string, object> { ["roles"] = new[] { "campus:identity:reader" } },
                _ => new Dictionary<string, object> { ["roles"] = new[] { "campus-member", "campus:identity:read" } }
            };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = scenario == "issuer" ? "https://invalid.example" : Issuer,
            Audience = scenario == "audience" ? "other" : "campus-mcp",
            Claims = claims,
            IssuedAt = now.AddMinutes(-10),
            NotBefore = now.AddMinutes(scenario == "future" ? 1 : -10),
            Expires = now.AddMinutes(scenario == "expired" ? -1 : 5),
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(scenario == "signature" ? other : key), SecurityAlgorithms.RsaSha256)
        });
    }

    [Theory]
    [InlineData("missing", 401)]
    [InlineData("malformed", 401)]
    [InlineData("signature", 401)]
    [InlineData("issuer", 401)]
    [InlineData("expired", 401)]
    [InlineData("future", 401)]
    [InlineData("audience", 401)]
    [InlineData("scalar roles", 403)]
    [InlineData("legacy claim", 403)]
    [InlineData("/unit/forge-admins", 403)]
    [InlineData("/forge-admin", 403)]
    [InlineData("admin role only", 403)]
    [InlineData("permission only", 403)]
    [InlineData("composite only", 403)]
    [InlineData("scope only", 403)]
    [InlineData("missing permission", 403)]
    [InlineData("similar permission", 403)]
    public async Task RejectsUnauthorizedRequests(string scenario, int status)
    {
        if (scenario != "missing")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                scenario == "malformed" ? "broken" : Token(scenario));
        foreach (var method in new[] { "initialize", "tools/list", "tools/call", "notifications/initialized" })
        {
            using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method });
            Assert.Equal((HttpStatusCode)status, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("/forge-admins")]
    [InlineData("forge-admins")]
    public async Task AdministratorGroupEntersWithoutRealmRoles(string group)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(group));
        using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task DisabledGatePreservesIdentityOnlyAccess()
    {
        using var legacy = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Campus:CompareMemberRole", "true").UseSetting("Campus:RequireMemberRole", "false"));
        using var caller = legacy.CreateClient();
        caller.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("permission only"));
        using var response = await caller.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        response.EnsureSuccessStatusCode();
    }

    async Task<JsonElement> Call(string name = "campus_whoami", object? arguments = null)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("valid"));
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name, arguments = arguments ?? new { } }
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = body.Split('\n').First(line => line.StartsWith("data:") && line.Contains("result"))[5..];
        using var reply = JsonDocument.Parse(body);
        var text = reply.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
        using var identity = JsonDocument.Parse(text!);
        return identity.RootElement.Clone();
    }

    [Fact]
    public async Task WhoAmIReturnsValidatedClaims()
    {
        var id = Guid.NewGuid();
        var member = Guid.NewGuid();
        await Administration.ApplyAsync(directory.FullName, 0, [
            new RegisterPrincipal(id, PrincipalKind.Human),
            new BindIdentity(id, new(Issuer, "test-sub")),
            new Admit(member, id, "campus", "Human", "", null, null)
        ], default);
        var identity = await Call();
        Assert.Equal("Active", identity.GetProperty("resolution").GetString());
        Assert.Equal(member, identity.GetProperty("participant").GetProperty("id").GetGuid());
        Assert.Equal("NoParticipation", (await Call(arguments: new { institution = "other" })).GetProperty("resolution").GetString());
        Assert.Equal("test-sub", identity.GetProperty("sub").GetString());
        Assert.Equal("test-client", identity.GetProperty("azp").GetString());
        Assert.Equal(Scope, identity.GetProperty("scope").GetString());
    }

    [Fact]
    public async Task WhoAmIResolvesSponsoredAgentInWorldForge()
    {
        var human = Guid.NewGuid();
        var sponsor = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var member = Guid.NewGuid();
        const string institution = "world-forge";
        await Administration.ApplyAsync(directory.FullName, 0, [
            new RegisterPrincipal(human, PrincipalKind.Human),
            new Admit(sponsor, human, institution, "Sponsor", "", null, null),
            new RegisterPrincipal(agent, PrincipalKind.Agentic),
            new BindIdentity(agent, new(Issuer, "test-sub")),
            new Admit(member, agent, institution, "Agent", "", sponsor, null)
        ], default);
        var identity = await Call(arguments: new { institution });
        Assert.Equal("Active", identity.GetProperty("resolution").GetString());
        Assert.Equal(agent, identity.GetProperty("principalId").GetGuid());
        var participation = identity.GetProperty("participant");
        Assert.Equal(member, participation.GetProperty("id").GetGuid());
        Assert.Equal("Agentic", participation.GetProperty("classification").GetString());
        Assert.Equal(sponsor, participation.GetProperty("sponsor").GetGuid());
    }

    [Fact]
    public async Task AuthenticationDoesNotRegisterOrAuthorize()
    {
        await Administration.ApplyAsync(directory.FullName, 0, [
            new RegisterPrincipal(Guid.NewGuid(), PrincipalKind.Service)
        ], default);
        Assert.Equal("UnknownPrincipal", (await Call()).GetProperty("resolution").GetString());
        Assert.Equal("NotEvaluated", (await Call("campus_capabilities")).GetProperty("institutionalPermissions").GetString());
        Assert.Single((await Journal.ReadAsync(Path.Combine(directory.FullName, "participation.json"), default)).Entries);
    }

    [Fact]
    public async Task InstitutionalToolsFailClosedWithoutAnOwnerEndpoint()
    {
        var tools = (await Call("campus_capabilities")).GetProperty("tools").EnumerateArray()
            .Select(t => t.GetString()).ToArray();
        Assert.Contains("campus_query", tools);
        Assert.Contains("campus_execute", tools);
        const string institution = "governance";
        var replies = new[] {
            await Call("campus_capabilities", new { institution }),
            await Call("campus_query", new { institution, capability = "governance.councils" }),
            await Call("campus_query", new { institution, capability = "governance.councils", parameters = new { limit = 2 } }),
            await Call("campus_execute", new { institution, capability = "governance.create",
                command = new { Version = 0, Action = "create" } })
        };
        var correlations = new HashSet<Guid>();
        foreach (var reply in replies)
        {
            Assert.Equal("Unavailable", reply.GetProperty("error").GetString());
            Assert.True(correlations.Add(reply.GetProperty("correlation").GetGuid()));
            Assert.False(reply.TryGetProperty("result", out _));
        }
    }

    public void Dispose()
    {
        client.Dispose();
        factory.Dispose();
        key.Dispose();
        directory.Delete(true);
    }
}
