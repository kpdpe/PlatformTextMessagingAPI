using Newtonsoft.Json;
using ScanPay.CRM.Model;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using System;
using System.Threading.Tasks;

namespace ScanPay.TextMessagingService
{
    // Endpoint-specific extension keeps the existing send operation contract intact.
    public class BulkTextMessageApiRequest : SendBulkTextMessagesRequest, ISmsApiRequest
    {
        [JsonProperty("preview_only")] public bool PreviewOnly { get; set; }
        [JsonProperty("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    }

    public class BulkTextMessagePreview
    {
        [JsonProperty("recipient_summary")] public RecipientSummary RecipientSummary { get; set; } = new();
        [JsonProperty("credits_per_recipient")] public int CreditsPerRecipient { get; set; }
        [JsonProperty("estimated_credits")] public long EstimatedCredits { get; set; }
        [JsonProperty("body_preview")] public string BodyPreview { get; set; } = "";
        [JsonProperty("text_message_campaign_id")] public string TextMessageCampaignID { get; set; } = "";
        [JsonProperty("tracking_status")] public string TrackingStatus { get; set; } = "untracked";

        public static async Task<RecipientAudience> QualifyAsync(RecipientAudience audience,
            Func<AudienceRecipient, Task<bool>> allowsDestination)
        {
            var qualified = new System.Collections.Generic.List<AudienceRecipient>();
            foreach (var recipient in audience.Recipients)
            {
                if (await allowsDestination(recipient)) qualified.Add(recipient);
                else audience.Summary.ExcludedContactCount++;
            }
            audience.Recipients = qualified;
            audience.Summary.EligibleRecipientCount = qualified.Count;
            return audience;
        }

        public static BulkTextMessagePreview Estimate(RecipientSummary summary, string body, string campaignID, string destination = "", Amazon.Lambda.Core.ILambdaContext? context = null)
        {
            // Bulk sends use a GUID message ID; use the same length when estimating the tracking link.
            var finalBody = TextMessageTrackingService.BuildBody(body, "00000000-0000-0000-0000-000000000000", campaignID, destination, context);
            int credits = SmsCredits.Count(finalBody);
            return new BulkTextMessagePreview { RecipientSummary = summary,
                BodyPreview = finalBody, TextMessageCampaignID = campaignID, TrackingStatus = string.IsNullOrWhiteSpace(campaignID) ? "untracked" : "tracked",
                CreditsPerRecipient = credits, EstimatedCredits = checked(summary.EligibleRecipientCount * credits) };
        }
    }
}
