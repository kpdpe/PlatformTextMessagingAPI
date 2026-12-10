using ScanPay.DataModel.Model;
using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]
namespace ScanPay.Lambda.GetTextMessageAnalytics
{
    public class Function : BaseLambdaClient
    {
        public async Task<object?> FunctionHandler(JObject request, ILambdaContext context)
        {
            var actor = (string?)request["requestContext"]?["authorizer"]?["claims"]?["sub"];
            if (string.IsNullOrWhiteSpace(actor))
                return new { statusCode = 401, body = "Authentication is required." };
            return await ProxyExecApiAsync<TextMessageAnalyticsRequest, object>(context, "GetTextMessageAnalytics", request,
                async body =>
                {
                    var parameters = request["queryStringParameters"] as JObject;
                    var contract = (string?)parameters?["contract"];
                    if (!string.IsNullOrEmpty(contract) && contract != "cohort_v1")
                        throw ResponseStatusException.ResponseStatusFactory.BadRequest("Unknown analytics contract.");
                    if (contract == "cohort_v1")
                    {
                        SmsInsightsRequest insights;
                        try { insights = parameters!.ToObject<SmsInsightsRequest>(JsonSerializer.Create(
                            new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc }))!; }
                        catch (JsonException) { throw ResponseStatusException.ResponseStatusFactory.BadRequest("Invalid SMS insights query parameters."); }
                        insights.AccountID = actor;
                        return await SmsInsightsStore.ReadAsync(insights, context);
                    }
                    if (request["queryStringParameters"] is JObject query)
                        body = TextMessageAnalyticsRequest.FromQuery(query);
                    // Tenant identity comes from verified claims, never query/body account IDs.
                    body.AccountID = actor;
                    return await new TextMessageAnalyticsService().ReadAsync(body, context);
                });
        }
    }
}

