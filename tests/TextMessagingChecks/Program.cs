using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Newtonsoft.Json;
using ScanPay.DataModel.Model;
using ScanPay.Subscription.Model;
using ScanPay.TextMessagingService;
using ServiceStack.Aws.DynamoDb;
using ScanPay.Queue.Model;
using Amazon.Lambda.SQSEvents;
using ScanPay.TextMessaging.Model;
using Newtonsoft.Json.Linq;
using ScanPay.Utility.Model;

int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    Console.WriteLine("PASS: " + name);
    checks++;
}

Check(SmsCredits.Count(new string('a', 160)) == 1, "160 GSM characters use one credit");
Check(SmsCredits.Count(new string('a', 161)) == 2, "161 GSM characters use two credits");
Check(SmsCredits.Count(new string('^', 80)) == 1, "GSM extension characters consume two septets");
Check(SmsCredits.Count(new string('^', 81)) == 2, "GSM extension boundary creates a second segment");
Check(SmsCredits.Count(new string('^', 153)) == 3, "multipart boundary cannot split GSM escape sequence");
Check(SmsCredits.Count(new string('漢', 70)) == 1, "70 Unicode code units use one credit");
Check(SmsCredits.Count(new string('漢', 71)) == 2, "71 Unicode code units use two credits");
Check(SmsCredits.Count(string.Concat(Enumerable.Repeat("😀", 36))) == 2, "emoji surrogate pairs count as two code units");
Check(SmsCredits.Count(string.Concat(Enumerable.Repeat("😀", 67))) == 3, "multipart boundary cannot split a surrogate pair");
Check(SmsCredits.HasAllowance(2, 2), "entire remaining allowance can be spent");
Check(!SmsCredits.HasAllowance(1, 2), "over-limit request rejected");
Check(!SmsCredits.HasAllowance(0, 1), "zero balance rejected");
Check(!SmsCredits.HasAllowance(10, -1), "negative usage rejected");
SmsCredits.RequireAllowance(2, 2);
foreach (var balance in new long[] { 0, 3 })
{
    try
    {
        SmsCredits.RequireAllowance(balance, 12);
        throw new Exception("Insufficient SMS credits should have been rejected.");
    }
    catch (ResponseStatusException exception)
    {
        Check(exception.ResponseStatus?.Status == 429 && exception.ResponseStatus.Message ==
            "You do not have enough SMS credits to send these text messages. " +
            $"This send requires 12 SMS credits, but only {balance} are available. " +
            "Add SMS credits, reduce the number of recipients, or shorten your message and try again.",
            "Credit rejection preserves required and available credits in a structured 429");
    }
}

foreach (var invalidPhone in new[] { "123", "not-a-phone", "9876543210", "+12025550123 ext 9" })
{
    try
    {
        await new TextMessagingConsentService().EnsureCanSendAsync("test-account",
            new SendTextMessageRequest { ToPhoneNumber = invalidPhone, CountryCode = "US", Body = "Test" }, null!);
        throw new Exception("Invalid phone should have been rejected before database access.");
    }
    catch (ResponseStatusException exception)
    {
        Check(exception.ResponseStatus?.Status == 400 &&
            exception.ResponseStatus.Message == "Invalid phone number. Provide a valid phone number and country code.",
            "Invalid SMS destination returns a structured 400 before consent, credits or queueing");
        var response = JObject.Parse(exception.ResponseStatus!.ToJson());
        Check((int)response["Status"]! == 400 && ((string)response["Message"]!).StartsWith("Invalid phone number"),
            "Invalid-number rejection serializes into the frontend's Lambda error contract");
    }
}

var activity = SubscriptionOperation.SubscriptionActivityFromDb(new SubscriptionActivityDb
{
    MonthlySMSCreditsRemaining = 7, MonthlySMSCreditsUsed = 3, AddOnMonthlySMSCreditsPurchased = 5,
    Runway = "development"
}, null!);
Check(activity.MonthlySMSCreditsRemaining == 7 && activity.MonthlySMSCreditsUsed == 3 && activity.AddOnMonthlySMSCreditsPurchased == 5,
    "subscription mapping preserves SMS balances, usage, and add-ons");

