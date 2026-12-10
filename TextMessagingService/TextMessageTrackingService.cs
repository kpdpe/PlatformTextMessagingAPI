using Amazon.Lambda.Core;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using ScanPay.Utility.Model.AWS;
using System;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public static class TextMessageTrackingService
    {
        public const string DonationLinkPlaceholder = "{{donation_link}}";
        public static bool SupportsResource(string resourceType) => resourceType is "campaign" or "offering";

        public static string DonationDestination(SmsRuntimeSettings settings, string accountID, string resourceID, string resourceType)
        {
            if (!SupportsResource(resourceType)) throw ResponseStatusFactory.BadRequest("Unsupported SMS tracking resource.");
            var template = resourceType == "offering" ? settings.GeneralFundUrlTemplate : settings.DonationUrlTemplate;
            var resourcePlaceholder = resourceType == "offering" ? "{offering_id}" : "{campaign_id}";
            if (!template.Contains(resourcePlaceholder, StringComparison.Ordinal) ||
                (resourceType == "offering" && !template.Contains("{account_id}", StringComparison.Ordinal)))
                throw ResponseStatusFactory.Failed("The SMS donation URL template is not configured for this resource.");
            return template.Replace(resourcePlaceholder, Uri.EscapeDataString(resourceID))
                .Replace("{account_id}", Uri.EscapeDataString(accountID));
        }

        public static bool ShouldAutoTrack(SendTextMessageRequest request, ILambdaContext? context = null) =>
            SmsRuntimeSettings.Read(context).AutoTrackingEnabled &&
            SupportsResource(request.ResourceType) && !string.IsNullOrWhiteSpace(request.ResourceID);

        public static async Task PrepareAsync(string accountID, SendTextMessageRequest request, ILambdaContext context, bool previewOnly = false)
        {
            var settings = SmsRuntimeSettings.Read(context);
            if (ShouldAutoTrack(request, context))
            {
                if (string.IsNullOrWhiteSpace(request.DestinationUrl))
                {
                    request.DestinationUrl = DonationDestination(settings, accountID, request.ResourceID, request.ResourceType);
                }
                if (string.IsNullOrWhiteSpace(request.TextMessageCampaignID)) request.TextMessageCampaignID = Guid.NewGuid().ToString("D");
            }
            if (string.IsNullOrWhiteSpace(request.DestinationUrl) && string.IsNullOrWhiteSpace(request.TextMessageCampaignID)) return;
            if (!Guid.TryParseExact(request.TextMessageCampaignID, "D", out var campaignID))
                throw ResponseStatusFactory.BadRequest("Tracked sends require a text_message_campaign_id GUID. Reuse it across dispatch batches.");
            if (string.IsNullOrWhiteSpace(request.ResourceID) || !SupportsResource(request.ResourceType))
                throw ResponseStatusFactory.BadRequest("Tracked sends require a campaign or offering resource_id.");
            if (!Uri.TryCreate(request.DestinationUrl, UriKind.Absolute, out var destination) || destination.Scheme != "https" || !string.IsNullOrEmpty(destination.UserInfo))
                throw ResponseStatusFactory.BadRequest("destination_url must be an HTTPS URL.");
            // A configured first-party allowlist prevents using the public redirect as an open redirect.
            var allowedHosts = settings.AllowedHosts;
            if (!Array.Exists(allowedHosts, host => host.Equals(destination.Host, StringComparison.OrdinalIgnoreCase)))
                throw ResponseStatusFactory.BadRequest("destination_url host is not enabled for SMS tracking.");
            var owner = request.ResourceType == "offering"
                ? (await DbCRUD<OfferingDb>.ReadAsync(request.ResourceID, context))?.AccountID
                : (await DbCRUD<CampaignDb>.ReadAsync(request.ResourceID, context))?.AccountID;
            if (owner == null || owner != accountID)
                throw ResponseStatusFactory.BadRequest("The giving resource does not belong to this organization.");
            request.TextMessageCampaignID = campaignID.ToString();
            var campaign = new TextMessageCampaignDb
            {
                TextMessageCampaignID = request.TextMessageCampaignID, AccountID = accountID,
                AccountScopeKey = TextMessageStore.Scope(context, accountID), ResourceID = request.ResourceID,
                ResourceType = request.ResourceType, DestinationUrl = destination.ToString()
            };
            if (previewOnly || !await DbCRUD<TextMessageCampaignDb>.TryCreateAsync(campaign, context))
            {
                var saved = await DbCRUD<TextMessageCampaignDb>.ReadConsistentAsync(campaign.TextMessageCampaignID, context);
                if (saved != null && (saved.AccountScopeKey != campaign.AccountScopeKey || saved.ResourceID != campaign.ResourceID || saved.ResourceType != campaign.ResourceType || saved.DestinationUrl != campaign.DestinationUrl))
                    throw ResponseStatusFactory.BadRequest("SMS campaign identity is already bound to a different organization or destination.");
            }
        }

        public static string BuildBody(string body, string messageID, string campaignID, string destination = "", ILambdaContext? context = null)
        {
            if (string.IsNullOrWhiteSpace(campaignID))
            {
                if (body.Contains(DonationLinkPlaceholder, StringComparison.Ordinal))
                    throw ResponseStatusFactory.BadRequest("A donation_link placeholder requires a supported tracked campaign.");
                return body;
            }
            var link = SmsTrackingLink.Build(SmsRuntimeSettings.Read(context), messageID, context);
            // Explicit destination occurrences and placeholders represent the same CTA.
            var resolved = body;
            if (Uri.TryCreate(destination, UriKind.Absolute, out var destinationUri))
                resolved = System.Text.RegularExpressions.Regex.Replace(resolved,
                    "https://[^\\s<>\"']+", match =>
                    {
                        // Sentence punctuation is not part of the link. Never replace a
                        // prefix of a different URL (for example /give versus /give-more).
                        var candidate = match.Value;
                        while (candidate.Length > 0)
                        {
                            if (Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri) && candidateUri.AbsoluteUri == destinationUri.AbsoluteUri)
                                return DonationLinkPlaceholder + match.Value[candidate.Length..];
                            if (!".,!;:)".Contains(candidate[^1])) break;
                            candidate = candidate[..^1];
                        }
                        return match.Value;
                    });
            if (resolved.Contains(DonationLinkPlaceholder, StringComparison.Ordinal))
            {
                if (resolved.Split(DonationLinkPlaceholder).Length != 2)
                    throw ResponseStatusFactory.BadRequest("Use only one donation link per message.");
                return resolved.Replace(DonationLinkPlaceholder, link);
            }
            return body.TrimEnd() + "\n" + link;
        }

        public static async Task SaveLinkAsync(TextMessageDb message, ILambdaContext context)
        {
            if (string.IsNullOrWhiteSpace(message.TextMessageCampaignID)) return;
            var link = new TextMessageLinkDb
            {
                MessageID = message.MessageID, AccountID = message.AccountID, AppName = message.AppName,
                Runway = message.Runway, TextMessageCampaignID = message.TextMessageCampaignID,
                CampaignScopeKey = message.CampaignScopeKey, BatchID = message.BatchID,
                ResourceID = message.ResourceID, ResourceType = message.ResourceType,
                DestinationUrl = message.DestinationUrl, CreateDate = message.CreateDate
            };
            await DbCRUD<TextMessageLinkDb>.TryCreateAsync(link, context);
        }

        public static async Task<TextMessageLinkDb> GetLinkAsync(string messageID, ILambdaContext context)
        {
            if (!Guid.TryParseExact(messageID, "D", out var id)) throw ResponseStatusFactory.BadRequest("Invalid SMS link.");
            var link = await DbCRUD<TextMessageLinkDb>.ReadAsync(id.ToString(), context);
            if (link == null || link.AppName != AWSBaseClass.GetAliasApp(context) || link.Runway != AWSBaseClass.GetAlias(context))
                throw ResponseStatusFactory.NotFound("SMS link was not found.");
            // A failed enqueue can leave an unused link, but it must not generate engagement.
            var message = await DbCRUD<TextMessageDb>.ReadAsync(link.MessageID, context);
            if (message == null || !message.SentAtUtc.HasValue)
                throw ResponseStatusFactory.NotFound("SMS link is not active.");
            return link;
        }

        public static async Task RecordClickAsync(TextMessageClickRequest request, ILambdaContext context)
        {
            if (!Guid.TryParseExact(request.ClickID, "D", out var clickID) || !Guid.TryParseExact(request.VisitorID, "D", out var visitorID))
                throw ResponseStatusFactory.BadRequest("click_id and visitor_id must be GUIDs.");
            var link = await GetLinkAsync(request.MessageID, context);
            await DbCRUD<TextMessageClickDb>.TryCreateAsync(new TextMessageClickDb
            {
                ClickID = link.MessageID + ":" + clickID, MessageID = link.MessageID,
                CampaignScopeKey = link.CampaignScopeKey, AccountScopeKey = TextMessageStore.Scope(context, link.AccountID),
                BatchID = link.BatchID, VisitorID = visitorID.ToString()
            }, context);
        }
    }
}
