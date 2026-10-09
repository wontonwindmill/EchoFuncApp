using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

public class Me
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Function("me")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "me")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            return await Json(req, HttpStatusCode.OK, new { userId });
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