var envelope = TextMessageQueue.CreatePayload(new TextMessageDb
{
    MessageID = "queued-message", AppName = "giveanywhere", Runway = "production", Body = "not-in-queue"
});
Check(PayloadType.StringToType(envelope.Type) == PayloadType.Type.ProcessTextMessages && envelope.QueueName == "ProcessCRM",
    "producer uses registered CRM text-processing payload type");
Check(envelope.AppName == "giveanywhere" && envelope.Runway == "production" && !envelope.Data.Contains("not-in-queue"),
    "queue envelope preserves routing without copying text content");
Check(JsonConvert.DeserializeObject<TextMessageQueueItem>(envelope.Data)!.MessageID == "queued-message",
    "broker payload matches processor request contract");
var routes = new List<string>();
var broker = new ScanPay.Lambda.CRMBroker.Function((payload, function, context) =>
{
    routes.Add(function);
    Check(payload.Runway == envelope.Runway && payload.AppName == envelope.AppName, "broker preserves alias-routing context");
    return Task.CompletedTask;
});
SQSEvent Event(QueuePayload payload) => new() { Records = new() { new() { Body = JsonConvert.SerializeObject(payload), MessageId = "sqs-id" } } };
await broker.FunctionHandler(Event(envelope), null!);
Check(routes.Single() == "scanpay_process_text_messages", "CRM broker routes SMS to text processor");
envelope.Type = PayloadType.TypeToString(PayloadType.Type.ProcessGroupEmails);
await broker.FunctionHandler(Event(envelope), null!);
Check(routes.Last() == "scanpay_process_group_emails", "CRM group email route remains intact");
envelope.Type = PayloadType.TypeToString(PayloadType.Type.ProcessTextMessages);
var failingBroker = new ScanPay.Lambda.CRMBroker.Function((_, _, _) => throw new InvalidOperationException("worker failure"));
var retryResponse = await failingBroker.FunctionHandler(Event(envelope), new BrokerTestContext());
Check(retryResponse.BatchItemFailures.Single().ItemIdentifier == "sqs-id", "worker failure is returned as a partial batch failure so SQS can retry");
var smsID = "11111111-2222-4333-8444-555555555555";
Check(SmsTrackingLink.CompactId("fc15ab5c-2d6b-4a34-842a-b27ca1696b62") == "_BWrXC1rSjSEKrJ8oWlrYg", "Compact SMS token preserves canonical GUID byte order");
var shortSettings = new SmsRuntimeSettings { TrackingBaseUrl = "https://tinyurl.gogiveanywhere.com/s/d", TrackingLinkFormat = "compact_guid" };
Check(SmsTrackingLink.Build(shortSettings, smsID, new BrokerTestContext()).EndsWith(SmsTrackingLink.CompactId(smsID)), "DEV branded link uses compact message ID");
shortSettings.TrackingBaseUrl = "https://tinyurl.gogiveanywhere.com/s/p";
bool wrongLinkEnvironment = false;
try { SmsTrackingLink.Build(shortSettings, smsID, new BrokerTestContext()); } catch (ResponseStatusException) { wrongLinkEnvironment = true; }
Check(wrongLinkEnvironment, "DEV sending rejects a PROD branded route");
Check(SmsTrackingLink.Build(new SmsRuntimeSettings { TrackingBaseUrl = "https://api.gogiveanywhere.com/dev/sms/l" }, smsID).EndsWith(smsID), "Legacy link configuration retains full GUIDs");
Environment.SetEnvironmentVariable("SMS_TRACKING_LINK_FORMAT", "compact_guid");
Environment.SetEnvironmentVariable("SMS_TRACKING_BASE_URL", "https://tinyurl.gogiveanywhere.com/s/d");
var shortBody = TextMessageTrackingService.BuildBody(new string('a', 95), smsID, "outreach");
Environment.SetEnvironmentVariable("SMS_TRACKING_LINK_FORMAT", null);
Environment.SetEnvironmentVariable("SMS_TRACKING_BASE_URL", "https://api.gogiveanywhere.com/dev/sms/l");
var longBody = TextMessageTrackingService.BuildBody(new string('a', 95), smsID, "outreach");
Check(shortBody.Length < longBody.Length && SmsCredits.Count(shortBody) == 1 && SmsCredits.Count(longBody) == 2, "Compact link reduces segment cost at the GSM boundary");
var link = new TextMessageLinkDb { MessageID = smsID, AccountID = "org", ResourceID = "campaign", ResourceType = "campaign", AppName = "app", Runway = "dev" };
Check(SmsAttribution.Matches(link, "org", "campaign", "app", "dev"), "SMS attribution matches authoritative campaign");
var offeringLink = new TextMessageLinkDb { AccountID = "org", ResourceID = "fund", ResourceType = "offering", AppName = "app", Runway = "prod" };
Check(SmsAttribution.MatchesResource(offeringLink, "org", "fund", "offering", "app", "prod"), "Offering attribution matches in PROD");
Check(!SmsAttribution.Matches(offeringLink, "org", "fund", "app", "prod") &&
    !SmsAttribution.MatchesResource(offeringLink, "other", "fund", "offering", "app", "prod") &&
    !SmsAttribution.MatchesResource(offeringLink, "org", "fund", "offering", "app", "dev"), "Offering attribution rejects wrong resource type, owner and environment");
