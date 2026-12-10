using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScanPay.Account.Model;
using ScanPay.DataModel.Model;
using ScanPay.Utility.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService;

public sealed class SmsInsightsStore
{
    public const int MaxMessages = 2000;
    public const int MaxEvaluatedRecords = 50000;
    private readonly IAmazonDynamoDB client;
    private int evaluated;
    private readonly object capacityLock = new();
    private double? readCapacity;
    private readonly byte[]? cursorKey;
    public SmsInsightsStore(IAmazonDynamoDB client, byte[]? cursorKey = null) { this.client = client; this.cursorKey = cursorKey; }

    public static async Task<object> ReadAsync(SmsInsightsRequest request, ILambdaContext context)
    {
        var settings = SmsRuntimeSettings.Read(context);
        if (!settings.InsightsEnabled)
            throw ResponseStatusFactory.Failed("SMS cohort insights are not enabled. Complete the index migration and readiness checks first.");
        var started = DateTime.UtcNow;
        var account = await BaseAccount.ConvertStaffToOrganizationAsync(request.AccountID, context);
        if (string.IsNullOrWhiteSpace(account)) throw ResponseStatusFactory.BadRequest("Account is required.");
        using var client = DbCRUD<TextMessageDb>.DBClient(context);
        try
        {
            var key = request.View == "messages" || !string.IsNullOrEmpty(request.NextToken) ? await settings.ReadCursorKeyAsync() : null;
            var result = await new SmsInsightsStore(client, key).ReadAsync(account, TextMessageStore.Scope(context, account), request, started);
            Console.WriteLine(JsonConvert.SerializeObject(new { metric = "SmsInsightsSuccess", elapsed_ms = (DateTime.UtcNow - started).TotalMilliseconds }));
            return result;
        }
        catch
        {
            Console.WriteLine("{\"metric\":\"SmsInsightsFailure\"}");
            throw;
        }
    }

    public async Task<object> ReadAsync(string account, string scope, SmsInsightsRequest request, DateTime now)
    {
        SmsInsightsCursor? cursor = null;
        if (!string.IsNullOrEmpty(request.NextToken))
        {
            cursor = SmsInsightsCursor.Decode(request.NextToken, scope, request, cursorKey);
            request.OutcomeBeforeUtc = cursor.Cutoff;
        }
        request.Validate(now);
        var cutoff = request.OutcomeBeforeUtc!.Value;
        List<TextMessageDb> messages;
        if (!string.IsNullOrEmpty(request.MessageID))
        {
            var row = await client.GetItemAsync(new GetItemRequest { TableName = "TextMessage", ConsistentRead = true, ReturnConsumedCapacity = ReturnConsumedCapacity.TOTAL,
                Key = new() { ["MessageID"] = new AttributeValue(request.MessageID) } });
            CaptureCapacity(row.ConsumedCapacity);
            var message = row.Item?.Count > 0 ? Convert<TextMessageDb>(row.Item) : null;
            if (message == null || !SmsInsights.OwnsMessage(message, account, scope))
                throw ResponseStatusFactory.NotFound("Text message was not found.");
            messages = new() { message };
        }
        else
        {
            messages = await QueryAsync<TextMessageDb>(CohortQuery(scope, request), MaxMessages);
            messages = messages.Where(m => SmsInsights.OwnsMessage(m, account, scope) &&
                m.SentAtUtc >= request.FromUtc && m.SentAtUtc < request.ToUtc &&
                (string.IsNullOrEmpty(request.BatchID) || m.BatchID == request.BatchID) &&
                (string.IsNullOrEmpty(request.TextMessageCampaignID) || m.TextMessageCampaignID == request.TextMessageCampaignID))
                .OrderBy(m => m.SentAtUtc).ThenBy(m => m.MessageID, StringComparer.Ordinal).ToList();
        }
        // A summary always covers the full cohort. Detail pages fetch outcomes only for their page.
        var selected = messages;
        if (cursor != null)
            selected = selected.Where(m => m.SentAtUtc > cursor.SentAt ||
                m.SentAtUtc == cursor.SentAt && string.CompareOrdinal(m.MessageID, cursor.MessageID) > 0).ToList();
        var more = request.View == "messages" && selected.Count > request.Limit;
        if (request.View == "messages") selected = selected.Take(request.Limit).ToList();
        var visits = new List<TextMessageClickDb>();
        var transactions = new List<TransactionAmountDb>();
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(selected.Where(m => SmsInsights.IsTracked(m) && m.SentAtUtc.HasValue && m.SentAtUtc < cutoff).Select(async m =>
        {
            await gate.WaitAsync();
            try
            {
                // Existing transaction index is keyed by random message ID. Both event types
                // are independently tenant-checked by the reducer before being returned.
                var clicks = await QueryAsync<TextMessageClickDb>(TextMessageStore.Query("TextMessageClick", "MessageID", m.MessageID), MaxEvaluatedRecords);
                var paid = await QueryAsync<TransactionAmountDb>(TextMessageStore.Query("TransactionAmount", "SmsMessageID", m.MessageID), MaxEvaluatedRecords);
                lock (visits) visits.AddRange(clicks);
                lock (transactions) transactions.AddRange(paid);
            }
            finally { gate.Release(); }
        }));
        var report = JObject.FromObject(SmsInsights.Report(account, scope, selected, visits, transactions, cutoff,
            request.View == "messages" || !string.IsNullOrEmpty(request.MessageID)));
        string next = "";
        if (more)
        {
            var last = selected.Last();
            next = new SmsInsightsCursor { Cutoff = cutoff, SentAt = last.SentAtUtc!.Value, MessageID = last.MessageID }
                .Encode(scope, request, cursorKey);
        }
        return new { status = "success", code = 200, contract = "cohort_v1", as_of_utc = now,
            outcome_before_utc = cutoff, from_utc = request.FromUtc, to_utc = request.ToUtc,
            consistency = "eventual_current_transaction_state", revenue_basis = "successful_attributed_transactions_including_repeat_gifts",
            evaluated_records = evaluated, consumed_read_capacity_units = readCapacity, next_token = next,
            analytics = request.View == "summary" ? report : null,
            messages = request.View == "messages" ? report["messages"] : null };
    }

