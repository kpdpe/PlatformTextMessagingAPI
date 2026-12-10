using Amazon.Lambda.Core;
using ScanPay.TextMessagingService;
using System;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace ScanPay.Lambda.ProcessTextMessages
{
    public class Function
    {
        // CRMBroker unwraps QueuePayload.Data and invokes the application/runway alias.
        // Exceptions must reach the broker as Lambda FunctionError.
        public async Task<object> FunctionHandler(TextMessageQueueItem request, ILambdaContext context)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.MessageID))
                throw new ArgumentException("message_id is required.");
            var service = new TextMessagingService.TextMessagingService(
                TextMessageProviderFactory.Create(context), new TextMessagingConsentService());
            await service.ProcessTextMessageAsync(request.MessageID, context);
            return new { status = "success" };
        }
    }
}