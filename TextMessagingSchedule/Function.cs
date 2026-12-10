using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using System.Collections.Generic;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace ScanPay.Lambda.ScheduleTextMessage
{
    public class Function : BaseLambdaClient
    {
        private const string OperationName = "ScheduleTextMessage::FunctionHandler";

        public async Task<object?> FunctionHandler(JObject request, ILambdaContext context)
        {
            return await ProxyExecApiAsync<ScheduleTextMessageApiRequest, object>(
                context: context,
                operation: OperationName,
                request: request,
                action: async normalizedRequest =>
                {
                    string accountID = FormatValue.NotEmptyValue(normalizedRequest.OwnerAccountID)
                        ? normalizedRequest.OwnerAccountID
                        : normalizedRequest.AccountID;

                    if (FormatValue.EmptyValue(accountID))
                    {
                        throw ResponseStatusFactory.BadRequest("Account ID is required.");
                    }

                    if (normalizedRequest.PreviewOnly)
                        return await new ScanPay.TextMessagingService.TextMessagingService()
                            .PreviewTextMessageAsync(accountID, normalizedRequest, context);
                    return await SmsSendApi.ExecuteAsync(accountID, "schedule", normalizedRequest, context, async () =>
                        SmsSendApi.WithTracking(await TextMessagingOperation.ScheduleTextMessageAsync(accountID, normalizedRequest, context),
                            normalizedRequest.TextMessageCampaignID, normalizedRequest.DestinationUrl));
                },
                correlationID: GetCorrelationID(request, context),
                serviceName: "TextMessagingAPI",
                dataFactory: () => new Dictionary<string, string>
                {
                    ["component"] = "ScheduleTextMessage",
                    ["lambda_request_id"] = context?.AwsRequestId ?? string.Empty,
                    ["operation"] = OperationName
                });
        }
    }
}
