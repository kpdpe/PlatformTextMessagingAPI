using Amazon.Lambda.Core;
using ScanPay.Account.Model;
using ScanPay.DataModel.Model;
using ScanPay.Utility.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public class TextMessageAnalyticsService
    {
        public async Task<object> ReadAsync(TextMessageAnalyticsRequest request, ILambdaContext context)
        {
            var accountID = await BaseAccount.ConvertStaffToOrganizationAsync(request.AccountID, context);
            if (FormatValue.EmptyValue(accountID)) throw ResponseStatusFactory.BadRequest("Account is required.");
            if (request.FromUtc > request.ToUtc) throw ResponseStatusFactory.BadRequest("Invalid date range.");
            var messages = await TextMessageStore.ReadAllAsync(accountID, request.BatchID, request.TextMessageCampaignID, context);
            var scope = TextMessageStore.Scope(context, accountID);
            var clicks = new List<TextMessageClickDb>();
            await foreach (var click in DbCRUD<TextMessageClickDb>.QueryAsync(TextMessageStore.Query("TextMessageClick", "AccountScopeKey", scope), context))
                clicks.Add(click);
            var transactions = new List<TransactionAmountDb>();
            await foreach (var transaction in DbCRUD<TransactionAmountDb>.QueryAsync(TextMessageStore.Query("TransactionAmount", "SmsAccountScopeKey", scope), context))
                transactions.Add(transaction);
            return new { status = "success", code = 200,
                analytics = Aggregate(accountID, messages, clicks, transactions, request.FromUtc, request.ToUtc) };
        }

        // Date filters apply to each event's occurrence, not to the original send cohort.
        public static object Aggregate(string accountID, IEnumerable<TextMessageDb> messages,
            IEnumerable<TextMessageClickDb> clicks, IEnumerable<TransactionAmountDb> transactions,
            DateTime? from = null, DateTime? to = null)
        {
            bool InRange(DateTime date) => (!from.HasValue || date >= from) && (!to.HasValue || date < to);
            var allMessages = messages.Where(message => message.AccountID == accountID).ToList();
            var ids = allMessages.Select(message => message.MessageID).ToHashSet();
            var sends = allMessages.Where(message => InRange(message.CreateDate)).ToList();
            var visits = clicks.Where(click => ids.Contains(click.MessageID) && InRange(click.CreateDate))
                .GroupBy(click => click.ClickID).Select(group => group.First()).ToList();
            var paid = transactions.Where(transaction => transaction.PayeeAccountID == accountID && ids.Contains(transaction.SmsMessageID) && FormatValue.EmptyValue(transaction.SocialPostID))
                .GroupBy(transaction => transaction.TransactionID)
                .Select(group => group.OrderByDescending(transaction => transaction.LastUpdate).First())
                .Where(transaction => FormatValue.NotEmptyValue(transaction.TransactionID) && transaction.StatusState == "success" && InRange(transaction.CreateDate)).ToList();
            var amounts = paid.GroupBy(transaction => (transaction.Currency ?? "").ToLowerInvariant())
                .ToDictionary(group => group.Key, group => group.Sum(transaction => transaction.SmsDonationAmount));
            var costs = sends.Where(message => message.ActualCost.HasValue)
                .GroupBy(message => message.CostCurrency).ToDictionary(group => group.Key, group => group.Sum(message => message.ActualCost!.Value));
            int accepted = sends.Count(message => message.SentAtUtc.HasValue);
            int clickedMessages = visits.Select(click => click.MessageID).Distinct().Count();
            return new
            {
                requested = sends.Count,
                queued = sends.Count(message => message.Status == TextMessageStatus.Queued),
                scheduled = sends.Count(message => message.Status == TextMessageStatus.Scheduled),
                sending = sends.Count(message => message.Status == TextMessageStatus.Sending),
                provider_accepted = accepted,
                delivered = sends.Count(message => message.Status == TextMessageStatus.Delivered),
                failed = sends.Count(message => message.Status == TextMessageStatus.Failed),
                canceled = sends.Count(message => message.Status == TextMessageStatus.Canceled),
                failures_by_reason = sends.Where(message => message.Status == TextMessageStatus.Failed)
                    .GroupBy(message => message.ErrorCode ?? "unknown").ToDictionary(group => group.Key, group => group.Count()),
                estimated_segments = sends.Sum(message => message.SegmentCount),
                actual_cost_by_currency = costs, messages_with_known_cost = sends.Count(message => message.ActualCost.HasValue),
                landing_events = visits.Count, unique_visitors = visits.Select(click => click.VisitorID).Distinct().Count(),
                messages_with_landing = clickedMessages, donations = paid.Count,
                donors = paid.Select(transaction => FormatValue.NotEmptyValue(transaction.PayerAccountID) ? transaction.PayerAccountID : transaction.PayerEmail?.Trim().ToLowerInvariant())
                    .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Count(),
                amount_raised_by_currency = amounts,
                total_amount_raised = amounts.Count > 1 ? (decimal?)null : amounts.Values.Sum(),
                donation_conversion_rate = visits.Count == 0 ? 0 : Math.Round(100m * paid.Count / visits.Count, 2)
            };
        }
    }
}