var fundSettings = new SmsRuntimeSettings { GeneralFundUrlTemplate = "https://example.org/?data=6000:{account_id}:{offering_id}:us", DonationUrlTemplate = "https://example.org/c/{campaign_id}" };
Check(TextMessageTrackingService.DonationDestination(fundSettings, "org", "fund", "offering") == "https://example.org/?data=6000:org:fund:us", "Offering destination includes owner and Offering ID");
Check(TextMessageTrackingService.DonationDestination(fundSettings, "org", "campaign", "campaign") == "https://example.org/c/campaign", "Campaign destination remains unchanged");
Check(TextMessageTrackingService.DonationDestination(fundSettings, "org&bad", "fund?bad", "offering").Contains("org%26bad:fund%3Fbad"), "Destination identifiers cannot inject query parameters");
bool missingFundTemplate = false;
try { TextMessageTrackingService.DonationDestination(new SmsRuntimeSettings(), "org", "fund", "offering"); }
catch (ResponseStatusException) { missingFundTemplate = true; }
Check(missingFundTemplate, "Offering tracking fails closed without its URL template");
Check(!SmsAttribution.Matches(link, "other", "campaign", "app", "dev") && !SmsAttribution.Matches(link, "org", "other", "app", "dev") && !SmsAttribution.Matches(link, "org", "campaign", "app", "prod"), "Reject cross-tenant, campaign and environment attribution");
Check(SmsAttribution.AppendToUrl("https://example.org/give?keep=yes&socialpostid=old#pay", smsID) == "https://example.org/give?keep=yes&smsid=" + smsID + "#pay", "SMS redirect replaces competing attribution and preserves query and fragment");
bool competingAttribution = false;
try { SmsAttribution.ExclusiveSocial(smsID, smsID); } catch (ScanPay.Utility.Model.ResponseStatusException) { competingAttribution = true; }
Check(competingAttribution, "Two primary donation sources are rejected");
var analyticsQuery = TextMessageAnalyticsRequest.FromQuery(JObject.Parse("{\"text_message_campaign_id\":\"campaign\",\"from_utc\":\"2026-10-01T01:00:00-07:00\"}"));
Check(analyticsQuery.TextMessageCampaignID == "campaign" && analyticsQuery.FromUtc == new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), "Analytics GET reads campaign/date query parameters and normalizes offsets to UTC");
Check(!TextMessagingConsentService.AllowsConsent(null, false), "Phone-only sends require affirmative consent");
Check(!TextMessagingConsentService.AllowsConsent(new TextMessageConsentDb { Status = TextMessageConsentStatus.OptedOut }, true), "Phone opt-out overrides contact eligibility");
Check(TextMessagingConsentService.AllowsConsent(new TextMessageConsentDb { Status = TextMessageConsentStatus.OptedIn }, false), "Phone-only opt-in is eligible");
Environment.SetEnvironmentVariable("SMS_TRACKING_BASE_URL", "https://example.org/sms/l");
var trackedBody = TextMessageTrackingService.BuildBody(new string('a', 150), smsID, "campaign");
Check(SmsCredits.Count(trackedBody) > SmsCredits.Count(new string('a', 150)) && trackedBody.EndsWith(smsID), "Tracking link is included in segment/credit calculation");
var eventTime = DateTime.UtcNow;
var receipt = new TextMessageWebhookRequest { Status = "TEXT_DELIVERED", EventAtUtc = eventTime };
Check(!TextMessageDeliveryEvents.CanApply(new TextMessageDb { Status = TextMessageStatus.Delivered }, receipt), "Delivered is not applied twice");
Check(!TextMessageDeliveryEvents.CanApply(new TextMessageDb { Status = TextMessageStatus.Sent, LastProviderEventAtUtc = eventTime.AddSeconds(1) }, receipt), "Out-of-order provider event cannot regress state");
Check(TextMessageDeliveryEvents.MapStatus("TEXT_SUCCESSFUL") == TextMessageStatus.Sent, "Carrier acceptance is not a handset delivery claim");
var metricMessages = new[] { new TextMessageDb { MessageID = smsID, AccountID = "org", Status = TextMessageStatus.Sent } };
var metricClicks = new[] { new TextMessageClickDb { ClickID = "a", MessageID = smsID, VisitorID = "visitor" }, new TextMessageClickDb { ClickID = "a", MessageID = smsID, VisitorID = "visitor" } };
TransactionAmountDb Donation(string id, string status, decimal amount, int seconds = 0) => new()
{
    TransactionID = id, SmsMessageID = smsID, PayeeAccountID = "org", StatusState = status,
    SmsDonationAmount = amount, Currency = "usd", PayerAccountID = "actual-donor", LastUpdate = eventTime.AddSeconds(seconds)
};
var donations = new[] { Donation("paid", "success", 25), Donation("paid", "success", 25), Donation("pending", "pending", 40), Donation("refund", "success", 50), Donation("refund", "refunded", 50, 1) };
var metrics = JObject.FromObject(TextMessageAnalyticsService.Aggregate("org", metricMessages, metricClicks, donations));
Check((int)metrics["donations"]! == 1 && (decimal)metrics["total_amount_raised"]! == 25 && (int)metrics["landing_events"]! == 1, "Analytics deduplicates clicks/payments and excludes pending/refunded donations");
var cad = Donation("cad", "success", 30); cad.Currency = "cad";
Check(JObject.FromObject(TextMessageAnalyticsService.Aggregate("org", metricMessages, metricClicks, donations.Append(cad)))["total_amount_raised"]!.Type == JTokenType.Null, "Mixed currencies are never summed");
Check(JsonConvert.DeserializeObject<ScanPay.Payment.Model.OneTimePayRequest>("{\"sms_message_id\":\"" + smsID + "\"}")!.SmsMessageID == smsID, "Payment accepts SMS attribution contract");
if (args.Contains("--routing-only"))
{
    Console.WriteLine($"All {checks} non-database checks passed.");
    return;
}

