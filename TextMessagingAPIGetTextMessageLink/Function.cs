using ScanPay.DataModel.Model;
using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]
namespace ScanPay.Lambda.GetTextMessageLink
{
    public class Function : BaseLambdaClient
    {
        public async Task<object?> FunctionHandler(JObject request, ILambdaContext context)
        {
            var id = (string?)request["pathParameters"]?["message_id"] ?? "";
            try
            {
                var link = await TextMessageTrackingService.GetLinkAsync(id, context);
                return new { statusCode = 302, headers = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["Location"] = ScanPay.DataModel.Model.SmsAttribution.AppendToUrl(link.DestinationUrl, link.MessageID),
                    ["Cache-Control"] = "no-store", ["Referrer-Policy"] = "no-referrer"
                }, body = "" };
            }
            catch (ScanPay.Utility.Model.ResponseStatusException)
            { return new { statusCode = 404, body = "SMS link was not found." }; }
        }
    }
}

