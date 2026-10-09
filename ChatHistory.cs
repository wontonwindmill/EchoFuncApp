using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

public class ChatHistory
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    // ---- GET /chat/history/{npcId} ─────────────────────────────────────────
    // Returns all stored sessions for this user + NPC.

    [Function("chat-history-get")]
    public async Task<HttpResponseData> Get(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "chat/history/{npcId}")] HttpRequestData req,
        string npcId)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            var docId = DocId(userId, npcId);

            try
            {
                var resp = await CosmosStore.Container.ReadItemAsync<NpcChatHistoryDoc>(
                    id: docId,
                    partitionKey: new PartitionKey(userId));

                return await Json(req, HttpStatusCode.OK, new { sessions = resp.Resource.sessions });
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return await Json(req, HttpStatusCode.OK, new { sessions = Array.Empty<object>() });
            }
        }
        catch (SecurityTokenException e)
        {
            return await Json(req, HttpStatusCode.Unauthorized, new { error = e.Message });
        }
    }

    // ---- POST /chat/history/{npcId} ────────────────────────────────────────
    // Appends a completed session. Body: ChatSessionRecord JSON.

    [Function("chat-history-post")]
    public async Task<HttpResponseData> Post(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "chat/history/{npcId}")] HttpRequestData req,
        string npcId)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);

            var body = await new StreamReader(req.Body).ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(body))
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Empty body" });

            ChatSessionRecord? session;
            try { session = JsonSerializer.Deserialize<ChatSessionRecord>(body, JsonOpts); }
            catch { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid JSON" }); }

            if (session == null || string.IsNullOrWhiteSpace(session.sessionId))
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Missing sessionId" });

            if (session.messages == null || session.messages.Count == 0)
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Session has no messages" });

            var docId = DocId(userId, npcId);

            NpcChatHistoryDoc doc;
            try
            {
                var existing = await CosmosStore.Container.ReadItemAsync<NpcChatHistoryDoc>(
                    id: docId,
                    partitionKey: new PartitionKey(userId));
                doc = existing.Resource;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                doc = new NpcChatHistoryDoc { id = docId, userId = userId, npcId = npcId };
            }

            // Replace if session already exists (e.g. retry), otherwise append
            var idx = doc.sessions.FindIndex(s => s.sessionId == session.sessionId);
            if (idx >= 0)
                doc.sessions[idx] = session;
            else
                doc.sessions.Add(session);

            await CosmosStore.Container.UpsertItemAsync(doc, new PartitionKey(userId));

            return await Json(req, HttpStatusCode.OK, new { total = doc.sessions.Count });
        }
        catch (SecurityTokenException e)
        {
            return await Json(req, HttpStatusCode.Unauthorized, new { error = e.Message });
        }
    }

    private static string DocId(string userId, string npcId) => $"{userId}_{npcId}_history";

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
