using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ScanPay.Utility.Model;
using ScanPay.Utility.Model.AWS;
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService;

// One strongly consistent configuration snapshot per invocation. Never reuse a DEV
// configuration for PROD, and never log the AppSettings document or signing key.
public sealed class SmsRuntimeSettings
{
    [JsonProperty("text-messaging-pool")] public string PoolID { get; set; } = "";
    [JsonProperty("configuration-set")] public string ConfigurationSet { get; set; } = "";
    [JsonProperty("event-topic-arn")] public string EventTopicArn { get; set; } = "";
    [JsonProperty("auto-tracking-enabled")] public bool AutoTrackingEnabled { get; set; }
    [JsonProperty("tracking-base-url")] public string TrackingBaseUrl { get; set; } = "";
    [JsonProperty("tracking-link-format")] public string TrackingLinkFormat { get; set; } = "guid";
    [JsonProperty("tracking-allowed-hosts")] public string[] AllowedHosts { get; set; } = Array.Empty<string>();
    [JsonProperty("donation-url-template")] public string DonationUrlTemplate { get; set; } = "";
    [JsonProperty("general-fund-url-template")] public string GeneralFundUrlTemplate { get; set; } = "";
    [JsonProperty("insights-enabled")] public bool InsightsEnabled { get; set; }
    [JsonProperty("analytics-cursor-secret-arn")] public string CursorSecretArn { get; set; } = "";
    private static readonly ConditionalWeakTable<ILambdaContext, SmsRuntimeSettings> Snapshots = new();

    public static SmsRuntimeSettings Read(ILambdaContext? context)
    {
        // Null context is reserved for existing offline pure-function tests. Deployed
        // Lambda invocations always read AppConfig; environment flags cannot override it.
        if (context == null) return OfflineEnvironment();
        return Snapshots.GetValue(context, c =>
        {
            using var client = DbCRUD<AppConfigDb>.DBClient(c);
            var result = client.GetItemAsync(new GetItemRequest { TableName = "AppConfig", ConsistentRead = true,
                Key = new() { ["AppName"] = new(AWSBaseClass.GetAliasApp(c)), ["Environment"] = new(AWSBaseClass.GetAlias(c)) },
                ProjectionExpression = "AppSettings" }).GetAwaiter().GetResult();
            if (result.Item == null || !result.Item.TryGetValue("AppSettings", out var settings))
                throw ResponseStatusFactory.Failed("SMS AppConfig is missing for the invoked environment.");
            return Parse(settings.S);
        });
    }

    public static SmsRuntimeSettings Parse(string json)
    {
        try
        {
            var sms = JObject.Parse(json)["cloud_services"]?["aws"]?["sms"];
            if (sms is not JObject) throw new JsonSerializationException();
            var result = sms.ToObject<SmsRuntimeSettings>() ?? throw new JsonSerializationException();
            if (result.AllowedHosts == null) throw new JsonSerializationException();
            return result;
        }
        catch (JsonException) { throw ResponseStatusFactory.Failed("AppConfig cloud_services.aws.sms is missing or invalid."); }
    }

    public async Task<byte[]> ReadCursorKeyAsync()
    {
        if (string.IsNullOrWhiteSpace(CursorSecretArn)) throw ResponseStatusFactory.Failed("SMS analytics cursor secret reference is missing from AppConfig.");
        using var secrets = new AmazonSecretsManagerClient();
        var value = await secrets.GetSecretValueAsync(new GetSecretValueRequest { SecretId = CursorSecretArn });
        try
        {
            var bytes = Convert.FromBase64String(value.SecretString ?? "");
            if (bytes.Length >= 32) return bytes;
        }
        catch (FormatException) { }
        throw ResponseStatusFactory.Failed("SMS analytics cursor secret must contain at least 32 random bytes encoded as base64.");
    }

    private static SmsRuntimeSettings OfflineEnvironment() => new()
    {
        AutoTrackingEnabled = Environment.GetEnvironmentVariable("SMS_AUTO_TRACKING_ENABLED") == "true",
        TrackingBaseUrl = Environment.GetEnvironmentVariable("SMS_TRACKING_BASE_URL") ?? "",
        TrackingLinkFormat = Environment.GetEnvironmentVariable("SMS_TRACKING_LINK_FORMAT") ?? "guid",
        AllowedHosts = (Environment.GetEnvironmentVariable("SMS_TRACKING_ALLOWED_HOSTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        DonationUrlTemplate = Environment.GetEnvironmentVariable("SMS_DONATION_URL_TEMPLATE") ?? "",
        GeneralFundUrlTemplate = Environment.GetEnvironmentVariable("SMS_GENERAL_FUND_URL_TEMPLATE") ?? "",
        InsightsEnabled = Environment.GetEnvironmentVariable("SMS_INSIGHTS_ENABLED") == "true"
    };
}
