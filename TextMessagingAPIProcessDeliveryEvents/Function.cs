using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.TextMessaging.Model;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model.AWS;
using System;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace ScanPay.Lambda.ProcessDeliveryEvents
{
    // Only the configured SNS topic may invoke this function. No public HTTP route.
    public class Function
    {
        public async Task FunctionHandler(JObject request, ILambdaContext context)
        {
            if (request["httpMethod"] != null || request["requestContext"] != null)
                throw new InvalidOperationException("HTTP delivery callbacks are disabled.");
            var expectedTopic = SmsRuntimeSettings.Read(context).EventTopicArn;
            if (string.IsNullOrWhiteSpace(expectedTopic) || request["Records"] is not JArray records || records.Count == 0)
                throw new InvalidOperationException("A configured SNS delivery event is required.");
            foreach (var record in records)
            {
                var sns = record["Sns"];
                if ((string?)record["EventSource"] != "aws:sns" || (string?)sns?["TopicArn"] != expectedTopic)
                    throw new InvalidOperationException("Untrusted SMS event source.");
                var data = JObject.Parse((string?)sns?["Message"] ?? "{}");
                if ((string?)data["context"]?["app_name"] != AWSBaseClass.GetAliasApp(context) ||
                    (string?)data["context"]?["runway"] != AWSBaseClass.GetAlias(context))
                    throw new InvalidOperationException("SMS event belongs to another environment.");
                await TextMessageDeliveryEvents.ApplyAsync(new TextMessageWebhookRequest
                {
                    Provider = "AWS_SMS", MessageID = (string?)data["context"]?["message_id"] ?? "",
                    ProviderMessageID = (string?)data["messageId"] ?? "",
                    EventID = (string?)sns?["MessageId"] ?? "",
                    EventAtUtc = DateTimeOffset.FromUnixTimeMilliseconds((long?)data["eventTimestamp"] ?? 0).UtcDateTime,
                    Status = (string?)data["eventType"] ?? "",
                    ErrorCode = (string?)data["messageStatus"] ?? "",
                    ErrorMessage = (string?)data["messageStatusDescription"] ?? "",
                    SegmentCount = (int?)data["totalMessageParts"],
                    // AWS documents this field in thousandths of a US cent.
                    Cost = data["totalMessagePrice"] == null ? null : (decimal)data["totalMessagePrice"]! / 100000m,
                    Currency = "usd"
                }, context);
            }
        }
    }
}

