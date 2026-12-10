using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScanPay.DataModel.Model;
using ScanPay.TextMessagingService;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System.Diagnostics;

int checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
void Reject(Action action, string name) { try { action(); } catch (ResponseStatusException) { Check(true, name); return; } throw new Exception(name); }
async Task RejectAsync(Func<Task> action, string name) { try { await action(); } catch (ResponseStatusException) { Check(true, name); return; } throw new Exception(name); }
var now = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
var smsConfig = SmsRuntimeSettings.Parse("""{"cloud_services":{"aws":{"sms":{"configuration-set":"GGA-PROD-CRM","event-topic-arn":"prod-topic","auto-tracking-enabled":true,"tracking-allowed-hosts":["gogiveanywhere.com"],"insights-enabled":true,"analytics-cursor-secret-arn":"prod-secret"}}}}""");
Check(smsConfig.ConfigurationSet == "GGA-PROD-CRM" && smsConfig.EventTopicArn == "prod-topic" && smsConfig.AutoTrackingEnabled && smsConfig.InsightsEnabled && smsConfig.CursorSecretArn == "prod-secret", "AppConfig parses SMS runtime settings");
Check(!SmsRuntimeSettings.Parse("""{"cloud_services":{"aws":{"sms":{}}}}""").InsightsEnabled, "missing enable flags fail closed");
Reject(() => SmsRuntimeSettings.Parse("{}"), "missing SMS config rejected");
Reject(() => SmsRuntimeSettings.Parse("""{"cloud_services":{"aws":{"sms":{"tracking-allowed-hosts":null}}}}"""), "invalid allowlist rejected");
const string scope = "app:dev:org";
TextMessageDb Message(string id, bool tracked = true) => new() { MessageID = id, AccountID = "org", AccountScopeKey = scope,
    AppName = "app", Runway = "dev", TextMessageCampaignID = tracked ? "campaign" : "", DestinationUrl = tracked ? "https://give.test/give" : "",
    SentAtUtc = now.AddDays(-2), CreateDate = now.AddDays(-20), Status = "delivered" };
TextMessageClickDb Click(string id, string message = "a", string visitor = "visitor") => new() {
    ClickID = id, MessageID = message, VisitorID = visitor, AccountScopeKey = scope, CreateDate = now.AddDays(-1) };
TransactionAmountDb Gift(string id, string message = "a", string status = "success", string currency = "usd") => new() {
    TransactionID = id, SmsMessageID = message, PayeeAccountID = "org", SmsAccountScopeKey = scope,
    StatusState = status, Currency = currency, SmsDonationAmount = 10, CreateDate = now.AddHours(-12), LastUpdate = now.AddHours(-12) };
var messages = new[] { Message("a"), Message("b"), Message("c", false) };
var clicks = new[] { Click("click"), Click("click"), Click("forward", visitor: "forwarded") };
var refund = Gift("refund", status: "refunded"); refund.LastUpdate = now;
var gifts = new[] { Gift("one"), Gift("one"), Gift("two"), Gift("no-click", "b"), Gift("pending", status: "pending"), Gift("refund"), refund };
JObject Report(IEnumerable<TextMessageDb>? m = null, IEnumerable<TextMessageClickDb>? c = null, IEnumerable<TransactionAmountDb>? t = null) =>
    JObject.FromObject(SmsInsights.Report("org", scope, m ?? messages, c ?? clicks, t ?? gifts, now));
