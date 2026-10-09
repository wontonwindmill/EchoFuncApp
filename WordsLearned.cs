using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

public class WordsLearned
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Function("words-learned-get")]
    public async Task<HttpResponseData> Get(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "words/learned")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);

            try
            {
                var resp = await CosmosStore.Container.ReadItemAsync<UserWordsDoc>(
                    id: userId,
                    partitionKey: new PartitionKey(userId));

                return await Json(req, HttpStatusCode.OK, new { words = resp.Resource.learnedWords });
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return await Json(req, HttpStatusCode.OK, new { words = Array.Empty<string>() });
            }
        }
        catch (SecurityTokenException e)
        {
            return await Json(req, HttpStatusCode.Unauthorized, new { error = e.Message });
        }
    }

    private class PostBody { public List<string>? words { get; set; } }

    [Function("words-learned-post")]
    public async Task<HttpResponseData> Post(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "words/learned")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);

            var body = await new StreamReader(req.Body).ReadToEndAsync();
            var parsed = JsonSerializer.Deserialize<PostBody>(body, JsonOpts);
            var incoming = parsed?.words?
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .Select(w => w.Trim())
                .ToList() ?? new List<string>();

            if (incoming.Count == 0)
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Body must include non-empty 'words' array" });

            UserWordsDoc doc;
            try
            {
                var existing = await CosmosStore.Container.ReadItemAsync<UserWordsDoc>(
                    id: userId,
                    partitionKey: new PartitionKey(userId));
                doc = existing.Resource;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                doc = new UserWordsDoc { id = userId, userId = userId };
            }

            var set = new HashSet<string>(doc.learnedWords);
            foreach (var w in incoming) set.Add(w);

            doc.learnedWords = set.ToList();

            await CosmosStore.Container.UpsertItemAsync(doc, new PartitionKey(userId));

            return await Json(req, HttpStatusCode.OK, new { total = doc.learnedWords.Count });
        }
        catch (SecurityTokenException e)
        {
            return await Json(req, HttpStatusCode.Unauthorized, new { error = e.Message });
        }
    }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