// Deliberately fixed to loopback with fake credentials; this test cannot target AWS.
using var db = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
    new AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:18000" });
foreach (var table in new[] { ("TextMessage", "MessageID"), ("SubscriptionActivity", "SubscriptionActivityID"), ("TextMessageBatch", "BatchID"), ("TextMessageEvent", "EventID"), ("TextMessageClick", "ClickID") })
{
    try { await db.DeleteTableAsync(table.Item1); } catch (ResourceNotFoundException) { }
    await db.CreateTableAsync(new CreateTableRequest
    {
        TableName = table.Item1, BillingMode = BillingMode.PAY_PER_REQUEST,
        KeySchema = new() { new KeySchemaElement(table.Item2, KeyType.HASH) },
        AttributeDefinitions = table.Item1 == "TextMessage"
            ? new() { new AttributeDefinition(table.Item2, ScalarAttributeType.S), new AttributeDefinition("AccountScopeKey", ScalarAttributeType.S), new AttributeDefinition("CreateDate", ScalarAttributeType.S) }
            : new() { new AttributeDefinition(table.Item2, ScalarAttributeType.S) },
        GlobalSecondaryIndexes = table.Item1 == "TextMessage"
            ? new() { new GlobalSecondaryIndex { IndexName = "AccountScopeKey-index", KeySchema = new() { new KeySchemaElement("AccountScopeKey", KeyType.HASH), new KeySchemaElement("CreateDate", KeyType.RANGE) }, Projection = new Projection { ProjectionType = ProjectionType.ALL } } }
            : null
    });
}
async Task Seed(string id, string status = TextMessageStatus.Queued, string batch = "")
{
    await db.PutItemAsync("TextMessage", Document.FromJson(JsonConvert.SerializeObject(new TextMessageDb
    {
        MessageID = id, AccountID = "org", AccountScopeKey = "none", Status = status, Body = "hello", BatchID = batch
    })).ToAttributeMap());
}
async Task Balance(long credits)
{
    await db.PutItemAsync("SubscriptionActivity", new Dictionary<string, AttributeValue>
    {
        ["SubscriptionActivityID"] = new("activity"), ["MonthlySMSCreditsRemaining"] = new() { N = credits.ToString() },
        ["MonthlySMSCreditsUsed"] = new() { N = "0" }
    });
}
async Task<bool> Claim(string id, int credits = 1)
{
    try
    {
        await db.TransactWriteItemsAsync(TextMessageDispatchStore.ClaimRequest(
            await DbCRUD<TextMessageDb>.ReadConsistentAsync(id, null!, db), "activity", credits));
        return true;
    }
    catch (TransactionCanceledException) { return false; }
}
async Task<long> Remaining()
{
    var response = await db.GetItemAsync(new GetItemRequest
    {
        TableName = "SubscriptionActivity", ConsistentRead = true,
        Key = new() { ["SubscriptionActivityID"] = new("activity") }
    });
    return long.Parse(response.Item["MonthlySMSCreditsRemaining"].N);
}
await Balance(1);
await Seed("first");
await Seed("second");
var attempts = await Task.WhenAll(Claim("first"), Claim("second"));
Check(attempts.Count(x => x) == 1 && await Remaining() == 0, "concurrent sends cannot overspend one remaining credit");
string winner = attempts[0] ? "first" : "second";
Check(!await Claim(winner) && await Remaining() == 0, "duplicate delivery cannot claim or charge again");
await Balance(2);
await Seed("full");
Check(await Claim("full", 2) && await Remaining() == 0, "atomic debit accepts exact remaining balance");
await Balance(2);
await Seed("over");
Check(!await Claim("over", 3) && await Remaining() == 2, "failed debit rolls back the message claim");
Check(await Claim("over", 2), "message remains eligible after a rejected debit");
await Balance(2);
await Seed("canceled", TextMessageStatus.Canceled);
Check(!await Claim("canceled") && await Remaining() == 2, "cancellation wins against dispatch without spending credits");

