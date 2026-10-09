using System.Net;
using System.Text;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

public class EnvCheck
{
    [Function("EnvCheck")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get")] HttpRequestData req)
    {
        var res = req.CreateResponse(HttpStatusCode.OK);
        res.Headers.Add("Content-Type", "text/plain; charset=utf-8");

        try
        {
            string secret   = Environment.GetEnvironmentVariable("JWT_SIGNING_SECRET") ?? "";
            string issuer   = Environment.GetEnvironmentVariable("JWT_ISSUER") ?? "";
            string audience = Environment.GetEnvironmentVariable("JWT_AUDIENCE") ?? "";
            string minutes  = Environment.GetEnvironmentVariable("JWT_MINUTES") ?? "";

            string fwr      = Environment.GetEnvironmentVariable("FUNCTIONS_WORKER_RUNTIME") ?? "";
            string fev      = Environment.GetEnvironmentVariable("FUNCTIONS_EXTENSION_VERSION") ?? "";
            string storage  = Environment.GetEnvironmentVariable("AzureWebJobsStorage") ?? "";

            var sb = new StringBuilder();
            sb.AppendLine("ok=true");
            sb.AppendLine($"secretLen={secret.Length}");
            sb.AppendLine($"issuer='{issuer}'");
            sb.AppendLine($"audience='{audience}'");
            sb.AppendLine($"minutes='{minutes}'");
            sb.AppendLine($"FUNCTIONS_WORKER_RUNTIME='{fwr}'");
            sb.AppendLine($"FUNCTIONS_EXTENSION_VERSION='{fev}'");
            sb.AppendLine($"AzureWebJobsStorageSet={(string.IsNullOrEmpty(storage) ? "false" : "true")}");

            await res.WriteStringAsync(sb.ToString());
            return res;
        }
        catch (Exception ex)
        {
            // Don’t hide it—return it (still text/plain).
            res.StatusCode = HttpStatusCode.InternalServerError;
            await res.WriteStringAsync("EnvCheck exception:\n" + ex);
            return res;
        }
    }
}
