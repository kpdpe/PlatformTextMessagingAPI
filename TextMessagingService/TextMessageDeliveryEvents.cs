using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public static class TextMessageDeliveryEvents
    {
        public static string MapStatus(string eventType) => eventType.ToUpperInvariant() switch
        {
            "TEXT_DELIVERED" => TextMessageStatus.Delivered,
            "TEXT_SUCCESSFUL" => TextMessageStatus.Sent,
            "TEXT_QUEUED" or "TEXT_PENDING" or "TEXT_SENT" or "TEXT_ACCEPTED" => TextMessageStatus.Sent,
            "TEXT_BLOCKED" or "TEXT_TTL_EXPIRED" or "TEXT_CARRIER_UNREACHABLE" or
            "TEXT_INVALID" or "TEXT_INVALID_MESSAGE" or "TEXT_UNREACHABLE" or "TEXT_UNKNOWN" or
            "TEXT_SPAM" or "TEXT_PROTECT_BLOCKED" or "TEXT_FAILED" or "TEXT_UNROUTABLE" or "TEXT_CARRIER_BLOCKED" => TextMessageStatus.Failed,
            _ => throw ResponseStatusFactory.BadRequest("Unsupported SMS event type.")
        };

        public static bool CanApply(TextMessageDb message, TextMessageWebhookRequest request)
        {
            var status = MapStatus(request.Status);
            if (message.Status == TextMessageStatus.Canceled || message.Status == TextMessageStatus.Delivered ||
                message.Status == TextMessageStatus.Failed) return false;
            if (message.LastProviderEventAtUtc.HasValue && request.EventAtUtc < message.LastProviderEventAtUtc) return false;
            return status == TextMessageStatus.Delivered || status == TextMessageStatus.Failed ||
                !message.LastProviderEventAtUtc.HasValue || request.EventAtUtc > message.LastProviderEventAtUtc;
        }

        public static async Task<TextMessageDb> ApplyAsync(TextMessageWebhookRequest request,
            ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            if (string.IsNullOrWhiteSpace(request.MessageID) || string.IsNullOrWhiteSpace(request.EventID) ||
                string.IsNullOrWhiteSpace(request.ProviderMessageID) || request.EventAtUtc == default)
                throw ResponseStatusFactory.BadRequest("Message ID, provider ID, event ID and event time are required.");
            var status = MapStatus(request.Status);
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var message = await DbCRUD<TextMessageDb>.ReadConsistentAsync(request.MessageID, context, client);
                if (message == null) throw ResponseStatusFactory.NotFound("Text message was not found.");
                if (dynamo == null) TextMessageStore.EnsureEnvironment(message, context);
                // A callback can beat dispatch persistence. Retry via the event queue; never finalize
                // dispatch or refund credits from a delivery event.
                if (message.Status == TextMessageStatus.Sending || message.Status == TextMessageStatus.Queued || message.Status == TextMessageStatus.Scheduled)
                    throw new InvalidOperationException("Dispatch has not completed; retry this provider event.");
                if (message.Provider != "AWS_SMS" || message.ProviderMessageID != request.ProviderMessageID)
                    throw ResponseStatusFactory.BadRequest("Provider message does not match dispatch.");

                var eventKey = message.AppName + ":" + message.Runway + ":" + request.EventID;
                var writes = new List<TransactWriteItem>
                {
                    new() { Put = new Put
                    {
                        TableName = "TextMessageEvent", ConditionExpression = "attribute_not_exists(EventID)",
                        Item = new()
                        {
                            ["EventID"] = new AttributeValue(eventKey), ["MessageID"] = new AttributeValue(message.MessageID),
                            ["ProviderMessageID"] = new AttributeValue(request.ProviderMessageID),
                            ["EventType"] = new AttributeValue(request.Status),
                            ["OccurredAtUtc"] = new AttributeValue(request.EventAtUtc.ToUniversalTime().ToString("o"))
                        }
                    } }
                };
                if (CanApply(message, request))
                {
                    var values = new Dictionary<string, AttributeValue>
                    {
                        [":previous"] = new AttributeValue(message.Status), [":status"] = new AttributeValue(status),
                        [":event"] = new AttributeValue(request.EventID), [":type"] = new AttributeValue(request.Status),
                        [":time"] = new AttributeValue(request.EventAtUtc.ToUniversalTime().ToString("o")),
                        [":now"] = new AttributeValue(DateTime.UtcNow.ToString("o")),
                        [":error"] = new AttributeValue(request.ErrorCode ?? ""), [":detail"] = new AttributeValue(request.ErrorMessage ?? "")
                    };
                    var expression = "SET #status = :status, DeliveryStatus = :type, LastProviderEventID = :event, LastProviderEventAtUtc = :time, LastUpdate = :now, ErrorCode = :error, ErrorMessage = :detail";
                    if (status == TextMessageStatus.Delivered) expression += ", DeliveredAtUtc = :time";
                    if (status == TextMessageStatus.Failed) expression += ", FailedAtUtc = :time";
                    if (request.Cost.HasValue && request.Cost >= 0)
                    {
                        expression += ", ActualCost = :cost, CostCurrency = :currency";
                        values[":cost"] = new AttributeValue { N = request.Cost.Value.ToString(CultureInfo.InvariantCulture) };
                        values[":currency"] = new AttributeValue(request.Currency ?? "");
                    }
                    if (request.SegmentCount > 0)
                    {
                        expression += ", ActualSegmentCount = :segments";
                        values[":segments"] = new AttributeValue { N = request.SegmentCount.Value.ToString(CultureInfo.InvariantCulture) };
                    }
                    var condition = "#status = :previous";
                    if (FormatValue.NotEmptyValue(message.LastProviderEventID))
                    {
                        condition += " AND LastProviderEventID = :lastEvent";
                        values[":lastEvent"] = new AttributeValue(message.LastProviderEventID);
                    }
                    else condition += " AND (attribute_not_exists(LastProviderEventID) OR LastProviderEventID = :empty)";
                    if (condition.Contains(":empty")) values[":empty"] = new AttributeValue(message.LastProviderEventID ?? "");
                    writes.Add(new() { Update = new Amazon.DynamoDBv2.Model.Update
                    {
                        TableName = "TextMessage", Key = new() { ["MessageID"] = new AttributeValue(message.MessageID) },
                        ConditionExpression = condition, UpdateExpression = expression,
                        ExpressionAttributeNames = new() { ["#status"] = "Status" }, ExpressionAttributeValues = values
                    } });
                    if (FormatValue.NotEmptyValue(message.BatchID) && status != TextMessageStatus.Sent)
                        writes.Add(new() { Update = new Amazon.DynamoDBv2.Model.Update
                        {
                            TableName = "TextMessageBatch", Key = new() { ["BatchID"] = new AttributeValue(message.BatchID) },
                            UpdateExpression = "ADD " + (status == TextMessageStatus.Delivered ? "DeliveredCount" : "DeliveryFailedCount") + " :one",
                            ExpressionAttributeValues = new() { [":one"] = new AttributeValue { N = "1" } }
                        } });
                }
                try
                {
                    await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = writes });
                    return await DbCRUD<TextMessageDb>.ReadConsistentAsync(message.MessageID, context, client);
                }
                catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Count > 0 && ex.CancellationReasons[0].Code == "ConditionalCheckFailed")
                { return message; }
                catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Exists(reason => reason.Code == "ConditionalCheckFailed") == true)
                { /* A competing callback won; re-evaluate the latest state. */ }
            }
            throw new InvalidOperationException("SMS delivery event conflicted repeatedly; retry.");
        }
    }
}
