#requires -Version 7.5
param([Parameter(Mandatory)][ValidateSet('dev','prod')][string]$Runway,
    [Parameter(Mandatory)][string]$OrganizationID, [Parameter(Mandatory)][string]$OfferingID)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/test-sms-runtime.ps1"
$account=(Invoke-SmsAws dynamodb get-item @{TableName='Account';Key=@{AccountID=@{S=$OrganizationID}};ProjectionExpression='Runway'}).Item
if($account.Runway.S -ne $Runway){throw 'Verification organization does not belong to the requested environment.'}
$offering=(Invoke-SmsAws dynamodb get-item @{TableName='Offering';Key=@{OfferingID=@{S=$OfferingID}};ProjectionExpression='AccountID'}).Item
if($offering.AccountID.S -ne $OrganizationID){throw 'Verification Offering does not belong to the organization.'}
$expected=Get-SmsPreviewLink $Runway
foreach($function in @('scanpay_send_text_message','scanpay_schedule_text_message','scanpay_send_bulk_text_messages')) {
    # No recipients; preview branch must never create, enqueue, schedule or send.
    $payload=@{account_id=$OrganizationID;preview_only=$true;resource_id=$OfferingID;resource_type='offering';
        body='General Fund tracking verification {{donation_link}}';group_ids=@();
        scheduled_at_utc=[DateTime]::UtcNow.AddDays(1).ToString('o')}
    $result=Invoke-SmsTestLambda $function "gany_$Runway" $payload
    if (!$result.body_preview -or !$result.body_preview.Contains($expected)) {throw "$function/$Runway did not return the expected tracked Offering preview."}
    Write-Output "PASS $function/$Runway General Fund preview; no SMS requested."
}
