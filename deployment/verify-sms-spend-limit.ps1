param([string]$AwsProfile = 'default')
$ErrorActionPreference = 'Stop'
# Account-wide SMS budget approved on 2026-11-02. Keep explicit even if AWS
# later increases the approved maximum; never silently increase spending.
$expectedMonthlyLimit = 50
$region = 'us-east-1'
$output = & aws pinpoint-sms-voice-v2 describe-spend-limits --region $region --profile $AwsProfile --output json --no-cli-pager
if ($LASTEXITCODE -ne 0) { throw 'Unable to verify the AWS SMS spending limit.' }
$limits = $output | ConvertFrom-Json
$smsLimits = @($limits.SpendLimits | Where-Object Name -eq 'TEXT_MESSAGE_MONTHLY_SPEND_LIMIT')
if ($smsLimits.Count -ne 1) { throw 'AWS did not return exactly one SMS spending limit.' }
$limit = $smsLimits[0]
if ($limit.EnforcedLimit -ne $expectedMonthlyLimit -or $limit.MaxLimit -lt $expectedMonthlyLimit) {
    throw "SMS spending-limit drift: expected USD $expectedMonthlyLimit/month in $region, found enforced=$($limit.EnforcedLimit), maximum=$($limit.MaxLimit). Review the account configuration before releasing."
}
Write-Output "Verified AWS SMS enforced spending limit: USD $expectedMonthlyLimit/month in $region."