var report = Report();
Check((int)report["landing_events"]! == 2 && (int)report["unique_browser_visitors"]! == 2, "retry dedup and forwarded visitors");
Check((int)report["donations"]! == 3, "transaction dedup and latest refund/pending exclusion");
Check((decimal)report["click_through_rate"]!["percentage"]! == 50, "CTR counts distinct tracked accepted messages");
Check((decimal)report["message_conversion_rate"]!["percentage"]! == 100, "multiple gifts do not inflate conversion");
Check((decimal)report["click_to_conversion_rate"]!["percentage"]! == 100, "donation without click excluded from click conversion");
Check((int)report["tracking_coverage"]!["denominator"]! == 3 && (int)report["untracked_accepted"]! == 1, "coverage includes untracked accepted sends");
Check(report["messages"]![2]!["clicked"]!.Type == JTokenType.Null, "untracked engagement unavailable");
Check(Report(Array.Empty<TextMessageDb>())["click_through_rate"]!["percentage"]!.Type == JTokenType.Null, "zero denominator is null");
var foreignClick = Click("foreign"); foreignClick.AccountScopeKey = "app:prod:org";
var foreignGift = Gift("foreign"); foreignGift.SmsAccountScopeKey = "app:dev:other";
Check((int)Report(c: new[] { foreignClick }, t: new[] { foreignGift })["donations"]! == 0 && (int)Report(c: new[] { foreignClick })["landing_events"]! == 0, "event tenant/environment isolation");
var beforeClick = Gift("before-click"); beforeClick.CreateDate = now.AddDays(-1).AddMinutes(-1);
Check((decimal)Report(t: new[] { beforeClick })["click_to_conversion_rate"]!["percentage"]! == 0, "donation must follow landing for click conversion");
var atCutoff = Click("cutoff"); atCutoff.CreateDate = now;
var preSend = Click("before"); preSend.CreateDate = now.AddDays(-3);
Check((int)Report(c: new[] { atCutoff, preSend })["landing_events"]! == 0, "outcomes respect send lower bound and exclusive cutoff");
Check(Report(t: new[] { Gift("usd"), Gift("cad", currency: "cad") })["amount_raised_by_currency"]!.Children().Count() == 2, "currencies remain separate");
var queued = Message("queued"); queued.SentAtUtc = null;
Check((int)Report(m: new[] { queued }, c: new[] { Click("q", "queued") }, t: new[] { Gift("q", "queued") })["provider_accepted"]! == 0, "queued is not provider accepted");
var legacy = JObject.FromObject(TextMessageAnalyticsService.Aggregate("org", messages, clicks, gifts));
Check(legacy["donation_conversion_rate"] != null && legacy["click_through_rate"] == null, "legacy contract unchanged");

SmsInsightsRequest Request() => new() { FromUtc = now.AddDays(-3), ToUtc = now.AddDays(-1), View = "messages", Limit = 1 };
Reject(() => new SmsInsightsRequest().Validate(now), "cohort requires date range");
Reject(() => new SmsInsightsRequest { FromUtc = now.AddDays(-91), ToUtc = now }.Validate(now), "90 day limit");
Reject(() => new SmsInsightsRequest { MessageID = "a", Limit = 101 }.Validate(now), "page limit");
Reject(() => new SmsInsightsRequest { MessageID = "a", BatchID = "b" }.Validate(now), "detail cannot silently ignore cohort filters");
Environment.SetEnvironmentVariable("SMS_ANALYTICS_CURSOR_KEY", Convert.ToBase64String(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray()));
var token = new SmsInsightsCursor { Cutoff = now, SentAt = now.AddDays(-2), MessageID = "a" }.Encode(scope, Request());
Check(SmsInsightsCursor.Decode(token, scope, Request()).MessageID == "a", "signed cursor roundtrip");
var devKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
var prodKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
var configuredToken = new SmsInsightsCursor { Cutoff = now, SentAt = now.AddDays(-2), MessageID = "a" }.Encode(scope, Request(), devKey);
Check(SmsInsightsCursor.Decode(configuredToken, scope, Request(), devKey).MessageID == "a", "explicit AppConfig secret key roundtrip");
Reject(() => SmsInsightsCursor.Decode(configuredToken, scope, Request(), prodKey), "DEV cursor rejected with PROD signing key");
Reject(() => SmsInsightsCursor.Decode(token, "app:dev:other", Request()), "cursor cannot cross tenants");
Reject(() => SmsInsightsCursor.Decode(token[..^3] + "aaa", scope, Request()), "cursor tampering rejected");
var changed = Request(); changed.Limit = 2;
Reject(() => SmsInsightsCursor.Decode(token, scope, changed), "cursor bound to filters and page size");