await Balance(4);
await Seed("success", batch: "batch");
await Seed("failure", batch: "batch");
await db.PutItemAsync("TextMessageBatch", Document.FromJson(JsonConvert.SerializeObject(new TextMessageBatchDb
{
    BatchID = "batch", RequestedCount = 2, QueuedCount = 2, Status = TextMessageStatus.Queued
})).ToAttributeMap());
Check(await Claim("success", 2) && await Claim("failure", 2), "two messages reserve their segment credits");
await TextMessageDispatchStore.CompleteAsync(new TextMessageDb
{
    MessageID = "success", BatchID = "batch", SegmentCount = 2, Status = TextMessageStatus.Sent,
    Provider = "AWS_SMS", ProviderMessageID = "provider-id"
}, "activity", true, null!, db);
await TextMessageDispatchStore.CompleteAsync(new TextMessageDb
{
    MessageID = "failure", BatchID = "batch", SegmentCount = 2, Status = TextMessageStatus.Failed,
    Provider = "test", ErrorCode = "Rejected", ErrorMessage = "Definite failure"
}, "activity", false, null!, db);
Check(await Remaining() == 2, "definite failure refunds credits while successful sends retain usage");
var completed = await db.GetItemAsync("TextMessageBatch", new Dictionary<string, AttributeValue> { ["BatchID"] = new("batch") });
Check(completed.Item["SentCount"].N == "1" && completed.Item["FailedCount"].N == "1" && completed.Item["QueuedCount"].N == "0" && completed.Item["Status"].S == TextMessageStatus.Failed,
    "mixed batch completion updates counts and final status");
