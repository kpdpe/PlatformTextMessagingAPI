using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using ServiceStack.DataAnnotations;
using System;

namespace ScanPay.TextMessagingService
{
    [Alias("TextMessageCampaign")]
    public class TextMessageCampaignDb
    {
        [PrimaryKey] public string TextMessageCampaignID { get; set; } = "";
        public string AccountScopeKey { get; set; } = "";
        public string AccountID { get; set; } = "";
        public string ResourceID { get; set; } = "";
        public string ResourceType { get; set; } = "campaign";
        public string DestinationUrl { get; set; } = "";
        public DateTime CreateDate { get; set; } = DateTime.UtcNow;
    }

    [Alias("TextMessageClick")]
    public class TextMessageClickDb
    {
        [PrimaryKey] public string ClickID { get; set; } = "";
        public string MessageID { get; set; } = "";
        public string CampaignScopeKey { get; set; } = "";
        public string AccountScopeKey { get; set; } = "";
        public string BatchID { get; set; } = "";
        public string VisitorID { get; set; } = "";
        public DateTime CreateDate { get; set; } = DateTime.UtcNow;
    }

    public class TextMessageClickRequest : LambdaRequest
    {
        [JsonProperty("sms_message_id")] public string MessageID { get; set; } = "";
        [JsonProperty("click_id")] public string ClickID { get; set; } = "";
        [JsonProperty("visitor_id")] public string VisitorID { get; set; } = "";
    }

    public class TextMessageAnalyticsRequest : TextMessagingAccountRequest
    {
        [JsonProperty("text_message_campaign_id")] public string TextMessageCampaignID { get; set; } = "";
        [JsonProperty("batch_id")] public string BatchID { get; set; } = "";
        [JsonProperty("from_utc")] public DateTime? FromUtc { get; set; }
        [JsonProperty("to_utc")] public DateTime? ToUtc { get; set; }

        public static TextMessageAnalyticsRequest FromQuery(JObject query)
        {
            try
            {
                return query.ToObject<TextMessageAnalyticsRequest>(JsonSerializer.Create(
                    new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc })) ?? new TextMessageAnalyticsRequest();
            }
            catch (JsonException)
            {
                throw ResponseStatusException.ResponseStatusFactory.BadRequest("Invalid SMS analytics query parameters.");
            }
        }
    }
}