    public static QueryRequest CohortQuery(string scope, SmsInsightsRequest request)
    {
        var query = new QueryRequest { TableName = "TextMessage", IndexName = "AccountSentAt-index",
            KeyConditionExpression = "#account = :account AND #sent BETWEEN :from AND :to",
            ExpressionAttributeNames = new() { ["#account"] = "AccountScopeKey", ["#sent"] = "AnalyticsSentAtUtc" },
            ExpressionAttributeValues = new() { [":account"] = new AttributeValue(scope),
                [":from"] = new AttributeValue(request.FromUtc!.Value.ToString("o", CultureInfo.InvariantCulture)),
                [":to"] = new AttributeValue(request.ToUtc!.Value.ToString("o", CultureInfo.InvariantCulture)) } };
        var filters = new List<string>();
        if (!string.IsNullOrEmpty(request.BatchID))
        { filters.Add("BatchID = :batch"); query.ExpressionAttributeValues[":batch"] = new AttributeValue(request.BatchID); }
        if (!string.IsNullOrEmpty(request.TextMessageCampaignID))
        { filters.Add("TextMessageCampaignID = :campaign"); query.ExpressionAttributeValues[":campaign"] = new AttributeValue(request.TextMessageCampaignID); }
        if (filters.Count > 0) query.FilterExpression = string.Join(" AND ", filters);
        return query;
    }

    private async Task<List<T>> QueryAsync<T>(QueryRequest query, int max)
    {
        var result = new List<T>();
        do
        {
            if (Volatile.Read(ref evaluated) >= MaxEvaluatedRecords) throw TooLarge();
            query.Limit = Math.Min(250, max + 1 - result.Count);
            query.ReturnConsumedCapacity = ReturnConsumedCapacity.TOTAL;
            QueryResponse page;
            try { page = await client.QueryAsync(query); }
            catch (AmazonDynamoDBException ex) when (ex is ResourceNotFoundException || ex.ErrorCode == "ResourceNotFoundException" || ex.ErrorCode == "ValidationException")
            { throw ResponseStatusFactory.Failed("SMS analytics storage is not ready. Verify the cohort indexes and migration."); }
            if (Interlocked.Add(ref evaluated, page.ScannedCount ?? 0) > MaxEvaluatedRecords) throw TooLarge();
            CaptureCapacity(page.ConsumedCapacity);
            result.AddRange((page.Items ?? new()).Select(Convert<T>));
            if (result.Count > max) throw TooLarge();
            query.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (query.ExclusiveStartKey?.Count > 0);
        return result;
    }
    private void CaptureCapacity(ConsumedCapacity? capacity)
    {
        if (capacity?.CapacityUnits is double units)
            lock (capacityLock) readCapacity = (readCapacity ?? 0) + units;
    }
    private static Exception TooLarge() => ResponseStatusFactory.BadRequest("SMS report exceeds its record budget. Narrow the send range or select a batch/message.");
    private static T Convert<T>(Dictionary<string, AttributeValue> row) =>
        JsonConvert.DeserializeObject<T>(Document.FromAttributeMap(row).ToJson())!;
}

public sealed class SmsInsightsCursor
{
    public DateTime Cutoff { get; set; }
    public DateTime SentAt { get; set; }
    public string MessageID { get; set; } = "";
    public string Binding { get; set; } = "";
    private static byte[] Key()
    {
        try
        {
            var key = System.Convert.FromBase64String(Environment.GetEnvironmentVariable("SMS_ANALYTICS_CURSOR_KEY") ?? "");
            if (key.Length >= 32) return key;
        }
        catch (FormatException) { }
        throw ResponseStatusFactory.Failed("SMS_ANALYTICS_CURSOR_KEY must contain at least 32 random bytes encoded as base64.");
    }
    private static string Bind(string scope, SmsInsightsRequest r) => JsonConvert.SerializeObject(new
        { scope, r.FromUtc, r.ToUtc, r.TextMessageCampaignID, r.BatchID, r.View, r.Limit });
    public string Encode(string scope, SmsInsightsRequest request, byte[]? signingKey = null)
    {
        Binding = Bind(scope, request);
        var body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this));
        return System.Convert.ToBase64String(body) + "." + System.Convert.ToBase64String(HMACSHA256.HashData(signingKey ?? Key(), body));
    }
    public static SmsInsightsCursor Decode(string token, string scope, SmsInsightsRequest request, byte[]? signingKey = null)
    {
        var key = signingKey ?? Key();
        try
        {
            if (token.Length > 4096) throw new FormatException();
            var parts = token.Split('.');
            if (parts.Length != 2) throw new FormatException();
            var body = System.Convert.FromBase64String(parts[0]);
            if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, body), System.Convert.FromBase64String(parts[1]))) throw new FormatException();
            var cursor = JsonConvert.DeserializeObject<SmsInsightsCursor>(Encoding.UTF8.GetString(body))!;
            if (cursor.Binding != Bind(scope, request) || request.OutcomeBeforeUtc.HasValue && request.OutcomeBeforeUtc != cursor.Cutoff) throw new FormatException();
            return cursor;
        }
        catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is NullReferenceException)
        { throw ResponseStatusFactory.BadRequest("Invalid next_token or changed report filters."); }
    }
}
