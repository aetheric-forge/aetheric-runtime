using System.Net;
using System.Net.Http.Json;
using Aetheric.Provisioning.Keycloak;
using Aetheric.Provisioning.RabbitMq;
using Xunit;

namespace Aetheric.Provisioning.Tests;

public sealed class AdoptionProbeTests
{
    [Theory]
    [InlineData("saved", true, true)]
    [InlineData("rotated", true, false)]
    [InlineData("saved", false, false)]
    public async Task Registry_checks_the_existing_client_and_roles_without_repairing_them(
        string secret, bool granted, bool expected)
    {
        using var provider = new KeycloakResourceProvider(new("host", 443, "operator", "password"),
            new ReadOnlyHandler(granted));
        Assert.Equal(expected, await provider.VerifyClientAsync("realm", "university-registry", secret, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Post_office_requires_existing_scoped_permissions(bool granted)
    {
        using var provider = new RabbitMqResourceProvider(new("host", 15672, "operator", "password"),
            new ReadOnlyHandler(granted));
        Assert.Equal(granted, await provider.VerifyPermissionsAsync("campus", "campus-post-office", default));
    }

    private sealed class ReadOnlyHandler(bool granted) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                return Json(new { access_token = "token" });
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            return path switch
            {
                "/admin/realms/realm/clients?clientId=university-registry&exact=true" => Json(new[] { new { id = "registry" } }),
                "/admin/realms/realm/clients/registry/client-secret" => Json(new { value = "saved" }),
                "/admin/realms/realm/clients/registry/service-account-user" => Json(new { id = "service" }),
                "/admin/realms/realm/clients?clientId=realm-management&exact=true" => Json(new[] { new { id = "management" } }),
                "/admin/realms/realm/users/service/role-mappings/clients/management" =>
                    Json(new[] { new { name = "view-users" }, new { name = granted ? "manage-users" : "other" } }),
                "/api/permissions/campus/campus-post-office" =>
                    Json(new { configure = ".*", write = granted ? ".*" : "", read = ".*" }),
                _ => throw new InvalidOperationException(path)
            };
        }

        private static Task<HttpResponseMessage> Json<T>(T value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
    }
}