Environment.SetEnvironmentVariable("SMS_TRACKING_BASE_URL", "https://track.test/sms/l");
Environment.SetEnvironmentVariable("SMS_AUTO_TRACKING_ENABLED", "true");
Check(TextMessageTrackingService.ShouldAutoTrack(new SendTextMessageRequest { ResourceID = "giving" }), "campaign context enables automatic tracking");
Check(!TextMessageTrackingService.ShouldAutoTrack(new SendTextMessageRequest { ResourceID = "giving", ResourceType = "event" }), "unsupported resource is not automatically tagged");
var link = "https://track.test/sms/l/id";
Check(TextMessageTrackingService.BuildBody("Give {{donation_link}}", "id", "campaign") == "Give " + link, "placeholder resolved inline");
Check(TextMessageTrackingService.BuildBody("Give https://give.test/give", "id", "campaign", "https://give.test/give") == "Give " + link, "existing destination replaced without duplicate");
Check(TextMessageTrackingService.BuildBody("Give (https://give.test/give).", "id", "campaign", "https://give.test/give") == "Give (" + link + ").", "sentence punctuation preserved without duplicate link");
Check(TextMessageTrackingService.BuildBody("https://give.test/give-more", "id", "campaign", "https://give.test/give").StartsWith("https://give.test/give-more"), "URL prefixes are not rewritten");
Reject(() => TextMessageTrackingService.BuildBody("{{donation_link}} {{donation_link}}", "id", "campaign"), "duplicate CTA rejected");
Reject(() => TextMessageTrackingService.BuildBody("{{donation_link}}", "id", ""), "untracked placeholder cannot reach provider");
var preview = BulkTextMessagePreview.Estimate(new RecipientSummary { EligibleRecipientCount = 3 }, "Give {{donation_link}}", "campaign");
Check(preview.EstimatedCredits == 3 * SmsCredits.Count(preview.BodyPreview), "preview and charged body use same calculation");
Check((string)JObject.FromObject(SmsSendApi.WithTracking(new { status = "success" }, "campaign", ""))["tracking"]!["status"]! == "tracked", "legacy bulk recipient destinations retain tracking status");

using var db = new FakeDynamo();
db.Messages.AddRange(messages);
db.Clicks.AddRange(clicks);
db.Gifts.AddRange(gifts);
var first = JObject.FromObject(await new SmsInsightsStore(db).ReadAsync("org", scope, Request(), now));
Check(first["messages"]!.Count() == 1 && (string)first["messages"]![0]!["message_id"]! == "a", "detail pages ordered by acceptance then ID");
Check((double)first["consumed_read_capacity_units"]! == 6, "capacity diagnostics total cohort and event reads");
var secondRequest = Request(); secondRequest.NextToken = (string)first["next_token"]!;
var second = JObject.FromObject(await new SmsInsightsStore(db).ReadAsync("org", scope, secondRequest, now.AddMinutes(1)));
Check((string)second["messages"]![0]!["message_id"]! == "b" && (DateTime)second["outcome_before_utc"]! == now, "pagination continues and freezes outcome cutoff");
Check(db.Queries.All(q => q.IndexName is "AccountSentAt-index" or "MessageID-index" or "SmsMessageID-index"), "only scoped analytics indexes queried");
Check(db.Queries.First().ExpressionAttributeNames["#sent"] == "AnalyticsSentAtUtc" && db.Queries.First().KeyConditionExpression.Contains("BETWEEN"), "date range pushed into sparse acceptance index");
Check(db.Queries.Where(q => q.TableName != "TextMessage").All(q => q.ExpressionAttributeValues[":key"].S is "a" or "b"), "detail loads outcomes only for page messages");
await RejectAsync(async () => await new SmsInsightsStore(db).ReadAsync("other", "app:dev:other", new() { MessageID = "a" }, now), "message detail tenant authorization");
db.FailIndex = true;
await RejectAsync(async () => await new SmsInsightsStore(db).ReadAsync("org", scope, Request(), now), "missing index fails closed");
db.FailIndex = false;
var mismatched = Message("bad-env"); mismatched.Runway = "prod"; db.Messages.Add(mismatched);
await RejectAsync(async () => await new SmsInsightsStore(db).ReadAsync("org", scope, new() { MessageID = "bad-env" }, now), "environment tags checked independently of scope key");
db.Messages.Remove(mismatched);
db.Messages.AddRange(Enumerable.Range(0, SmsInsightsStore.MaxMessages).Select(i => Message("overflow-" + i)));
await RejectAsync(async () => await new SmsInsightsStore(db).ReadAsync("org", scope, Request(), now), "oversized cohort fails instead of returning partial totals");
db.Messages.RemoveRange(3, db.Messages.Count - 3);

int executions = 0;
SendTextMessageApiRequest SendRequest(string body = "Give") => new() { IdempotencyKey = "send-1", Body = body, ResourceID = "giving" };
async Task<object> Execute(SendTextMessageApiRequest req) => await SmsSendApi.ExecuteAsync(scope, "send", req, db, () => {
    executions++; return Task.FromResult<object>(new { status = "success", campaign = req.TextMessageCampaignID }); });
