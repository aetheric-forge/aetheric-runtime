using Institutional.Transport.V1;
using Grpc.Core;
using Grpc.Net.Client;
using System.Text.Json;

internal sealed class WorkflowClient : IDisposable
{
    readonly GrpcChannel? fallback;
    internal WorkflowClient(string institution, GrpcChannel owner, GrpcChannel? fallback = null)
    {
        owners.Add(institution, owner);
        this.fallback = fallback;
    }
    readonly Dictionary<string, GrpcChannel> owners = new(StringComparer.Ordinal);

    public WorkflowClient(IConfiguration config)
    {
        if (config["Campus:WorkflowEndpoint"] is { Length: > 0 } address) fallback = Connect(address);
        foreach (var owner in config.GetSection("Campus:WorkflowOwners").GetChildren())
            owners.Add(owner.Key, Connect(owner.Value ?? throw new InvalidOperationException("Missing workflow owner.")));
    }

    static GrpcChannel Connect(string address)
    {
        var uri = new Uri(address, UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "" || uri.PathAndQuery != "/" || uri.Fragment != "" || uri.Query != "")
            throw new InvalidOperationException("WorkflowEndpoint requires an HTTPS origin.");
        return GrpcChannel.ForAddress(uri, new GrpcChannelOptions {
            HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false },
            DisposeHttpClient = true
        });
    }

    internal GrpcChannel? Owner(string institution) => owners.TryGetValue(institution, out var owner) ? owner : fallback;

    public enum Operation { Discover, Query, Execute }

    public async Task<object> Call(HttpContext http, Operation operation, string institution, CancellationToken ct,
        string capability = "", JsonElement? command = null)
    {
        var correlation = Guid.NewGuid().ToString("D");
        object Failure(StatusCode error) => new { correlation, error = error.ToString() };

        if (string.IsNullOrWhiteSpace(institution) || operation != Operation.Discover && string.IsNullOrWhiteSpace(capability))
            return Failure(StatusCode.InvalidArgument);
        // Never retry an owner's denial or outage against a different authority.
        var channel = Owner(institution);
        if (channel == null) return Failure(StatusCode.Unavailable);
        var request = new Request { Institution = institution, Capability = capability, Correlation = correlation,
            CommandJson = command?.GetRawText() ?? "" };
        var client = new InstitutionalWorkflow.InstitutionalWorkflowClient(channel);
        var options = new CallOptions(new Metadata { { "authorization", http.Request.Headers.Authorization.ToString() } },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);
        try
        {
            using var call = operation switch
            {
                Operation.Discover => client.DiscoverAsync(request, options),
                Operation.Query => client.QueryAsync(request, options),
                Operation.Execute => client.ExecuteAsync(request, options),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            var reply = await call.ResponseAsync;
            if (reply.Correlation != correlation) return Failure(StatusCode.DataLoss);
            if (reply.ApplicationCode.Length != 0)
                return new { correlation, error = reply.Conflict ? "ApplicationConflict" : "ApplicationValidation", code = reply.ApplicationCode };
            return new { correlation, result = JsonSerializer.Deserialize<JsonElement>(reply.ResultJson) };
        }
        catch (RpcException e) { return Failure(e.StatusCode); }
        catch (JsonException) { return Failure(StatusCode.DataLoss); }
    }

    public void Dispose()
    {
        fallback?.Dispose();
        foreach (var owner in owners.Values) owner.Dispose();
    }
}
