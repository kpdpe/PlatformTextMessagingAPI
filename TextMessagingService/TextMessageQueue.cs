using Amazon;
using Amazon.Lambda.Core;
using Amazon.SQS;
using Amazon.SQS.Model;
using Newtonsoft.Json;
using ScanPay.DataModel.Model;
using ScanPay.Queue.Model;
using ScanPay.Utility.Model;
using ScanPay.Utility.Model.AWS;
using System;
using System.Threading.Tasks;

namespace ScanPay.TextMessagingService
{
    public class TextMessageQueueItem
    {
        [JsonProperty("message_id")]
        public string MessageID { get; set; } = "";
    }

    public static class TextMessageQueue
    {
        public static string GetQueueUrl(ILambdaContext context)
        {
            string? url = Environment.GetEnvironmentVariable("TEXT_MESSAGING_QUEUE_URL");
            if (string.IsNullOrWhiteSpace(url))
            {
                var settings = QueueHandling.GetSettings(context);
                if (settings == null || string.IsNullOrWhiteSpace(settings.BaseQueueUrl))
                    throw new InvalidOperationException("CRM queue settings are required.");
                url = settings.BaseQueueUrl + QueueName.NameToString(QueueName.Name.ProcessCRM);
            }
            return url;
        }

        public static QueuePayload CreatePayload(TextMessageDb message) => new QueuePayload
        {
            QueueName = QueueName.NameToString(QueueName.Name.ProcessCRM),
            AppName = message.AppName,
            Runway = message.Runway,
            Type = PayloadType.TypeToString(PayloadType.Type.ProcessTextMessages),
            Data = JsonConvert.SerializeObject(new TextMessageQueueItem { MessageID = message.MessageID })
        };
        public static async Task PublishAsync(TextMessageDb message, ILambdaContext context)
        {
            string url = GetQueueUrl(context);
            using var client = new AmazonSQSClient(RegionEndpoint.GetBySystemName(AWSBaseClass.GetRegion(context)));
            var request = new SendMessageRequest
            {
                QueueUrl = url,
                MessageBody = JsonConvert.SerializeObject(CreatePayload(message))
            };
            if (url.EndsWith(".fifo", StringComparison.OrdinalIgnoreCase))
            {
                request.MessageGroupId = message.AccountID;
                request.MessageDeduplicationId = message.MessageID;
            }
            await client.SendMessageAsync(request);
        }
    }
}
