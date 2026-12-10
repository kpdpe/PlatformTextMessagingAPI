using Newtonsoft.Json;
using ScanPay.DataModel.Model;
using ScanPay.Utility.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService;

public sealed class SmsInsightsRequest : TextMessageAnalyticsRequest
{
    [JsonProperty("message_id")] public string MessageID { get; set; } = "";
    [JsonProperty("outcome_before_utc")] public DateTime? OutcomeBeforeUtc { get; set; }
    [JsonProperty("view")] public string View { get; set; } = "summary";
    [JsonProperty("limit")] public int Limit { get; set; } = 50;
    [JsonProperty("next_token")] public string NextToken { get; set; } = "";

    public void Validate(DateTime now)
    {
        if (View != "summary" && View != "messages") throw ResponseStatusFactory.BadRequest("view must be summary or messages.");
        if (Limit < 1 || Limit > 100) throw ResponseStatusFactory.BadRequest("limit must be between 1 and 100.");
        if (!string.IsNullOrEmpty(MessageID) && (FromUtc.HasValue || ToUtc.HasValue || !string.IsNullOrEmpty(BatchID) || !string.IsNullOrEmpty(TextMessageCampaignID) || !string.IsNullOrEmpty(NextToken)))
            throw ResponseStatusFactory.BadRequest("message_id cannot be combined with cohort filters or pagination.");
        if (string.IsNullOrEmpty(MessageID) && (!FromUtc.HasValue || !ToUtc.HasValue || FromUtc >= ToUtc || ToUtc - FromUtc > TimeSpan.FromDays(90)))
            throw ResponseStatusFactory.BadRequest("Cohort reports require from_utc < to_utc, at most 90 days apart.");
        if (FromUtc.HasValue && FromUtc > now || ToUtc.HasValue && ToUtc > now)
            throw ResponseStatusFactory.BadRequest("Send dates cannot be in the future.");
        OutcomeBeforeUtc ??= now;
        if (OutcomeBeforeUtc > now || OutcomeBeforeUtc < DateTime.UnixEpoch || ToUtc.HasValue && OutcomeBeforeUtc < ToUtc)
            throw ResponseStatusFactory.BadRequest("outcome_before_utc must be at or after to_utc and no later than now.");
        if (View == "summary" && !string.IsNullOrEmpty(NextToken)) throw ResponseStatusFactory.BadRequest("Pagination requires view=messages.");
    }
}

public static class SmsInsights
{
    public static bool IsTracked(TextMessageDb message) =>
        !string.IsNullOrWhiteSpace(message.TextMessageCampaignID) && !string.IsNullOrWhiteSpace(message.DestinationUrl);

    public static bool OwnsMessage(TextMessageDb message, string account, string scope) =>
        message.AccountID == account && message.AccountScopeKey == scope &&
        message.AppName + ":" + message.Runway + ":" + message.AccountID == scope;

    public static object Rate(int numerator, int denominator) => new
    {
        numerator, denominator,
        percentage = denominator == 0 ? (decimal?)null : Math.Round(100m * numerator / denominator, 2)
    };

