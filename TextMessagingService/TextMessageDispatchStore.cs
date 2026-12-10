using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using ScanPay.DataModel.Model;
using ScanPay.Subscription.Model;
using ScanPay.Utility.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;
using Update = Amazon.DynamoDBv2.Model.Update;

namespace ScanPay.TextMessagingService
{
    public class TextMessageDispatchStore
    {
        public const string Processing = TextMessageStatus.Sending;
        private static AttributeValue Number(long value) => new AttributeValue { N = value.ToString(CultureInfo.InvariantCulture) };
        private static Dictionary<string, AttributeValue> Key(string name, string value) => new() { [name] = new AttributeValue(value) };

        public static async Task<SubscriptionActivity> CheckAllowanceAsync(string accountID, long credits, ILambdaContext context)
        {
            var plan = await SubscriptionPlan.GetPlanAsync(accountID, context);
            if (plan == null)
                throw ResponseStatusFactory.Forbidden("A subscription plan is required for text messaging.");
            var activity = await SubscriptionOperation.CreateNewIfNotExistSubscriptionActivityAsync(accountID, FormatValue.GetYearMonth(), context);
            if (activity == null)
                throw ResponseStatusFactory.Failed("Unable to load monthly subscription activity.");

            // Older activity rows predate persisted SMS fields. Initialize only missing
            // attributes; never refill a balance that has reached zero.
            var subscription = await plan.GetSubscriptionAsync();
            if (subscription == null)
                throw ResponseStatusFactory.Forbidden("A subscription is required for text messaging.");
            using var client = DbCRUD<SubscriptionActivityDb>.DBClient(context);
            var updated = await client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = "SubscriptionActivity",
                Key = Key("SubscriptionActivityID", activity.ActivityID),
                ConditionExpression = "attribute_exists(SubscriptionActivityID)",
                UpdateExpression = "SET MonthlySMSCreditsRemaining = if_not_exists(MonthlySMSCreditsRemaining, :allowance), MonthlySMSCreditsUsed = if_not_exists(MonthlySMSCreditsUsed, :zero)",
                ExpressionAttributeValues = new()
                {
                    [":allowance"] = Number(subscription.MonthlySMSCreditsAllowance + activity.AddOnMonthlySMSCreditsPurchased),
                    [":zero"] = Number(0)
                },
                ReturnValues = ReturnValue.ALL_NEW
            });
            activity.MonthlySMSCreditsRemaining = long.Parse(updated.Attributes["MonthlySMSCreditsRemaining"].N, CultureInfo.InvariantCulture);
            SmsCredits.RequireAllowance(activity.MonthlySMSCreditsRemaining, credits);
            return activity;
        }

        public static TransactWriteItemsRequest ClaimRequest(TextMessageDb message, string activityID, int credits)
        {
            var request = new TransactWriteItemsRequest
            {
                TransactItems = new()
                {
                    new TransactWriteItem { Update = new Update
                    {
                        TableName = "TextMessage", Key = Key("MessageID", message.MessageID),
                        ConditionExpression = "#status = :expected AND (#status = :queued OR #status = :scheduled)",
                        UpdateExpression = "SET #status = :processing, SegmentCount = :credits, SMSActivityID = :activity, DispatchOriginStatus = :expected REMOVE DispatchScopeKey",
                        ExpressionAttributeNames = new() { ["#status"] = "Status" },
                        ExpressionAttributeValues = new()
                        {
                            [":expected"] = new AttributeValue(message.Status),
                            [":queued"] = new AttributeValue(TextMessageStatus.Queued),
                            [":scheduled"] = new AttributeValue(TextMessageStatus.Scheduled),
                            [":processing"] = new AttributeValue(Processing),
                            [":credits"] = Number(credits), [":activity"] = new AttributeValue(activityID)
                        }
                    } },
                    new TransactWriteItem { Update = new Update
                    {
                        TableName = "SubscriptionActivity", Key = Key("SubscriptionActivityID", activityID),
                        ConditionExpression = "MonthlySMSCreditsRemaining >= :credits",
                        UpdateExpression = "ADD MonthlySMSCreditsRemaining :debit, MonthlySMSCreditsUsed :credits",
                        ExpressionAttributeValues = new() { [":credits"] = Number(credits), [":debit"] = Number(-credits) }
                    } }
                }
            };
            if (FormatValue.NotEmptyValue(message.BatchID))
                request.TransactItems.Add(BatchTransition(message.BatchID,
                    message.Status == TextMessageStatus.Scheduled ? "ScheduledCount" : "QueuedCount", "SendingCount"));
            if (FormatValue.NotEmptyValue(message.BatchID))
            {
                var gate = request.TransactItems[2].Update;
                gate.ConditionExpression = "attribute_exists(BatchID) AND (attribute_not_exists(DispatchReady) OR DispatchReady = :ready)";
                gate.ExpressionAttributeValues[":ready"] = new AttributeValue { BOOL = true };
            }
            return request;
        }

        private static TransactWriteItem BatchTransition(string batchID, string from, string to) => new()
        {
            Update = new Update
            {
                TableName = "TextMessageBatch", Key = Key("BatchID", batchID),
                UpdateExpression = "ADD " + from + " :minusOne, " + to + " :one",
                ExpressionAttributeValues = new() { [":minusOne"] = Number(-1), [":one"] = Number(1) }
            }
        };

        public static async Task<bool> ClaimAsync(TextMessageDb message, string activityID, int credits, ILambdaContext context)
        {
            using var client = DbCRUD<TextMessageDb>.DBClient(context);
            try
            {
                await client.TransactWriteItemsAsync(ClaimRequest(message, activityID, credits));
                return true;
            }
            catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Count > 0 && ex.CancellationReasons[0].Code == "ConditionalCheckFailed")
            {
                return false; // Another worker claimed this message, or it was canceled.
            }
            // Balance races and transient errors propagate to SQS for retry.
        }

        public static async Task CancelAsync(TextMessageDb message, ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            try
            {
                var update = new Update
                {
                    TableName = "TextMessage", Key = Key("MessageID", message.MessageID),
                    ConditionExpression = "#status = :scheduled",
                    UpdateExpression = "SET #status = :canceled, LastUpdate = :now REMOVE DispatchScopeKey",
                    ExpressionAttributeNames = new() { ["#status"] = "Status" },
                    ExpressionAttributeValues = new()
                    {
                        [":scheduled"] = new AttributeValue(TextMessageStatus.Scheduled),
                        [":now"] = new AttributeValue(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)),
                        [":canceled"] = new AttributeValue(TextMessageStatus.Canceled)
                    }
                };
                var items = new List<TransactWriteItem> { new() { Update = update } };
                if (FormatValue.NotEmptyValue(message.BatchID)) items.Add(BatchTransition(message.BatchID, "ScheduledCount", "CanceledCount"));
                await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items });
                await RefreshBatchAsync(message.BatchID, context, client);
            }
            catch (TransactionCanceledException ex) when (ex.CancellationReasons?[0].Code == "ConditionalCheckFailed")
            {
                throw ResponseStatusFactory.BadRequest("The text message is no longer scheduled and cannot be canceled.");
            }
        }

        public static async Task CompleteAsync(TextMessageDb message, string activityID, bool success, ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            // Update individual fields so webhook delivery metadata cannot be erased.
            var items = new List<TransactWriteItem>
            {
                new() { Update = new Update
                {
                    TableName = "TextMessage", Key = Key("MessageID", message.MessageID),
                    ConditionExpression = "#status = :processing",
                    UpdateExpression = "SET #status = :status, Provider = :provider, ProviderMessageID = :providerID, ProviderScopeKey = :providerKey, ErrorCode = :error, ErrorMessage = :detail, Cost = :cost, LastUpdate = :now, " + (success ? "AnalyticsSentAtUtc = :now, SentAtUtc" : "FailedAtUtc") + " = :now",
                    ExpressionAttributeNames = new() { ["#status"] = "Status" },
                    ExpressionAttributeValues = new()
                    {
                        [":processing"] = new AttributeValue(Processing), [":status"] = new AttributeValue(message.Status),
                        [":provider"] = new AttributeValue(message.Provider ?? ""), [":providerID"] = new AttributeValue(FormatValue.NotEmptyValue(message.ProviderMessageID) ? message.ProviderMessageID : DefaultValue.EMPTY_STRING),
                        [":providerKey"] = new AttributeValue(message.AppName + ":" + message.Runway + ":" + message.Provider + ":" + message.ProviderMessageID),
                        [":error"] = new AttributeValue(message.ErrorCode ?? ""), [":detail"] = new AttributeValue(message.ErrorMessage ?? ""),
                        [":cost"] = new AttributeValue { N = message.Cost.ToString(CultureInfo.InvariantCulture) },
                        [":now"] = new AttributeValue(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture))
                    }
                } }
            };
            if (!success)
                items.Add(new TransactWriteItem { Update = new Update
                {
                    TableName = "SubscriptionActivity", Key = Key("SubscriptionActivityID", activityID),
                    UpdateExpression = "ADD MonthlySMSCreditsRemaining :refund, MonthlySMSCreditsUsed :debit",
                    ExpressionAttributeValues = new() { [":refund"] = Number(message.SegmentCount), [":debit"] = Number(-message.SegmentCount) }
                } });
            if (FormatValue.NotEmptyValue(message.BatchID))
                items.Add(new TransactWriteItem { Update = new Update
                {
                    TableName = "TextMessageBatch", Key = Key("BatchID", message.BatchID),
                    UpdateExpression = "ADD " + (success ? "SentCount" : "FailedCount") + " :one, SendingCount :minusOne",
                    ExpressionAttributeValues = new() { [":one"] = Number(1), [":minusOne"] = Number(-1) }
                } });
            await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items });
            await RefreshBatchAsync(message.BatchID, context, client);
        }

        public static async Task RejectIneligibleAsync(TextMessageDb message, ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            var writes = new List<TransactWriteItem> { new() { Update = new Update
            {
                TableName = "TextMessage", Key = Key("MessageID", message.MessageID),
                ConditionExpression = "#s = :queued OR #s = :scheduled",
                UpdateExpression = "SET #s = :failed, ErrorCode = :reason, FailedAtUtc = :now, LastUpdate = :now REMOVE DispatchScopeKey",
                ExpressionAttributeNames = new() { ["#s"] = "Status" },
                ExpressionAttributeValues = new()
                {
                    [":queued"] = new AttributeValue(TextMessageStatus.Queued), [":scheduled"] = new AttributeValue(TextMessageStatus.Scheduled),
                    [":failed"] = new AttributeValue(TextMessageStatus.Failed), [":reason"] = new AttributeValue("recipient_ineligible"),
                    [":now"] = new AttributeValue(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture))
                }
            } } };
            if (!string.IsNullOrWhiteSpace(message.BatchID)) writes.Add(new TransactWriteItem { Update = new Update
            {
                TableName = "TextMessageBatch", Key = Key("BatchID", message.BatchID),
                UpdateExpression = "ADD FailedCount :one, " + (message.Status == TextMessageStatus.Scheduled ? "ScheduledCount" : "QueuedCount") + " :minusOne",
                ExpressionAttributeValues = new() { [":one"] = Number(1), [":minusOne"] = Number(-1) }
            } });
            try { await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = writes }); }
            catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Count > 0 && ex.CancellationReasons[0].Code == "ConditionalCheckFailed") { return; }
            await RefreshBatchAsync(message.BatchID, context, client);
        }

        public static async Task RefreshBatchAsync(string batchID, ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            if (FormatValue.EmptyValue(batchID)) return;
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            if (FormatValue.NotEmptyValue(batchID))
            {
                // Conditional server-side comparison avoids a stale read overwriting
                // the final result while other workers complete this batch.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    // DynamoDB expressions cannot add attributes in a condition; use
                    // a strongly consistent snapshot and compare both counters.
                    var batch = await client.GetItemAsync(new GetItemRequest { TableName = "TextMessageBatch", Key = Key("BatchID", batchID), ConsistentRead = true });
                    long sent = long.Parse(batch.Item["SentCount"].N, CultureInfo.InvariantCulture);
                    long errors = long.Parse(batch.Item["FailedCount"].N, CultureInfo.InvariantCulture);
                    long requested = long.Parse(batch.Item["RequestedCount"].N, CultureInfo.InvariantCulture);
                    long canceled = batch.Item.TryGetValue("CanceledCount", out var canceledValue) ? long.Parse(canceledValue.N) : 0;
                    if (sent + errors + canceled < requested) break;
                    var values = new Dictionary<string, AttributeValue> { [":status"] = new AttributeValue(errors > 0 ? TextMessageStatus.Failed : canceled == requested ? TextMessageStatus.Canceled : TextMessageStatus.Sent), [":sent"] = Number(sent), [":failed"] = Number(errors), [":canceled"] = Number(canceled) };
                    try
                    {
                        await client.UpdateItemAsync(new UpdateItemRequest
                        {
                            TableName = "TextMessageBatch", Key = Key("BatchID", batchID),
                            UpdateExpression = "SET #status = :status", ConditionExpression = "SentCount = :sent AND FailedCount = :failed AND CanceledCount = :canceled",
                            ExpressionAttributeNames = new() { ["#status"] = "Status" }, ExpressionAttributeValues = values
                        });
                        break;
                    }
                    catch (ConditionalCheckFailedException) { }
                }
            }
        }
    }
}
