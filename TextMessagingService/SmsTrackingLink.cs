using System;
using ScanPay.Utility.Model.AWS;
using Amazon.Lambda.Core;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService;

public static class SmsTrackingLink
{
    // Encode canonical GUID bytes (not Guid.ToByteArray's mixed-endian layout).
    // All 128 bits are retained, so there are no token collisions or new indexes.
    public static string CompactId(string messageID)
    {
        if (!Guid.TryParseExact(messageID, "D", out var id))
            throw ResponseStatusFactory.BadRequest("Invalid SMS message identity.");
        return Convert.ToBase64String(Convert.FromHexString(id.ToString("N")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string Build(SmsRuntimeSettings settings, string messageID, ILambdaContext? context = null)
    {
        var baseUrl = settings.TrackingBaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment) || !string.IsNullOrEmpty(url.UserInfo))
            throw ResponseStatusFactory.Failed("SMS tracking must use an HTTPS redirect route.");
        if (settings.TrackingLinkFormat == "compact_guid")
        {
            if (url.Host != "tinyurl.gogiveanywhere.com" || !url.IsDefaultPort ||
                (url.AbsolutePath != "/s/d" && url.AbsolutePath != "/s/p"))
                throw ResponseStatusFactory.Failed("Invalid branded SMS redirect route.");
            if (context != null && url.AbsolutePath != (AWSBaseClass.GetAlias(context) switch
                { "dev" => "/s/d", "prod" => "/s/p", _ => "" }))
                throw ResponseStatusFactory.Failed("SMS redirect route belongs to another environment.");
            return baseUrl + "/" + CompactId(messageID);
        }
        if (settings.TrackingLinkFormat != "guid")
            throw ResponseStatusFactory.Failed("Unknown SMS tracking link format.");
        return baseUrl + "/" + messageID;
    }
}
