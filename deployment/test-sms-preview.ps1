#requires -Version 7.5
param([ValidateSet('dev','prod')][string]$Runway='dev')
$ErrorActionPreference='Stop'
. "$PSScriptRoot/test-sms-runtime.ps1"
$messages=(Invoke-SmsAws dynamodb scan @{TableName='TextMessage';ProjectionExpression='AccountID,AppName,Runway'}).Items
$account=($messages | Where-Object {$_.AppName.S -eq 'gany' -and $_.Runway.S -eq $Runway} | Select-Object -First 1).AccountID.S
if ([string]::IsNullOrWhiteSpace($account)) {throw 'No tagged account available for preview verification.'}
$scan=@{TableName='Campaign';ProjectionExpression='CampaignID,AccountID';FilterExpression='AccountID = :account';ExpressionAttributeValues=@{':account'=@{S=$account}};Limit=100}
$campaign=$null
do {
    $page=Invoke-SmsAws dynamodb scan $scan
    $campaign=$page.Items | Where-Object {![string]::IsNullOrWhiteSpace($_.CampaignID.S)} | Select-Object -First 1
    if ($campaign) {break}
    $scan.ExclusiveStartKey=$page.LastEvaluatedKey
} while ($page.LastEvaluatedKey.Count -gt 0)
if (!$campaign) {throw 'No existing owned campaign is available for preview verification.'}
# No recipient, no idempotency key, and preview_only=true: the preview branch reads
# ownership/configuration and estimates credits without creating or dispatching SMS.
$reply=Invoke-SmsTestLambda 'scanpay_send_text_message' "gany_$Runway" @{
    account_id=$account;preview_only=$true;resource_id=$campaign.CampaignID.S
    resource_type='campaign';body='Configuration preview {{donation_link}}'
}
$expected=Get-SmsPreviewLink $Runway
if ($reply.code -ne 200 -or $reply.preview_only -ne $true -or !$reply.body_preview.Contains($expected)) {
    throw "Tracked preview failed for $Runway; no SMS was requested."
}
$campaignGuid=[Guid]::Empty
if ($reply.tracking.status -ne 'tracked' -or ![Guid]::TryParse($reply.tracking.text_message_campaign_id,[ref]$campaignGuid)) {throw 'Preview did not generate an SMS campaign identity.'}
if ($reply.credits_per_recipient -lt 1) {throw 'Preview did not calculate SMS credits.'}
Write-Output "PASS $Runway automatic tracking preview, campaign ownership and segment calculation; credits=$($reply.credits_per_recipient). No SMS sent."
