#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
. "$PSScriptRoot/migrate-sms-insights.ps1"
$specs=@(
    @('TextMessage','AccountSentAt-index','AccountScopeKey','AnalyticsSentAtUtc'),
    @('TextMessage','AccountScopeKey-index','AccountScopeKey','CreateDate'),
    @('TextMessage','BatchScopeKey-index','BatchScopeKey','CreateDate'),
    @('TextMessage','CampaignScopeKey-index','CampaignScopeKey','CreateDate'),
    @('TextMessage','DispatchScopeKey-index','DispatchScopeKey','CreateDate'),
    @('TextMessage','ProviderScopeKey-index','ProviderScopeKey','CreateDate'),
    @('TextMessageClick','MessageID-index','MessageID',''),
    @('TransactionAmount','SmsMessageID-index','SmsMessageID',''),
    @('TransactionAmount','SmsAccountScopeKey-index','SmsAccountScopeKey','CreateDate'),
    @('TextMessageConsent','AccountID-index','AccountID','')
)
$tables=@{}
foreach ($table in @('TextMessage','TextMessageCampaign','TextMessageLink','TextMessageClick','TextMessageSendRequest','TextMessageEvent','TransactionAmount','TextMessageConsent')) {
    $tables[$table]=(Invoke-SmsAws dynamodb describe-table @{TableName=$table}).Table
    if ($tables[$table].TableStatus -ne 'ACTIVE') {throw "Table is not ACTIVE: $table"}
}
foreach ($spec in $specs) {
    $index=Get-SmsIndex $tables[$spec[0]] $spec[1] $spec[2] $spec[3]
    if (!$index -or $index.IndexStatus -ne 'ACTIVE') {throw "Index is not ready: $($spec[0])/$($spec[1])"}
}
Write-Output 'PASS all SMS tables and required index schemas ACTIVE'
$secretArns=@()
foreach ($runway in @('dev','prod')) {
    $item=(Invoke-SmsAws dynamodb get-item @{TableName='AppConfig';Key=@{AppName=@{S='gany'};Environment=@{S=$runway}};ConsistentRead=$true;ProjectionExpression='AppSettings'}).Item
    $sms=($item.AppSettings.S | ConvertFrom-Json -AsHashtable -DateKind String).cloud_services.aws.sms
    $set=if ($runway -eq 'prod') {'GGA-PROD-CRM'} else {'GGA-DEV-CRM'}
    if ($sms.'configuration-set' -ne $set -or $sms.'event-topic-arn' -notlike "*:giveanywhere-sms-delivery-$runway-Topic-*") {throw "Wrong delivery configuration: $runway"}
    $code=if($runway -eq 'dev'){'d'}else{'p'}
    $expectedBase=if($sms.'tracking-link-format' -eq 'compact_guid'){"https://tinyurl.gogiveanywhere.com/s/$code"}else{"https://api.gogiveanywhere.com/$runway/sms/l"}
    if ($sms.'tracking-base-url' -ne $expectedBase -or !$sms.'donation-url-template'.Contains('{campaign_id}')) {throw "Invalid tracking URL configuration: $runway"}
    $hostName=([uri]$sms.'donation-url-template'.Replace('{campaign_id}','test')).Host
    if ($hostName -notin $sms.'tracking-allowed-hosts') {throw "Donation host is not allowed: $runway"}
    $secretArns+=$sms.'analytics-cursor-secret-arn'
    $secret=Invoke-SmsAws secretsmanager get-secret-value @{SecretId=$sms.'analytics-cursor-secret-arn'}
    if ([Convert]::FromBase64String($secret.SecretString).Length -lt 32) {throw 'Cursor signing key is too short.'}
    $secret=$null
    Write-Output "PASS $runway AppConfig, delivery isolation, donation host and cursor key; insights=$($sms.'insights-enabled'), auto-tracking=$($sms.'auto-tracking-enabled')"
}
if ($secretArns[0] -eq $secretArns[1]) {throw 'DEV and PROD must use separate cursor signing keys.'}
Write-Output 'Storage/config readiness passed. Lambda deployment and invocation checks are separate requirements.'
