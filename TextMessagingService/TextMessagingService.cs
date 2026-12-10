using ScanPay.CRM.Model;
using Amazon.Lambda.Core;
using ScanPay.Account.Model;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using ScanPay.Utility.Model.AWS;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public class TextMessagingService
    {
        private readonly ITextMessageProvider _provider;
        private readonly TextMessagingConsentService _consentService;

        public TextMessagingService()
            : this(
                new NotConfiguredTextMessageProvider(),
                new TextMessagingConsentService())
        {
        }

        public TextMessagingService(
            ITextMessageProvider provider,
            TextMessagingConsentService consentService)
        {
            _provider =
                provider
                ?? throw new ArgumentNullException(
                    nameof(provider));

            _consentService =
                consentService
                ?? throw new ArgumentNullException(
                    nameof(consentService));
        }

        public async Task<TextMessageDb> SendTextMessageAsync(
            string accountID,
            SendTextMessageRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            return await SendTextMessageAsync(
                accountID,
                request,
                context,
                DefaultValue.EMPTY_STRING);
        }

        // Internal event processors supply a stable occurrence key; HTTP callers cannot set it.
        public Task<TextMessageDb> SendTriggeredTextMessageAsync(string accountID,
            SendTextMessageRequest request, string occurrenceKey, ILambdaContext context)
        {
            if (string.IsNullOrWhiteSpace(occurrenceKey)) throw new ArgumentException("An occurrence key is required.");
            return SendTextMessageAsync(accountID, request, context, "", occurrenceKey);
        }

        private async Task<TextMessageDb> SendTextMessageAsync(
            string accountID,
            SendTextMessageRequest request,
            ILambdaContext context,
            string batchID,
            string? occurrenceKey = null)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            ValidateSendRequest(
                accountID,
                request);

            await _consentService.EnsureCanSendAsync(
                accountID,
                request,
                context);

            if (!_provider.IsConfigured)
            {
                throw ResponseStatusFactory.BadRequest(
                    "Text messaging provider is not configured.");
            }

            _ = TextMessageQueue.GetQueueUrl(context);
            string? triggerID = null;
            if (occurrenceKey != null)
            {
                triggerID = TriggerMessageID(TextMessageStore.Scope(context, accountID), occurrenceKey,
                    PhoneNumberNormalizer.ToE164(request.ToPhoneNumber, request.CountryCode));
                // Preserve the old outbox identity across enabling/disabling automatic
                // tracking. Tracked links themselves must use GUIDs for payment validation.
                var previous = await DbCRUD<TextMessageDb>.ReadConsistentAsync(triggerID, context)
                    ?? await DbCRUD<TextMessageDb>.ReadConsistentAsync(SmsSendApi.StableGuid(triggerID), context);
                if (previous != null) return previous;
                if (string.IsNullOrWhiteSpace(request.TextMessageCampaignID) && TextMessageTrackingService.ShouldAutoTrack(request, context))
                    request.TextMessageCampaignID = SmsSendApi.StableGuid("outreach:" + triggerID);
            }
            await TextMessageTrackingService.PrepareAsync(accountID, request, context);
            var message =
                await CreateOutboundMessageAsync(
                    accountID,
                    request,
                    TextMessageStatus.Queued,
                    context,
                    batchID,
                    triggerID == null ? null : string.IsNullOrWhiteSpace(request.TextMessageCampaignID) ? triggerID : SmsSendApi.StableGuid(triggerID));

            if (occurrenceKey != null)
            {
                var existing = await DbCRUD<TextMessageDb>.ReadAsync(message.MessageID, context);
                if (existing != null) return existing;
            }

            await TextMessageDispatchStore.CheckAllowanceAsync(accountID, message.SegmentCount, context);
            await TextMessageTrackingService.SaveLinkAsync(message, context);
            if (occurrenceKey == null)
                await DbCRUD<TextMessageDb>.CreateAsync(message, context);
            else if (!await DbCRUD<TextMessageDb>.TryCreateAsync(message, context))
                return message; // Another invocation owns the same persisted outbox item.


            Logger.LogLine(
                $"Text message queued. " +
                $"messageID='{message.MessageID}', " +
                $"accountID='{accountID}', " +
                $"contactID='{request.ContactID}', " +
                $"phoneSuffix='{GetPhoneSuffix(request.ToPhoneNumber)}'",
                context);

            try
            {
                await TextMessageQueue.PublishAsync(message, context);
            }
            catch (Exception ex)
            {
                // The persisted queued row is an outbox. The scheduled dispatcher
                // recovers publication failures without asking callers to send again.
                Logger.Error("TextMessagingService::Publish", ex, context);
            }
            return message;
        }

        public async Task ProcessTextMessageAsync(string messageID, ILambdaContext context)
        {
            if (FormatValue.EmptyValue(messageID))
                throw ResponseStatusFactory.BadRequest("message_id is required.");
            var message = await DbCRUD<TextMessageDb>.ReadAsync(messageID, context);
            if (message == null)
                throw ResponseStatusFactory.NotFound("Queued text message was not found.");
            if (message.Runway != AWSBaseClass.GetAlias(context) || message.AppName != AWSBaseClass.GetAliasApp(context))
                throw new InvalidOperationException("Text message belongs to a different application or environment.");
            using (var client = DbCRUD<TextMessageDb>.DBClient(context))
                if (!await TextMessageBulkStore.IsReadyAsync(message.BatchID, client)) return;
            if (message.Status == TextMessageDispatchStore.Processing)
                throw new InvalidOperationException("Message dispatch outcome is uncertain; reconcile with the provider before retrying.");
            if (message.Status != TextMessageStatus.Queued && message.Status != TextMessageStatus.Scheduled)
            {
                await TextMessageDispatchStore.RefreshBatchAsync(message.BatchID, context);
                return;
            }
            if (message.Status == TextMessageStatus.Scheduled &&
                (!message.ScheduledAtUtc.HasValue || message.ScheduledAtUtc > DateTime.UtcNow))
                return;
            if (!_provider.IsConfigured)
                throw ResponseStatusFactory.BadRequest("Text messaging provider is not configured.");
            var request = new SendTextMessageRequest
            {
                AccountID = message.AccountID, ContactID = message.ContactID,
                ToPhoneNumber = message.ToPhoneNumber, FromPhoneNumber = message.FromPhoneNumber,
                Body = message.Body, CountryCode = message.CountryCode
            };
            try { await _consentService.EnsureCanSendAsync(message.AccountID, request, context); }
            catch (ResponseStatusException ex) when (ResponseStatusException.MapStatusCode(ex.ResponseStatus) == 400)
            {
                await TextMessageDispatchStore.RejectIneligibleAsync(message, context);
                return;
            }
            int credits = SmsCredits.Count(message.Body);
            var activity = await TextMessageDispatchStore.CheckAllowanceAsync(message.AccountID, credits, context);
            if (!await TextMessageDispatchStore.ClaimAsync(message, activity.ActivityID, credits, context))
                return;
            message.SegmentCount = credits;
            // After the atomic claim, transport errors remain in processing. Retrying
            // an SMS without a provider idempotency key could send it twice.
            var result = await _provider.SendAsync(message, context);
            bool success = result.IsSuccess && !string.Equals(result.Status, TextMessageStatus.Failed, StringComparison.OrdinalIgnoreCase);
            message.Provider = result.Provider;
            message.ProviderMessageID = result.ProviderMessageID;
            message.Status = success ? TextMessageStatus.Sent : TextMessageStatus.Failed;
            message.ErrorCode = result.ErrorCode;
            message.ErrorMessage = result.ErrorMessage;
            message.Cost = result.Cost;
            await TextMessageDispatchStore.CompleteAsync(message, activity.ActivityID, success, context);
        }

        public async Task<int> ProcessScheduledTextMessagesAsync(ILambdaContext context)
        {
            _ = TextMessageQueue.GetQueueUrl(context);
            var messages = new List<TextMessageDb>();
            await foreach (var pending in DbCRUD<TextMessageDb>.QueryAsync(TextMessageStore.Query("TextMessage", "DispatchScopeKey", TextMessageStore.Scope(context, "pending")), context))
                messages.Add(pending);
            int count = 0;
            foreach (var message in messages.Where(m =>
                m.Runway == AWSBaseClass.GetAlias(context) && m.AppName == AWSBaseClass.GetAliasApp(context) &&
                m.Direction == TextMessageDirection.Outbound &&
                ((m.Status == TextMessageStatus.Scheduled && m.ScheduledAtUtc.HasValue && m.ScheduledAtUtc <= DateTime.UtcNow) ||
                 (m.Status == TextMessageStatus.Queued && m.CreateDate <= DateTime.UtcNow.AddMinutes(-5)))))
            {
                using (var client = DbCRUD<TextMessageDb>.DBClient(context))
                    if (!await TextMessageBulkStore.IsReadyAsync(message.BatchID, client)) continue;
                await TextMessageQueue.PublishAsync(message, context);
                count++;
            }
            return count;
        }
        private async Task<RecipientAudience> ResolveBulkAudienceAsync(string accountID,
            SendBulkTextMessagesRequest request, ILambdaContext context)
        {
            if (request.Messages?.Count > 0) throw ResponseStatusFactory.BadRequest("Provide groups or messages, not both.");
            var audience = await CRMOperation.ResolveRecipientAudienceAsync(accountID, "sms", request.GroupType,
                request.GroupIDs, null, context, request.CountryCode);
            return await BulkTextMessagePreview.QualifyAsync(audience, recipient =>
                _consentService.AllowsDestinationAsync(accountID, recipient.Destination, request.CountryCode, context));
        }

        public async Task<BulkTextMessagePreview> PreviewBulkTextMessagesAsync(string accountID,
            SendBulkTextMessagesRequest request, ILambdaContext context)
        {
            if (request == null) throw ResponseStatusFactory.BadRequest("Request is required.");
            if (string.IsNullOrWhiteSpace(request.Body)) throw ResponseStatusFactory.BadRequest("body is required.");
            if (request.GroupIDs == null && !string.Equals(request.GroupType, "all", StringComparison.OrdinalIgnoreCase))
                throw ResponseStatusFactory.BadRequest("Preview requires group_type all or group_ids.");
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(accountID, context);
            var audience = await ResolveBulkAudienceAsync(accountID, request, context);
            var tracking = new SendTextMessageRequest {
                TextMessageCampaignID = request.TextMessageCampaignID, ResourceID = request.ResourceID,
                ResourceType = request.ResourceType, DestinationUrl = request.DestinationUrl
            };
            await TextMessageTrackingService.PrepareAsync(accountID, tracking, context, previewOnly: true);
            request.TextMessageCampaignID = tracking.TextMessageCampaignID;
            request.DestinationUrl = tracking.DestinationUrl;
            return BulkTextMessagePreview.Estimate(audience.Summary, request.Body, tracking.TextMessageCampaignID, tracking.DestinationUrl, context);
        }

        public async Task<object> PreviewTextMessageAsync(string accountID, SendTextMessageRequest request, ILambdaContext context)
        {
            if (string.IsNullOrWhiteSpace(request.Body)) throw ResponseStatusFactory.BadRequest("body is required.");
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(accountID, context);
            await TextMessageTrackingService.PrepareAsync(accountID, request, context, previewOnly: true);
            var body = TextMessageTrackingService.BuildBody(request.Body, "00000000-0000-0000-0000-000000000000", request.TextMessageCampaignID, request.DestinationUrl, context);
            return SmsSendApi.WithTracking(new { status = "success", code = 200, preview_only = true,
                body_preview = body, credits_per_recipient = SmsCredits.Count(body) }, request.TextMessageCampaignID, request.DestinationUrl);
        }

        public async Task<TextMessageBatchDb> SendBulkTextMessagesAsync(
            string accountID,
            SendBulkTextMessagesRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            RecipientSummary? summary = null;
            if (request == null) throw ResponseStatusFactory.BadRequest("Request is required.");
            if (request.ScheduledAtUtc.HasValue && request.ScheduledAtUtc <= DateTime.UtcNow)
                throw ResponseStatusFactory.BadRequest("scheduled_at_utc must be in the future.");
            if (request.GroupIDs != null || string.Equals(request.GroupType, "all", StringComparison.OrdinalIgnoreCase))
            {
                var audience = await ResolveBulkAudienceAsync(accountID, request, context);
                summary = audience.Summary;
                if (audience.Recipients.Count == 0)
                    throw ResponseStatusFactory.BadRequest(
                        "No eligible SMS recipients found for the selected audience. Use preview_only to review the recipient summary.");
                request.Messages = audience.Recipients.Select(r => new SendTextMessageRequest
                {
                    ContactID = r.Contact.DonorContactID, ToPhoneNumber = r.Destination,
                    CountryCode = request.CountryCode, FromPhoneNumber = request.FromPhoneNumber, Body = request.Body
                }).ToList();
            }

            if (request?.Messages == null ||
                request.Messages.Count == 0)
            {
                throw ResponseStatusFactory.BadRequest(
                    "messages is required.");
            }

            var tracking = new SendTextMessageRequest { TextMessageCampaignID = request.TextMessageCampaignID,
                ResourceID = request.ResourceID, ResourceType = request.ResourceType, DestinationUrl = request.DestinationUrl };
            if (!string.IsNullOrWhiteSpace(request.ResourceID) || !string.IsNullOrWhiteSpace(request.DestinationUrl))
                await TextMessageTrackingService.PrepareAsync(accountID, tracking, context);
            request.TextMessageCampaignID = tracking.TextMessageCampaignID;
            request.DestinationUrl = tracking.DestinationUrl;
            if (Guid.TryParseExact(request.TextMessageCampaignID, "D", out var campaignID))
                request.TextMessageCampaignID = campaignID.ToString();
            long totalCredits = 0;
            _ = TextMessageQueue.GetQueueUrl(context);
            if (!_provider.IsConfigured)
                throw ResponseStatusFactory.BadRequest("Text messaging provider is not configured.");
            foreach (var item in request.Messages)
            {
                ValidateSendRequest(accountID, item);
                try { _ = PhoneNumberNormalizer.ToE164(item.ToPhoneNumber, item.CountryCode); }
                catch (ArgumentException)
                {
                    throw ResponseStatusFactory.BadRequest($"Invalid to_phone_number for contact_id '{item.ContactID}'. Provide a valid number and country_code.");
                }
                await _consentService.EnsureCanSendAsync(accountID, item, context);
                if (string.IsNullOrWhiteSpace(item.TextMessageCampaignID))
                {
                    item.TextMessageCampaignID = request.TextMessageCampaignID;
                    item.ResourceID = request.ResourceID;
                    item.ResourceType = request.ResourceType;
                    item.DestinationUrl = request.DestinationUrl;
                }
                if (Guid.TryParseExact(item.TextMessageCampaignID, "D", out var itemCampaignID))
                    item.TextMessageCampaignID = itemCampaignID.ToString();
                if (item.TextMessageCampaignID != request.TextMessageCampaignID)
                    throw ResponseStatusFactory.BadRequest("All messages in a batch must use its SMS campaign.");
                await TextMessageTrackingService.PrepareAsync(accountID, item, context);
            }

            var batch =
                new TextMessageBatchDb
                {
                    BatchID =
                        FormatValue.NewID(),

                    AccountID =
                        accountID,

                    OwnerAccountID =
                        accountID,

                    AppName = AWSBaseClass.GetAliasApp(context), Runway = AWSBaseClass.GetAlias(context),
                    TextMessageCampaignID = request.TextMessageCampaignID,
                    QueuedCount = request.ScheduledAtUtc.HasValue ? 0 : request.Messages.Count,
                    ScheduledCount = request.ScheduledAtUtc.HasValue ? request.Messages.Count : 0,
                    ScheduledAtUtc = request.ScheduledAtUtc,
                    RecipientSummary = summary,

                    RequestedCount =
                        request.Messages.Count,

                    Status =
                        (request.ScheduledAtUtc.HasValue ? TextMessageStatus.Scheduled : TextMessageStatus.Queued),

                    CreateDate =
                        DefaultValue.UtcNow(),

                    LastUpdate =
                        DefaultValue.UtcNow()
                };

            var messages = new List<TextMessageDb>();
            foreach (var item in request.Messages)
            {
                var message = await CreateOutboundMessageAsync(accountID, item,
                    request.ScheduledAtUtc.HasValue ? TextMessageStatus.Scheduled : TextMessageStatus.Queued, context, batch.BatchID);
                message.ScheduledAtUtc = request.ScheduledAtUtc;
                messages.Add(message);
                totalCredits += message.SegmentCount;
            }
            await TextMessageDispatchStore.CheckAllowanceAsync(accountID, totalCredits, context);
            foreach (var message in messages) await TextMessageTrackingService.SaveLinkAsync(message, context);
            using (var client = DbCRUD<TextMessageDb>.DBClient(context))
                await TextMessageBulkStore.CreateAsync(batch, messages, client);
            foreach (var message in messages.Where(m => m.Status == TextMessageStatus.Queued))
            {
                try { await TextMessageQueue.PublishAsync(message, context); }
                catch (Exception ex) { Logger.Error("TextMessagingService::PublishBatch", ex, context); }
            }
            return batch;
        }

        public async Task<TextMessageDb> ScheduleTextMessageAsync(
            string accountID,
            ScheduleTextMessageRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            ValidateSendRequest(
                accountID,
                request);

            if (request.ScheduledAtUtc <= DefaultValue.UtcNow())
            {
                throw ResponseStatusFactory.BadRequest(
                    "scheduled_at_utc must be in the future.");

            }

            await _consentService.EnsureCanSendAsync(accountID, request, context);
            _ = TextMessageQueue.GetQueueUrl(context);
            await TextMessageTrackingService.PrepareAsync(accountID, request, context);
            var message =
                await CreateOutboundMessageAsync(
                    accountID,
                    request,
                    TextMessageStatus.Scheduled, context);

            message.ScheduledAtUtc =
                request.ScheduledAtUtc;

            await TextMessageDispatchStore.CheckAllowanceAsync(accountID, message.SegmentCount, context);
            await TextMessageTrackingService.SaveLinkAsync(message, context);
            await DbCRUD<TextMessageDb>.CreateAsync(message, context);

            return message;
        }

        public async Task<TextMessageDb> CancelTextMessageAsync(
            string accountID,
            CancelTextMessageRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            if (FormatValue.EmptyValue(request.MessageID))
            {
                throw ResponseStatusFactory.BadRequest(
                    "message_id is required.");
            }

            TextMessageDb message =
                await DbCRUD<TextMessageDb>.ReadAsync(
                    request.MessageID,
                    context);

            if (message == null)
            {
                throw ResponseStatusFactory.NotFound(
                    $"Text message({request.MessageID}) was not found.");
            }

            TextMessageStore.EnsureEnvironment(message, context);
            EnsureAccountOwnsMessage(
                accountID,
                message);

            if (!string.Equals(
                    message.Status,
                    TextMessageStatus.Scheduled,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw ResponseStatusFactory.BadRequest(
                    "Only scheduled text messages can be canceled.");
            }

            await TextMessageDispatchStore.CancelAsync(message, context);
            message.Status = TextMessageStatus.Canceled;
            return message;
        }

        public async Task<TextMessageDb> GetTextMessageAsync(
            string accountID,
            GetTextMessageRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            if (FormatValue.EmptyValue(request.MessageID))
            {
                throw ResponseStatusFactory.BadRequest(
                    "message_id is required.");
            }

            TextMessageDb message =
                await DbCRUD<TextMessageDb>.ReadAsync(
                    request.MessageID,
                    context);

            if (message == null)
            {
                throw ResponseStatusFactory.NotFound(
                    $"Text message({request.MessageID}) was not found.");
            }

            TextMessageStore.EnsureEnvironment(message, context);
            EnsureAccountOwnsMessage(
                accountID,
                message);

            return message;
        }

        public async Task<List<TextMessageDb>> GetTextMessagesAsync(
            string accountID,
            GetTextMessagesRequest request,
            ILambdaContext context)
        {
            // make sure we are using the organization account ID if this is a staff account
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(
                accountID,
                context);

            var page = await TextMessageStore.ReadPageAsync(accountID, request, context);
            request.NextToken = page.NextToken;
            return page.Messages;
        }

        public async Task<TextMessageBatchDb?> GetBatchAsync(string accountID, string batchID, ILambdaContext context)
        {
            if (string.IsNullOrWhiteSpace(batchID)) return null;
            accountID = await BaseAccount.ConvertStaffToOrganizationAsync(accountID, context);
            var batch = await DbCRUD<TextMessageBatchDb>.ReadAsync(batchID, context);
            if (batch == null || batch.AccountID != accountID) throw ResponseStatusFactory.NotFound("Batch was not found.");
            if (batch.AppName != AWSBaseClass.GetAliasApp(context) || batch.Runway != AWSBaseClass.GetAlias(context))
                throw ResponseStatusFactory.NotFound("Batch was not found.");
            return batch;
        }

        public Task<TextMessageDb> ProcessWebhookAsync(TextMessageWebhookRequest request, ILambdaContext context) =>
            throw ResponseStatusFactory.Forbidden("Legacy HTTP delivery callbacks are disabled. Use the trusted SNS delivery-event processor.");

        public static string TriggerMessageID(string scope, string occurrence, string phone)
        {
            var input = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { scope, occurrence, phone });
            return "sms-trigger-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        }

        private static async Task<TextMessageDb> CreateOutboundMessageAsync(
            string accountID,
            SendTextMessageRequest request,
            string status,
            ILambdaContext context,
            string batchID = "",
            string? messageID = null)
        {
            messageID ??= FormatValue.NewID();
            var finalBody = TextMessageTrackingService.BuildBody(request.Body, messageID, request.TextMessageCampaignID, request.DestinationUrl, context);
            return new TextMessageDb
            {
                AppName = AWSBaseClass.GetAliasApp(context),
                Runway = AWSBaseClass.GetAlias(context),
                MessageID = messageID,
                AccountScopeKey = TextMessageStore.Scope(context, accountID),
                BatchScopeKey = string.IsNullOrWhiteSpace(batchID) ? "none" : TextMessageStore.Scope(context, batchID),
                CampaignScopeKey = string.IsNullOrWhiteSpace(request.TextMessageCampaignID) ? "none" : TextMessageStore.Scope(context, request.TextMessageCampaignID),
                DispatchScopeKey = TextMessageStore.Scope(context, "pending"),
                ProviderScopeKey = "none",
                TextMessageCampaignID = request.TextMessageCampaignID,
                ResourceID = request.ResourceID, ResourceType = request.ResourceType, DestinationUrl = request.DestinationUrl,

                AccountID =
                    // make sure we are using the organization account ID if this is a staff account
                    await  BaseAccount.ConvertStaffToOrganizationAsync(
                    accountID,
                    context),

                OwnerAccountID = accountID,

                ContactID =
                    request.ContactID,

                BatchID =
                    batchID,

                ToPhoneNumber =
                    PhoneNumberNormalizer.ToE164(request.ToPhoneNumber, request.CountryCode),

                FromPhoneNumber =
                    request.FromPhoneNumber,

                Body = finalBody,

                CountryCode = request.CountryCode,
                SegmentCount = SmsCredits.Count(finalBody),

                Direction =
                    TextMessageDirection.Outbound,

                Status =
                    status,

                CreateDate =
                    DefaultValue.UtcNow(),

                LastUpdate =
                    DefaultValue.UtcNow()
            };
        }

        private static void ValidateSendRequest(
            string accountID,
            SendTextMessageRequest request)
        {
            if (FormatValue.EmptyValue(accountID))
            {
                throw ResponseStatusFactory.BadRequest(
                    "Account ID is required.");
            }

            if (request == null)
            {
                throw ResponseStatusFactory.BadRequest(
                    "Request is required.");
            }

            if (FormatValue.EmptyValue(request.ToPhoneNumber))
            {
                throw ResponseStatusFactory.BadRequest(
                    "to_phone_number is required.");
            }

            if (FormatValue.EmptyValue(request.Body))
            {
                throw ResponseStatusFactory.BadRequest(
                    "body is required.");
            }
        }

        private static void EnsureAccountOwnsMessage(
            string accountID,
            TextMessageDb message)
        {
            if (!string.Equals(
                    message.AccountID,
                    accountID,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw ResponseStatusFactory.BadRequest(
                    "Text message does not belong to this account.");
            }
        }

        private static string GetPhoneSuffix(
            string phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber))
            {
                return string.Empty;
            }

            string normalized =
                phoneNumber.Trim();

            return normalized.Length <= 4
                ? normalized
                : normalized[^4..];
        }
    }
}