bool duplicateFailed = false;
try
{
    await TextMessageDispatchStore.CompleteAsync(new TextMessageDb
    {
        MessageID = "failure", BatchID = "batch", SegmentCount = 2, Status = TextMessageStatus.Failed
    }, "activity", false, null!, db);
}
catch (TransactionCanceledException) { duplicateFailed = true; }
Check(duplicateFailed && await Remaining() == 2, "duplicate completion cannot refund twice");
var poco = new ServiceStack.Aws.DynamoDb.PocoDynamo(db).RegisterTable<TextMessageDb>();
var stored = await poco.GetItemAsync<TextMessageDb>("success");
Check(stored.Status == TextMessageStatus.Sent && stored.SentAtUtc.HasValue && stored.SegmentCount == 2,
    "transaction-written records round-trip through existing PocoDynamo readers");
var delivery = new TextMessageWebhookRequest { MessageID = "success", ProviderMessageID = "provider-id", EventID = "event1", EventAtUtc = DateTime.UtcNow, Status = "TEXT_DELIVERED" };
await TextMessageDeliveryEvents.ApplyAsync(delivery, null!, db);
await TextMessageDeliveryEvents.ApplyAsync(delivery, null!, db);
delivery.EventID = "event2"; delivery.Status = "TEXT_PENDING"; delivery.EventAtUtc = delivery.EventAtUtc.AddSeconds(-1);
await TextMessageDeliveryEvents.ApplyAsync(delivery, null!, db);
var delivered = await DbCRUD<TextMessageDb>.ReadConsistentAsync("success", null!, db);
var deliveredBatch = await DbCRUD<TextMessageBatchDb>.ReadConsistentAsync("batch", null!, db);
Check(delivered.Status == TextMessageStatus.Delivered && deliveredBatch.DeliveredCount == 1 && deliveredBatch.SentCount == 1, "Duplicate and delayed callbacks cannot regress delivery or double-count batch");
await Balance(2);
await Seed("scheduled", TextMessageStatus.Scheduled, "scheduled-batch");
await db.PutItemAsync("TextMessageBatch", Document.FromJson(JsonConvert.SerializeObject(new TextMessageBatchDb { BatchID = "scheduled-batch", RequestedCount = 1, ScheduledCount = 1 })).ToAttributeMap());
Check(await Claim("scheduled"), "Scheduled message can be claimed");
await TextMessageDispatchStore.CompleteAsync(new TextMessageDb { MessageID = "scheduled", BatchID = "scheduled-batch", Status = TextMessageStatus.Sent, Provider = "AWS_SMS", ProviderMessageID = "scheduled-provider" }, "activity", true, null!, db);
var scheduledBatch = await DbCRUD<TextMessageBatchDb>.ReadConsistentAsync("scheduled-batch", null!, db);
Check(scheduledBatch.QueuedCount == 0 && scheduledBatch.ScheduledCount == 0 && scheduledBatch.SendingCount == 0 && scheduledBatch.SentCount == 1, "Scheduled completion never decrements queued below zero");
await Seed("cancel-batch-message", TextMessageStatus.Scheduled, "cancel-batch");
await db.PutItemAsync("TextMessageBatch", Document.FromJson(JsonConvert.SerializeObject(new TextMessageBatchDb { BatchID = "cancel-batch", RequestedCount = 1, ScheduledCount = 1 })).ToAttributeMap());
await TextMessageDispatchStore.CancelAsync(new TextMessageDb { MessageID = "cancel-batch-message", BatchID = "cancel-batch" }, null!, db);
var canceledBatch = await DbCRUD<TextMessageBatchDb>.ReadConsistentAsync("cancel-batch", null!, db);
Check(canceledBatch.ScheduledCount == 0 && canceledBatch.CanceledCount == 1 && canceledBatch.Status == TextMessageStatus.Canceled, "Cancellation updates batch counters and completion atomically");
await Seed("ineligible", batch: "ineligible-batch");
await db.PutItemAsync("TextMessageBatch", Document.FromJson(JsonConvert.SerializeObject(new TextMessageBatchDb { BatchID = "ineligible-batch", RequestedCount = 1, QueuedCount = 1 })).ToAttributeMap());
var ineligible = new TextMessageDb { MessageID = "ineligible", BatchID = "ineligible-batch", Status = TextMessageStatus.Queued };
await TextMessageDispatchStore.RejectIneligibleAsync(ineligible, null!, db);
await TextMessageDispatchStore.RejectIneligibleAsync(ineligible, null!, db);
var rejectedBatch = await DbCRUD<TextMessageBatchDb>.ReadConsistentAsync("ineligible-batch", null!, db);
Check(rejectedBatch.FailedCount == 1 && rejectedBatch.QueuedCount == 0, "Eligibility rejection removes one queued message exactly once");
await Seed("early", TextMessageStatus.Sending);
bool retryEarly = false;
try { await TextMessageDeliveryEvents.ApplyAsync(new TextMessageWebhookRequest { MessageID = "early", ProviderMessageID = "early-provider", EventID = "early", EventAtUtc = eventTime, Status = "TEXT_DELIVERED" }, null!, db); }
catch (InvalidOperationException) { retryEarly = true; }
Check(retryEarly && (await DbCRUD<TextMessageDb>.ReadConsistentAsync("early", null!, db)).Status == TextMessageStatus.Sending, "Callback before dispatch completion retries without altering accounting");
var click = new TextMessageClickDb { ClickID = smsID + ":same-click", MessageID = smsID, VisitorID = "browser" };
Check(await DbCRUD<TextMessageClickDb>.TryCreateAsync(click, null!, db) && !await DbCRUD<TextMessageClickDb>.TryCreateAsync(click, null!, db), "Landing event retries insert exactly one click");
foreach (var index in Enumerable.Range(0, 6))
    await db.PutItemAsync("TextMessage", Document.FromJson(JsonConvert.SerializeObject(new TextMessageDb
    {
        MessageID = "page-" + index, AccountID = "page-org", AccountScopeKey = TextMessageStore.Scope(null!, "page-org"),
        CreateDate = eventTime.AddMinutes(index), Status = index % 2 == 0 ? TextMessageStatus.Sent : TextMessageStatus.Failed
    })).ToAttributeMap());