var send1 = JObject.FromObject(await Execute(SendRequest()));
var send2 = JObject.FromObject(await Execute(SendRequest()));
Check(executions == 1 && JToken.DeepEquals(send1, send2), "retry returns persisted response without repeating send");
Check(Guid.TryParse((string?)send1["campaign"], out _), "retry-safe outreach ID generated");
await RejectAsync(async () => await Execute(SendRequest("Changed")), "idempotency conflict rejected");
var failed = SendRequest(); failed.IdempotencyKey = "uncertain";
try { await SmsSendApi.ExecuteAsync(scope, "send", failed, db, () => throw new InvalidOperationException("uncertain")); } catch (InvalidOperationException) { }
var retry = SendRequest(); retry.IdempotencyKey = "uncertain";
var pending = JObject.FromObject(await SmsSendApi.ExecuteAsync(scope, "send", retry, db, () => throw new Exception("must not run")));
Check((int)pending["code"]! == 202, "uncertain send is never automatically duplicated");
var rejectedRequest = SendRequest(); rejectedRequest.IdempotencyKey = "rejected";
await RejectAsync(async () => await SmsSendApi.ExecuteAsync(scope, "send", rejectedRequest, db,
    () => throw ResponseStatusException.ResponseStatusFactory.BadRequest("Invalid recipient")), "validation failure returned to caller");
var rejectedRetry = SendRequest(); rejectedRetry.IdempotencyKey = "rejected";
await RejectAsync(async () => await SmsSendApi.ExecuteAsync(scope, "send", rejectedRetry, db,
    () => throw new Exception("must not run")), "validation rejection replayed rather than stuck processing");

// Representative reducer benchmark, not a claim about network/DynamoDB latency.
var largeMessages = Enumerable.Range(0, 2000).Select(i => Message("m" + i)).ToArray();
var largeClicks = largeMessages.SelectMany(m => Enumerable.Range(0, 10).Select(i => Click(m.MessageID + i, m.MessageID))).ToArray();
var largeGifts = largeMessages.Select(m => Gift(m.MessageID, m.MessageID)).ToArray();
var watch = Stopwatch.StartNew();
var large = Report(largeMessages, largeClicks, largeGifts); watch.Stop();
Check((int)large["donations"]! == 2000 && (decimal)large["click_through_rate"]!["percentage"]! == 100, "2000-message / 20000-click reconciliation");
Check(watch.Elapsed < TimeSpan.FromSeconds(5), "reducer benchmark below 5 seconds");
Console.WriteLine($"Reducer benchmark: {watch.ElapsedMilliseconds} ms. All {checks} checks passed.");

sealed class FakeDynamo : AmazonDynamoDBClient
{
    public List<TextMessageDb> Messages = new();
    public List<TextMessageClickDb> Clicks = new();
    public List<TransactionAmountDb> Gifts = new();
    public List<QueryRequest> Queries = new();
    public Dictionary<string, Dictionary<string, AttributeValue>> Requests = new();
    public bool FailIndex;
    public FakeDynamo() : base(new BasicAWSCredentials("fake", "fake"), new AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:1" }) { }
    static Dictionary<string, AttributeValue> Row(object value) => Document.FromJson(JsonConvert.SerializeObject(value)).ToAttributeMap();
    public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken token = default)
    {
        if (FailIndex) throw new ResourceNotFoundException("missing");
        lock (Queries) Queries.Add(request);
        var key = request.ExpressionAttributeValues.GetValueOrDefault(":key")?.S;
        var rows = request.TableName == "TextMessage" ? Messages.Select(Row).ToList() : request.TableName == "TextMessageClick"
            ? Clicks.Where(c => c.MessageID == key).Select(Row).ToList() : Gifts.Where(t => t.SmsMessageID == key).Select(Row).ToList();
        return Task.FromResult(new QueryResponse { Items = rows, ScannedCount = rows.Count, ConsumedCapacity = new() { CapacityUnits = 2 } });
    }
    public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken token = default)
    {
        var row = request.TableName == "TextMessageSendRequest" ? Requests.GetValueOrDefault(request.Key["RequestID"].S) :
            Messages.Where(m => m.MessageID == request.Key["MessageID"].S).Select(Row).FirstOrDefault();
        return Task.FromResult(new GetItemResponse { Item = row ?? new() });
    }
    public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken token = default)
    {
        if (!Requests.TryAdd(request.Item["RequestID"].S, request.Item)) throw new ConditionalCheckFailedException("exists");
        return Task.FromResult(new PutItemResponse());
    }
    public override Task<UpdateItemResponse> UpdateItemAsync(UpdateItemRequest request, CancellationToken token = default)
    {
        if (request.ExpressionAttributeValues.TryGetValue(":response", out var response))
            Requests[request.Key["RequestID"].S]["Response"] = response;
        else Requests[request.Key["RequestID"].S]["RejectionMessage"] = request.ExpressionAttributeValues[":message"];
        return Task.FromResult(new UpdateItemResponse());
    }
}
