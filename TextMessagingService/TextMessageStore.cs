using Amazon.DynamoDBv2.Model;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.Lambda.Core;
using Newtonsoft.Json;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using ScanPay.Utility.Model.AWS;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public static class TextMessageStore
    {
        public static string Scope(ILambdaContext context, string id) =>
            AWSBaseClass.GetAliasApp(context) + ":" + AWSBaseClass.GetAlias(context) + ":" + id;

        public static void EnsureEnvironment(TextMessageDb message, ILambdaContext context)
        {
            if (message.AppName != AWSBaseClass.GetAliasApp(context) || message.Runway != AWSBaseClass.GetAlias(context))
                throw ResponseStatusFactory.NotFound("Text message was not found.");
        }

        public static QueryRequest Query(string table, string key, string value) => new()
        {
            TableName = table, IndexName = key + "-index",
            KeyConditionExpression = "#key = :key",
            ExpressionAttributeNames = new() { ["#key"] = key },
            ExpressionAttributeValues = new() { [":key"] = new AttributeValue(value) }
        };

        public static async Task<List<TextMessageDb>> ReadAllAsync(string accountID, string batchID,
            string campaignID, ILambdaContext context)
        {
            var key = !string.IsNullOrWhiteSpace(batchID) ? "BatchScopeKey" :
                !string.IsNullOrWhiteSpace(campaignID) ? "CampaignScopeKey" : "AccountScopeKey";
            var id = key == "BatchScopeKey" ? batchID : key == "CampaignScopeKey" ? campaignID : accountID;
            var result = new List<TextMessageDb>();
            await foreach (var item in DbCRUD<TextMessageDb>.QueryAsync(Query("TextMessage", key, Scope(context, id)), context))
                if (item.AccountID == accountID && (string.IsNullOrWhiteSpace(campaignID) || item.TextMessageCampaignID == campaignID)) result.Add(item);
            return result;
        }

        public static async Task<(List<TextMessageDb> Messages, string NextToken)> ReadPageAsync(
            string accountID, GetTextMessagesRequest request, ILambdaContext context, IAmazonDynamoDB? dynamo = null)
        {
            var key = !string.IsNullOrWhiteSpace(request.BatchID) ? "BatchScopeKey" :
                !string.IsNullOrWhiteSpace(request.TextMessageCampaignID) ? "CampaignScopeKey" : "AccountScopeKey";
            var id = key == "BatchScopeKey" ? request.BatchID : key == "CampaignScopeKey" ? request.TextMessageCampaignID : accountID;
            var query = Query("TextMessage", key, Scope(context, id));
            query.ScanIndexForward = false;
            query.Limit = Math.Clamp(request.Limit, 1, 500);
            query.FilterExpression = "AccountID = :account";
            query.ExpressionAttributeValues[":account"] = new AttributeValue(accountID);
            if (FormatValue.NotEmptyValue(request.ContactID))
            {
                query.FilterExpression += " AND ContactID = :contact";
                query.ExpressionAttributeValues[":contact"] = new AttributeValue(request.ContactID);
            }
            if (FormatValue.NotEmptyValue(request.Status))
            {
                query.FilterExpression += " AND #status = :status";
                query.ExpressionAttributeNames["#status"] = "Status";
                query.ExpressionAttributeValues[":status"] = new AttributeValue(request.Status);
            }
            if (!string.IsNullOrWhiteSpace(request.NextToken))
            {
                try
                {
                    if (request.NextToken.Length > 4096) throw new FormatException();
                    query.ExclusiveStartKey = Document.FromJson(Encoding.UTF8.GetString(Convert.FromBase64String(request.NextToken))).ToAttributeMap();
                    if (!query.ExclusiveStartKey.TryGetValue(key, out var scope) || scope.S != Scope(context, id)) throw new FormatException();
                }
                catch { throw ResponseStatusFactory.BadRequest("Invalid next_token."); }
            }
            using var ownedClient = dynamo == null ? DbCRUD<TextMessageDb>.DBClient(context) : null;
            var client = dynamo ?? ownedClient!;
            var messages = new List<TextMessageDb>();
            QueryResponse response;
            var limit = Math.Clamp(request.Limit, 1, 500);
            do
            {
                // DynamoDB Limit counts evaluated records before applying a filter.
                // Fill the requested page so existing contact/status views do not
                // appear empty simply because the newest rows belong to other contacts.
                query.Limit = limit - messages.Count;
                response = await client.QueryAsync(query);
                messages.AddRange(response.Items.Select(item => JsonConvert.DeserializeObject<TextMessageDb>(Document.FromAttributeMap(item).ToJson())!));
                query.ExclusiveStartKey = response.LastEvaluatedKey;
            } while (messages.Count < limit && response.LastEvaluatedKey?.Count > 0);
            var token = response.LastEvaluatedKey?.Count > 0
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(Document.FromAttributeMap(response.LastEvaluatedKey).ToJson())) : "";
            return (messages, token);
        }
    }
}
