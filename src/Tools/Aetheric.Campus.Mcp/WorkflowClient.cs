using Institutional.Transport.V1;
using Grpc.Core;
using Grpc.Net.Client;
using System.Text.Json;

internal sealed class WorkflowClient : IDisposable
{
    readonly GrpcChannel? channel;

    public WorkflowClient(IConfiguration config)
    {
        if (config["Campus:WorkflowEndpoint"] is not { Length: > 0 } address) return;
        var uri = new Uri(address);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "" || uri.PathAndQuery != "/" || uri.Fragment != "")
            throw new InvalidOperationException("WorkflowEndpoint requires an HTTPS origin.");
        channel = GrpcChannel.ForAddress(uri, new GrpcChannelOptions {
            HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false },
            DisposeHttpClient = true
        });
    }

    public enum Operation { Discover, Query, Execute }

    public async Task<object> Call(HttpContext http, Operation operation, string institution, CancellationToken ct,
        string capability = "", JsonElement? command = null)
    {
        var correlation = Guid.NewGuid().ToString("D");
        object Failure(StatusCode error) => new { correlation, error = error.ToString() };
        if (channel == null) return Failure(StatusCode.Unavailable);
        if (string.IsNullOrWhiteSpace(institution) || operation != Operation.Discover && string.IsNullOrWhiteSpace(capability))
            return Failure(StatusCode.InvalidArgument);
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
            return new { correlation, result = JsonSerializer.Deserialize<JsonElement>(reply.ResultJson) };
        }
        catch (RpcException e) { return Failure(e.StatusCode); }
        catch (JsonException) { return Failure(StatusCode.DataLoss); }
    }

    public void Dispose() => channel?.Dispose();
}
