#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/test-sms-runtime.ps1"
$name='scanpay_sms_senders'
$aliases=(Invoke-SmsAws lambda list-aliases @{FunctionName=$name}).Aliases
$dev=$aliases | Where-Object Name -EQ 'gany_dev'
if (!$dev -or $dev.FunctionVersion -ne '2') {throw 'Expected the verified sender implementation at DEV version 2; review before promoting.'}
$prod=$aliases | Where-Object Name -EQ 'gany_prod'
if (!$prod) {
    $prod=Invoke-SmsAws lambda create-alias @{FunctionName=$name;Name='gany_prod';FunctionVersion=$dev.FunctionVersion;Description='Restore existing PROD SMS signature API using verified shared handler'}
}
if ($prod.FunctionVersion -ne $dev.FunctionVersion) {throw 'PROD already points to a different version; no overwrite performed.'}
foreach($method in @('GET','POST','DELETE')) {
    $statement="sms-senders-prod-$($method.ToLower())"
    try {
        $null=Invoke-SmsAws lambda add-permission @{FunctionName=$name;Qualifier='gany_prod';StatementId=$statement;
            Action='lambda:InvokeFunction';Principal='apigateway.amazonaws.com';SourceAccount='145505076425';
            SourceArn="arn:aws:execute-api:us-east-1:145505076425:6op50ujgu6/prod/$method/organization/*/crm/sms/senders"}
    } catch { if ($_.Exception.Message -notmatch 'ResourceConflictException') {throw} }
}
$scan=@{TableName='Account';ProjectionExpression='AccountID,AppName,Runway,AccountType,AccountStatus';Limit=100;
    FilterExpression='Runway = :runway AND AccountType = :type';
    ExpressionAttributeValues=@{':runway'=@{S='prod'};':type'=@{S='organization'}}}
$account=$null
$pages=0
do {
    if (++$pages -gt 20) {throw 'Bounded account lookup exhausted; supply a known PROD organization for verification.'}
    $page=Invoke-SmsAws dynamodb scan $scan -NoPaginate
    foreach($row in @($page.Items | Where-Object {$_.AccountStatus.S -in @('created','confirmed','activated','verified','onboarding','onboarded')})) {
        $org=Invoke-SmsAws dynamodb get-item @{TableName='Organization';Key=@{AccountID=@{S=$row.AccountID.S}};ProjectionExpression='Settings'}
        if (![string]::IsNullOrWhiteSpace($org.Item.Settings.S)) {$account=$row.AccountID.S;break}
    }
    if($account) {break}
    $scan.ExclusiveStartKey=$page.LastEvaluatedKey
} while($page.LastEvaluatedKey.Count -gt 0)
if(!$account) {throw 'PROD alias restored, but no existing PROD account was found for read-only verification.'}
$reply=Invoke-SmsTestLambda $name 'gany_prod' @{account_id=$account;_crm_actor_id=$account;_crm_tenant_id=$account;action='get'}
if($reply.errorMessage -or !$reply.ContainsKey('senders')) {throw "PROD sender read-only verification failed: $($reply.errorMessage)"}
Write-Output "PASS PROD SMS sender alias version $($prod.FunctionVersion), stage-scoped API invocation permissions, and existing-organization read. No sender settings changed."
