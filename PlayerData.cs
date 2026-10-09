using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

// Uses the existing container and /userId partition. These document IDs do not
// overlap learned-word or chat-history documents. No container migration.
public class PlayerData
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly Regex RequestId = new("^[a-zA-Z0-9_-]{1,100}$");

    [Function("feedback-get")]
    public async Task<HttpResponseData> GetFeedback(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "feedback")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            QueryHelpers.ParseQuery(req.Url.Query).TryGetValue("cursor", out var cursorValues);
            var cursor = cursorValues.FirstOrDefault();
            if (cursor?.Length > 20000) return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid cursor" });
            var query = new QueryDefinition("SELECT * FROM c WHERE c.type = 'feedback' AND c.userId = @userId ORDER BY c.createdAt DESC")
                .WithParameter("@userId", userId);
            using var iterator = CosmosStore.Container.GetItemQueryIterator<UserFeedbackDoc>(query,
                continuationToken: string.IsNullOrEmpty(cursor) ? null : cursor,
                requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(userId), MaxItemCount = 20 });
            var page = await iterator.ReadNextAsync();
            return await Json(req, HttpStatusCode.OK, new {
                entries = page.Select(d => new { id = d.feedbackId, d.text, d.createdAt }),
                continuationToken = page.ContinuationToken
            });
        }
        catch (SecurityTokenException) { return await Unauthorized(req); }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.BadRequest)
        { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid cursor" }); }
    }

    private class FeedbackBody { public string? id { get; set; } public string? text { get; set; } }

    [Function("feedback-post")]
    public async Task<HttpResponseData> PostFeedback(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "feedback")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            var body = await Read<FeedbackBody>(req);
            var text = body?.text?.Trim();
            if (body?.id == null || !RequestId.IsMatch(body.id) || string.IsNullOrEmpty(text) || text.Length > 5000)
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Include an id and 1–5000 characters of feedback" });
            var doc = new UserFeedbackDoc { id = $"{userId}_feedback_{body.id}", userId = userId,
                feedbackId = body.id, text = text, createdAt = DateTimeOffset.UtcNow.ToString("O") };
            try { await CosmosStore.Container.CreateItemAsync(doc, new PartitionKey(userId)); }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                // An acknowledgement may have been lost. The same client id is
                // safe to retry, without appending another feedback entry.
                doc = (await CosmosStore.Container.ReadItemAsync<UserFeedbackDoc>(doc.id, new PartitionKey(userId))).Resource;
                if (doc.text != text) return await Json(req, HttpStatusCode.Conflict, new { error = "Feedback id already used" });
            }
            return await Json(req, HttpStatusCode.OK, new { id = doc.feedbackId, doc.text, doc.createdAt });
        }
        catch (SecurityTokenException) { return await Unauthorized(req); }
        catch (JsonException) { return await InvalidBody(req); }
    }

    [Function("quest-progress-get")]
    public async Task<HttpResponseData> GetProgress(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "quests/progress")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            try
            {
                var existing = await CosmosStore.Container.ReadItemAsync<UserQuestProgressDoc>($"{userId}_quest_progress", new PartitionKey(userId));
                return await ProgressResponse(req, existing.Resource);
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            { return await Json(req, HttpStatusCode.OK, new { progress = (object?)null, revision = 0, mutationId = (string?)null }); }
        }
        catch (SecurityTokenException) { return await Unauthorized(req); }
    }

    private class ProgressBody
    {
        public QuestProgressData? progress { get; set; }
        public long revision { get; set; }
        public string? mutationId { get; set; }
    }

    [Function("quest-progress-put")]
    public async Task<HttpResponseData> PutProgress(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "quests/progress")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            var body = await Read<ProgressBody>(req);
            if (body?.mutationId == null || !RequestId.IsMatch(body.mutationId) || body.revision < 0 || !ValidProgress(body.progress))
                return await InvalidBody(req);
            var id = $"{userId}_quest_progress";
            ItemResponse<UserQuestProgressDoc>? existing = null;
            try { existing = await CosmosStore.Container.ReadItemAsync<UserQuestProgressDoc>(id, new PartitionKey(userId)); }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
            if (existing?.Resource.mutationId == body.mutationId) return await ProgressResponse(req, existing.Resource);
            if ((existing?.Resource.revision ?? 0) != body.revision) return await Conflict(req);

            var doc = new UserQuestProgressDoc { id = id, userId = userId, progress = body.progress!,
                revision = body.revision + 1, mutationId = body.mutationId, updatedAt = DateTimeOffset.UtcNow.ToString("O") };
            try
            {
                if (existing == null) await CosmosStore.Container.CreateItemAsync(doc, new PartitionKey(userId));
                else await CosmosStore.Container.ReplaceItemAsync(doc, id, new PartitionKey(userId),
                    new ItemRequestOptions { IfMatchEtag = existing.ETag });
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict || e.StatusCode == HttpStatusCode.PreconditionFailed)
            { return await Conflict(req); }
            return await ProgressResponse(req, doc);
        }
        catch (SecurityTokenException) { return await Unauthorized(req); }
        catch (JsonException) { return await InvalidBody(req); }
    }

    private static bool ValidProgress(QuestProgressData? value) => value != null
        && value.completed != null && value.completed.Count <= 500 && value.completed.Keys.All(k => k.Length is > 0 and <= 100)
        && value.inventory != null && value.inventory.Count <= 200 && value.inventory.All(s => s != null && s.Length is > 0 and <= 200)
        && value.festivalChoices != null && value.festivalChoices.All(kv => kv.Key switch {
            "mooncakeExtra" => kv.Value is "pork" or "red_bean" or "lotus" or "salted_yolk",
            "fruitExtra" => kv.Value is "grapes" or "pears", _ => false });

    private static async Task<T?> Read<T>(HttpRequestData req)
    {
        using var reader = new StreamReader(req.Body);
        var buffer = new char[65537];
        var length = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        if (length > 65536) throw new JsonException("Body too large");
        return JsonSerializer.Deserialize<T>(new string(buffer, 0, length), JsonOpts);
    }
    private static Task<HttpResponseData> ProgressResponse(HttpRequestData req, UserQuestProgressDoc doc) =>
        Json(req, HttpStatusCode.OK, new { doc.progress, doc.revision, doc.mutationId });
    private static Task<HttpResponseData> Conflict(HttpRequestData req) => Json(req, HttpStatusCode.Conflict, new { error = "Progress changed on another device" });
    private static Task<HttpResponseData> InvalidBody(HttpRequestData req) => Json(req, HttpStatusCode.BadRequest, new { error = "Invalid request body" });
    private static Task<HttpResponseData> Unauthorized(HttpRequestData req) => Json(req, HttpStatusCode.Unauthorized, new { error = "Sign in required" });
    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object body)
    {
        var response = req.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json");
        await response.WriteStringAsync(JsonSerializer.Serialize(body, JsonOpts));
        return response;
    }
}

public class UserFeedbackDoc
{
    public string id { get; set; } = "";
    public string userId { get; set; } = "";
    public string type { get; set; } = "feedback";
    public string feedbackId { get; set; } = "";
    public string text { get; set; } = "";
    public string createdAt { get; set; } = "";
}
public class QuestProgressData
{
    public Dictionary<string, bool> completed { get; set; } = new();
    public List<string> inventory { get; set; } = new();
    public Dictionary<string, string> festivalChoices { get; set; } = new();
}
public class UserQuestProgressDoc
{
    public string id { get; set; } = "";
    public string userId { get; set; } = "";
    public string type { get; set; } = "quest-progress";
    public QuestProgressData progress { get; set; } = new();
    public long revision { get; set; }
    public string mutationId { get; set; } = "";
    public string updatedAt { get; set; } = "";
}
