using ScanPay.DataModel.Model;
using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using System.Threading.Tasks;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]
namespace ScanPay.Lambda.RecordTextMessageClick
{
    public class Function : BaseLambdaClient
    {
        public async Task<object?> FunctionHandler(JObject request, ILambdaContext context)
        {
            return await ProxyExecApiAsync<TextMessageClickRequest, object>(context, "RecordTextMessageClick", request,
                async body =>
                {
                    try { await TextMessageTrackingService.RecordClickAsync(body, context); }
                    catch
                    {
                        System.Console.WriteLine("{\"metric\":\"SmsClickFailure\"}");
                        throw;
                    }
                    return new { status = "success", code = 200 };
                });
        }
    }
}

