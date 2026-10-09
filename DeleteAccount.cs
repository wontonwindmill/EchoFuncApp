using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

// DELETE /api/account: permanently removes everything stored for the signed-in
// player. Every user document (learned words, chat history, quest progress,
// feedback) lives in the /userId partition, so emptying it deletes the account.
// The App Store and Google Play both require in-app account deletion.
public class DeleteAccount
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Function("account-delete")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "account")] HttpRequestData req)
    {
        string userId;
        try { userId = AuthHelpers.RequireUserIdFromRequest(req); }
        catch (SecurityTokenException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Sign in required" }); }

        var partition = new PartitionKey(userId);
        var deleted = 0;
        using var iterator = CosmosStore.Container.GetItemQueryIterator<IdOnly>(
            new QueryDefinition("SELECT c.id FROM c"),
            requestOptions: new QueryRequestOptions { PartitionKey = partition });
        while (iterator.HasMoreResults)
        {
            foreach (var item in await iterator.ReadNextAsync())
            {
                try { await CosmosStore.Container.DeleteItemStreamAsync(item.id, partition); deleted++; }
                catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
            }
        }

        return await Json(req, HttpStatusCode.OK, new { deleted });
    }

    private class IdOnly { public string id { get; set; } = ""; }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
