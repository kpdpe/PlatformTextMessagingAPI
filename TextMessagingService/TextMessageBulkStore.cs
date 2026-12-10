using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;
using Newtonsoft.Json;
using ScanPay.DataModel.Model;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ScanPay.TextMessagingService
{
    // DispatchReady is deliberately stored separately from the public batch model.
    // A crashed intake remains blocked; only a completely persisted audience is released.
    public static class TextMessageBulkStore
    {
        public static async Task<bool> IsReadyAsync(string batchID, IAmazonDynamoDB client)
        {
            if (string.IsNullOrWhiteSpace(batchID)) return true;
            var row = await client.GetItemAsync(new GetItemRequest { TableName = "TextMessageBatch",
                Key = new() { ["BatchID"] = new(batchID) }, ConsistentRead = true });
            return row.Item != null && row.Item.Count > 0 && (!row.Item.TryGetValue("DispatchReady", out var ready) || ready.BOOL == true);
        }

        public static async Task CreateAsync(TextMessageBatchDb batch, IReadOnlyList<TextMessageDb> messages, IAmazonDynamoDB client)
        {
            var item = Document.FromJson(JsonConvert.SerializeObject(batch)).ToAttributeMap();
            item["DispatchReady"] = new AttributeValue { BOOL = false };
            item["Status"] = new("preparing");
            await client.PutItemAsync(new PutItemRequest { TableName = "TextMessageBatch", Item = item,
                ConditionExpression = "attribute_not_exists(BatchID)" });
            // Eight messages keep even maximum-sized DynamoDB items below the 4 MB limit.
            for (int start = 0; start < messages.Count; start += 8)
            {
                var writes = new List<TransactWriteItem>();
                for (int i = start; i < Math.Min(start + 8, messages.Count); i++)
                    writes.Add(new TransactWriteItem { Put = new Put { TableName = "TextMessage",
                        Item = Document.FromJson(JsonConvert.SerializeObject(messages[i])).ToAttributeMap(),
                        ConditionExpression = "attribute_not_exists(MessageID)" } });
                await client.TransactWriteItemsAsync(new TransactWriteItemsRequest {
                    ClientRequestToken = Guid.NewGuid().ToString(), TransactItems = writes });
            }
            await client.UpdateItemAsync(new UpdateItemRequest { TableName = "TextMessageBatch",
                Key = new() { ["BatchID"] = new(batch.BatchID) },
                UpdateExpression = "SET DispatchReady = :ready, #s = :status",
                ConditionExpression = "DispatchReady = :pending",
                ExpressionAttributeNames = new() { ["#s"] = "Status" },
                ExpressionAttributeValues = new() { [":ready"] = new() { BOOL = true },
                    [":pending"] = new() { BOOL = false }, [":status"] = new(batch.Status) } });
        }
    }
}