    // Aggregate only after the caller has selected one tenant/environment. This method also
    // verifies tenant keys on events; an index hit alone is never proof of authorization.
    public static object Report(string account, string scope, IEnumerable<TextMessageDb> messages,
        IEnumerable<TextMessageClickDb> clicks, IEnumerable<TransactionAmountDb> transactions,
        DateTime cutoff, bool includeMessages = true)
    {
        var selected = messages.Where(m => OwnsMessage(m, account, scope)).ToList();
        var ids = selected.ToDictionary(m => m.MessageID);
        var visits = clicks.Where(c => c.AccountScopeKey == scope && ids.TryGetValue(c.MessageID, out var m) &&
                IsTracked(m) && m.SentAtUtc.HasValue && c.CreateDate >= m.SentAtUtc && c.CreateDate < cutoff)
            .GroupBy(c => c.ClickID).Select(g => g.First()).ToList();
        var paid = transactions.Where(t => t.PayeeAccountID == account && t.SmsAccountScopeKey == scope &&
                ids.ContainsKey(t.SmsMessageID) && FormatValue.EmptyValue(t.SocialPostID) && !string.IsNullOrWhiteSpace(t.TransactionID))
            .GroupBy(t => t.TransactionID).Select(g => g.OrderByDescending(t => t.LastUpdate).First())
            .Where(t => t.StatusState == "success" && IsTracked(ids[t.SmsMessageID]) &&
                ids[t.SmsMessageID].SentAtUtc.HasValue && t.CreateDate >= ids[t.SmsMessageID].SentAtUtc && t.CreateDate < cutoff).ToList();
        var accepted = selected.Where(m => m.SentAtUtc.HasValue && m.SentAtUtc < cutoff).ToList();
        var tracked = accepted.Where(IsTracked).ToList();
        var clicked = visits.Select(c => c.MessageID).ToHashSet();
        var converted = paid.Select(t => t.SmsMessageID).ToHashSet();
        var firstClick = visits.GroupBy(c => c.MessageID).ToDictionary(g => g.Key, g => g.Min(c => c.CreateDate));
        var clickConverted = paid.Where(t => firstClick.TryGetValue(t.SmsMessageID, out var date) && t.CreateDate >= date)
            .Select(t => t.SmsMessageID).Distinct().Count();
        var clicksByMessage = visits.ToLookup(c => c.MessageID);
        var paidByMessage = paid.ToLookup(t => t.SmsMessageID);
        return new
        {
            provider_accepted = accepted.Count,
            delivered = accepted.Count(m => m.Status == "delivered"),
            tracked_accepted = tracked.Count, untracked_accepted = accepted.Count - tracked.Count,
            tracking_coverage = Rate(tracked.Count, accepted.Count),
            landing_events = visits.Count, unique_browser_visitors = visits.Select(c => c.VisitorID).Distinct().Count(),
            messages_with_landing = clicked.Count, messages_with_donation = converted.Count,
            donations = paid.Count, amount_raised_by_currency = Amounts(paid),
            click_through_rate = Rate(clicked.Count, tracked.Count),
            message_conversion_rate = Rate(converted.Count, tracked.Count),
            click_to_conversion_rate = Rate(clickConverted, clicked.Count),
            messages = includeMessages ? selected.Select(m => (object)new
            {
                message_id = m.MessageID, text_message_campaign_id = m.TextMessageCampaignID, batch_id = m.BatchID,
                resource_id = m.ResourceID, delivery_status = m.Status, sent_at_utc = m.SentAtUtc,
                tracking_status = IsTracked(m) ? "tracked" : "untracked",
                tracking_reason = IsTracked(m) ? null : "no_tracking_metadata",
                landing_events = IsTracked(m) ? (int?)clicksByMessage[m.MessageID].Count() : null,
                unique_browser_visitors = IsTracked(m) ? (int?)clicksByMessage[m.MessageID].Select(c => c.VisitorID).Distinct().Count() : null,
                clicked = IsTracked(m) ? (bool?)clicked.Contains(m.MessageID) : null,
                converted = IsTracked(m) ? (bool?)converted.Contains(m.MessageID) : null,
                donations = IsTracked(m) ? (int?)paidByMessage[m.MessageID].Count() : null,
                amount_raised_by_currency = IsTracked(m) ? Amounts(paidByMessage[m.MessageID]) : null
            }).ToArray() : null
        };
    }

    private static Dictionary<string, decimal> Amounts(IEnumerable<TransactionAmountDb> paid) => paid
        .GroupBy(t => string.IsNullOrWhiteSpace(t.Currency) ? "unknown" : t.Currency.ToLowerInvariant())
        .ToDictionary(g => g.Key, g => g.Sum(t => t.SmsDonationAmount));
}
