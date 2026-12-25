using Microsoft.Extensions.Configuration;
using Xunit;

public class OwnerTests
{
    [Fact]
    public void ExactOwnerOverridesOnlyItsOwnRoute()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Campus:WorkflowEndpoint"] = "https://admin.example",
            ["Campus:WorkflowOwners:world-forge"] = "https://campus.example"
        }).Build();
        using var client = new WorkflowClient(config);
        Assert.Equal("campus.example", client.Owner("world-forge")!.Target);
        Assert.Equal("admin.example", client.Owner("governance")!.Target);
        Assert.Same(client.Owner("external-relations"), client.Owner("world-forge.other"));
    }

    [Theory]
    [InlineData("http://insecure.example")]
    [InlineData("https://user@host.example")]
    [InlineData("https://host.example/other")]
    public void UnsafeOwnerFailsClosed(string address)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Campus:WorkflowOwners:world-forge"] = address }).Build();
        Assert.Throws<InvalidOperationException>(() => new WorkflowClient(config));
    }
}