var pageRequest = new GetTextMessagesRequest { Limit = 2, Status = TextMessageStatus.Sent };
var firstPage = await TextMessageStore.ReadPageAsync("page-org", pageRequest, null!, db);
Check(firstPage.Messages.Count == 2 && firstPage.Messages[0].MessageID == "page-4" && firstPage.Messages[1].MessageID == "page-2", "Indexed history fills filtered pages in descending date order");
pageRequest.NextToken = firstPage.NextToken;
var secondPage = await TextMessageStore.ReadPageAsync("page-org", pageRequest, null!, db);
Check(secondPage.Messages.Count == 1 && secondPage.Messages[0].MessageID == "page-0" && secondPage.NextToken == "", "History cursor continues without duplicate or skipped matching rows");
bool foreignCursor = false;
try { await TextMessageStore.ReadPageAsync("other-account", pageRequest, null!, db); }
catch (ResponseStatusException) { foreignCursor = true; }
Check(foreignCursor, "History cursor cannot switch tenant scope");
var largeBatch = new TextMessageBatchDb { BatchID = "large-bulk", AccountID = "org",
    RequestedCount = 205, QueuedCount = 205, Status = TextMessageStatus.Queued };
var largeMessages = Enumerable.Range(0, 205).Select(i => new TextMessageDb {
    MessageID = "bulk-" + i, BatchID = largeBatch.BatchID, AccountID = "org",
    AccountScopeKey = "none", Status = TextMessageStatus.Queued, Body = "hello" }).ToList();
