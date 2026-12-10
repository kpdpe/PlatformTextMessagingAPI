using Amazon.Lambda.Core;
using Newtonsoft.Json.Linq;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using System.Collections.Generic;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

[assembly: LambdaSerializer(
    typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace ScanPay.Lambda.SendTextMessage
{
    public class Function :
        BaseLambdaClient
    {
        private const string OperationName =
            "SendTextMessage::FunctionHandler";

        public async Task<object?> FunctionHandler(
            JObject request,
            ILambdaContext context)
        {
            return await ProxyExecApiAsync<
                SendTextMessageApiRequest,
                object>(
                context: context,
                operation: OperationName,
                request: request,
                action: async normalizedRequest =>
                {
                    string accountID =
                        FormatValue.NotEmptyValue(
                            normalizedRequest.OwnerAccountID)
                            ? normalizedRequest.OwnerAccountID
                            : normalizedRequest.AccountID;

                    if (FormatValue.EmptyValue(accountID))
                    {
                        throw ResponseStatusFactory.BadRequest(
                            "Account ID is required.");
                    }

                    if (normalizedRequest.PreviewOnly)
                        return await new ScanPay.TextMessagingService.TextMessagingService()
                            .PreviewTextMessageAsync(accountID, normalizedRequest, context);
                    return await SmsSendApi.ExecuteAsync(accountID, "send", normalizedRequest, context, async () =>
                        SmsSendApi.WithTracking(await TextMessagingOperation.SendTextMessageAsync(accountID, normalizedRequest, context),
                            normalizedRequest.TextMessageCampaignID, normalizedRequest.DestinationUrl));
                },
                correlationID:
                    GetCorrelationID(
                        request,
                        context),
                serviceName:
                    "TextMessagingAPI",
                dataFactory: () =>
                    new Dictionary<string, string>
                    {
                        ["component"] =
                            "SendTextMessage",

                        ["lambda_request_id"] =
                            context?.AwsRequestId ?? string.Empty,

                        ["operation"] =
                            OperationName
                    });
        }
    }
}
