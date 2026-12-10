using ScanPay.Payment.PaymentService;
using ScanPay.Payment.Model;
using ScanPay.Utility.Model;

LambdaEnvironment.SetEnvironmentVariables(new EnvironmentVariables(new Dictionary<string,string> {
    ["ENABLE_TIME_SPENT_LOGGING"]="false", ["ENABLE_METRICS"]="false", ["ENABLE_CRITICAL_EVENT_PUBLISH"]="false" }));
foreach (var info in new[] {
    new PaymentInfo { SmsMessageID="not-a-guid" },
    new PaymentInfo { SmsMessageID="11111111-2222-4333-8444-555555555555", SocialPostID="conflicting-source" }
}) {
    try {
        await new GiveOffering("org", "fund", info, "", null).GetPaymentAsync("charge_card");
        throw new Exception("Expected invalid attribution to be rejected before payment processing.");
    } catch (ResponseStatusException ex) when (ex.ResponseStatus?.Status == 400) {
        Console.WriteLine("PASS General Fund rejects invalid/competing attribution before payment processing");
    }
}
Console.WriteLine("All 2 General Fund pre-payment checks passed.");