await TextMessageBulkStore.CreateAsync(largeBatch, largeMessages, db);
Check(await TextMessageBulkStore.IsReadyAsync(largeBatch.BatchID, db), "205-recipient batch activates after chunked persistence");
Check((await DbCRUD<TextMessageDb>.ReadConsistentAsync("bulk-204", null!, db)).BatchID == largeBatch.BatchID,
    "last recipient beyond 99 retains the same batch");
await Balance(2);
Check(await Claim("bulk-204"), "recipient beyond 99 can dispatch normally");
var interruptedBatch = new TextMessageBatchDb { BatchID = "interrupted-bulk", AccountID = "org",
    RequestedCount = 10, QueuedCount = 10, Status = TextMessageStatus.Queued };
var interruptedMessages = Enumerable.Range(0, 10).Select(i => new TextMessageDb {
    MessageID = i == 9 ? "bulk-0" : "interrupted-" + i, BatchID = interruptedBatch.BatchID,
    AccountID = "org", AccountScopeKey = "none", Status = TextMessageStatus.Queued, Body = "hello" }).ToList();
bool intakeFailed = false;
try { await TextMessageBulkStore.CreateAsync(interruptedBatch, interruptedMessages, db); }
catch (TransactionCanceledException) { intakeFailed = true; }
Check(intakeFailed && !await TextMessageBulkStore.IsReadyAsync(interruptedBatch.BatchID, db),
    "failure after the first chunk leaves the whole batch blocked");
await Balance(2);
Check(!await Claim("interrupted-0") && await Remaining() == 2,
    "partially persisted batch cannot dispatch or consume credits");
Check(!await TextMessageBulkStore.IsReadyAsync("missing-batch", db), "missing batch is not dispatchable");
Console.WriteLine($"All {checks} checks passed.");

sealed class BrokerTestContext : Amazon.Lambda.Core.ILambdaContext
{
    public string AwsRequestId => "local-test";
    public Amazon.Lambda.Core.IClientContext ClientContext => null!;
    public string FunctionName => "local-test";
    public string FunctionVersion => "1";
    public Amazon.Lambda.Core.ICognitoIdentity Identity => null!;
    public string InvokedFunctionArn => "arn:aws:lambda:us-east-1:000000000000:function:local-test:gany_dev";
    public Amazon.Lambda.Core.ILambdaLogger Logger { get; } = new BrokerTestLogger();
    public string LogGroupName => "local-test";
    public string LogStreamName => "local-test";
    public int MemoryLimitInMB => 128;
    public TimeSpan RemainingTime => TimeSpan.FromMinutes(1);
}
sealed class BrokerTestLogger : Amazon.Lambda.Core.ILambdaLogger
{
    public void Log(string message) { }
    public void LogLine(string message) { }
}
