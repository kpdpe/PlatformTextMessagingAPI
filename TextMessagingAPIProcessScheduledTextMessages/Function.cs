using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.TextMessagingService;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace ScanPay.Lambda.ProcessScheduledTextMessages
{
    public class Function
    {
        public async Task<object> FunctionHandler(JObject request, ILambdaContext context)
        {
            // EventBridge invokes this internal function. Let failures propagate so
            // EventBridge retry / Lambda failure destinations can handle them.
            var service = new TextMessagingService.TextMessagingService();
            int queued = await service.ProcessScheduledTextMessagesAsync(context);
            return new { status = "success", queued_count = queued };
        }
    }
}
