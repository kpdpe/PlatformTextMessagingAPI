using Amazon.DynamoDBv2.Model;
using Amazon.DynamoDBv2;
using Amazon.Lambda.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScanPay.Account.Model;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService;

public interface ISmsApiRequest
{
    string IdempotencyKey { get; set; }
    bool PreviewOnly { get; set; }
}
public class SendTextMessageApiRequest : SendTextMessageRequest, ISmsApiRequest
{
    [JsonProperty("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    [JsonProperty("preview_only")] public bool PreviewOnly { get; set; }
}
public class ScheduleTextMessageApiRequest : ScheduleTextMessageRequest, ISmsApiRequest
{
    [JsonProperty("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    [JsonProperty("preview_only")] public bool PreviewOnly { get; set; }
}

public static class SmsSendApi
{
    public static string StableGuid(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        // A deterministic opaque GUID, scoped by environment, organization and operation.
        return new Guid(bytes.AsSpan(0, 16)).ToString("D");
    }

    public static async Task<object> ExecuteAsync(string account, string operation, ISmsApiRequest request,
        ILambdaContext context, Func<Task<object>> action)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)) return await action();
        account = await BaseAccount.ConvertStaffToOrganizationAsync(account, context);
        if (string.IsNullOrWhiteSpace(account)) throw ResponseStatusFactory.BadRequest("Account is required.");
        var scope = TextMessageStore.Scope(context, account);
        using var client = DbCRUD<TextMessageDb>.DBClient(context);
        return await ExecuteAsync(scope, operation, request, client, action, context);
    }

    public static async Task<object> ExecuteAsync(string scope, string operation, ISmsApiRequest request,
        IAmazonDynamoDB client, Func<Task<object>> action, ILambdaContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)) return await action();
        if (request.IdempotencyKey.Length > 128) throw ResponseStatusFactory.BadRequest("idempotency_key must be at most 128 characters.");
        var id = StableGuid(JsonConvert.SerializeObject(new[] { scope, operation, request.IdempotencyKey }));
        var fingerprint = Fingerprint(request);
        var key = new System.Collections.Generic.Dictionary<string, AttributeValue> { ["RequestID"] = new(id) };
        try
        {
            await client.PutItemAsync(new PutItemRequest { TableName = "TextMessageSendRequest",
                ConditionExpression = "attribute_not_exists(RequestID)", Item = new()
                {
                    ["RequestID"] = new(id), ["Fingerprint"] = new(fingerprint), ["AccountScopeKey"] = new(scope),
                    ["State"] = new("processing"), ["CreateDate"] = new(DateTime.UtcNow.ToString("o"))
                } });
        }
        catch (ConditionalCheckFailedException)
        {
            var existing = await client.GetItemAsync(new GetItemRequest { TableName = "TextMessageSendRequest", Key = key, ConsistentRead = true });
            if (!existing.Item.TryGetValue("Fingerprint", out var saved) || saved.S != fingerprint)
                throw ResponseStatusFactory.BadRequest("idempotency_key was already used with a different request.");
            if (existing.Item.TryGetValue("Response", out var response)) return JObject.Parse(response.S);
            if (existing.Item.TryGetValue("RejectionMessage", out var rejected)) throw ResponseStatusFactory.BadRequest(rejected.S);
            // Never reexecute an uncertain outbox write or a partially prepared bulk audience.
            return new { status = "processing", code = 202, request_id = id,
                message = "The original request is processing or requires reconciliation. Retry this same key; do not submit a new key." };
        }
        try
        {
            // Bind automatically generated outreach identity to the reservation, including
            // internal retries. Explicit outreach IDs are preserved for later batches.
            if (request is SendTextMessageRequest single && string.IsNullOrWhiteSpace(single.TextMessageCampaignID) && TextMessageTrackingService.ShouldAutoTrack(single, context))
                single.TextMessageCampaignID = id;
            if (request is SendBulkTextMessagesRequest bulk && string.IsNullOrWhiteSpace(bulk.TextMessageCampaignID) &&
                TextMessageTrackingService.ShouldAutoTrack(new SendTextMessageRequest { ResourceID = bulk.ResourceID, ResourceType = bulk.ResourceType, DestinationUrl = bulk.DestinationUrl }, context))
                bulk.TextMessageCampaignID = id;
            var result = await action();
            await client.UpdateItemAsync(new UpdateItemRequest { TableName = "TextMessageSendRequest", Key = key,
                UpdateExpression = "SET #state = :done, #response = :response",
                ExpressionAttributeNames = new() { ["#state"] = "State", ["#response"] = "Response" },
                ExpressionAttributeValues = new() { [":done"] = new("complete"), [":response"] = new(JsonConvert.SerializeObject(result)) } });
            return result;
        }
        catch (ResponseStatusException ex) when (ResponseStatusException.MapStatusCode(ex.ResponseStatus) == 400)
        {
            await client.UpdateItemAsync(new UpdateItemRequest { TableName = "TextMessageSendRequest", Key = key,
                UpdateExpression = "SET #state = :rejected, RejectionMessage = :message",
                ExpressionAttributeNames = new() { ["#state"] = "State" },
                ExpressionAttributeValues = new() { [":rejected"] = new("rejected"), [":message"] = new(ex.ResponseStatus?.Message ?? "Invalid SMS request.") } });
            throw;
        }
        catch
        {
            Console.WriteLine(JsonConvert.SerializeObject(new { metric = "SmsSendRequestNeedsReconciliation", request_id = id }));
            throw;
        }
    }

    public static string Fingerprint(ISmsApiRequest request)
    {
        // LambdaRequest creates a new correlation ID on every deserialization. Transport
        // metadata (including authorization headers) is not part of send intent.
        JToken Canonical(JToken token)
        {
            if (token is JArray array) return new JArray(array.Select(Canonical));
            if (token is not JObject obj) return token.DeepClone();
            var ignored = new[] { "correlation_id", "request_id", "headers", "request_source", "system_ping", "client_version", "platform", "account_id", "owner_account_id" };
            return new JObject(obj.Properties().Where(p => !ignored.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new JProperty(p.Name, Canonical(p.Value))));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(JObject.FromObject(request)).ToString(Formatting.None))));
    }

    public static object WithTracking(object response, string campaign, string destination)
    {
        var json = JObject.FromObject(response);
        // A successful send has already validated every tracked destination. Older bulk
        // callers can supply destination metadata on recipients rather than the envelope.
        var tracked = !string.IsNullOrWhiteSpace(campaign);
        json["tracking"] = JObject.FromObject(new { text_message_campaign_id = campaign,
            status = tracked ? "tracked" : "untracked",
            reason = tracked ? null : "no_supported_destination_or_tracking_disabled" });
        return json;
    }
}
