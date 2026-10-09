using Microsoft.Azure.Cosmos;

public static class CosmosStore
{
    private static readonly Lazy<CosmosClient> _client = new(() =>
    {
        var endpoint = Env("COSMOS_ENDPOINT");
        var key = Env("COSMOS_KEY");
        return new CosmosClient(endpoint, key);
    });

    public static Container Container =>
        _client.Value.GetContainer(Env("COSMOS_DB"), Env("COSMOS_CONTAINER"));

    private static string Env(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing env var: {name}");
}
