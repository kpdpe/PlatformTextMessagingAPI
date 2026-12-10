#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/test-sms-runtime.ps1"
$directory=Join-Path $PSScriptRoot '../artifacts/gateway-tracking-fix'
$rows=(Invoke-SmsAws dynamodb scan @{TableName='TextMessage';ProjectionExpression='AccountID,AppName,Runway'}).Items
foreach($runway in @('dev','prod')) {
    $expectedLink=Get-SmsPreviewLink $runway
    $account=($rows|Where-Object {$_.AppName.S -eq 'gany' -and $_.Runway.S -eq $runway}|Select-Object -First 1).AccountID.S
    if (!$account) {throw "No existing $runway account for read-only verification."}
    $scan=@{TableName='Campaign';ProjectionExpression='CampaignID,AccountID';FilterExpression='AccountID = :account';ExpressionAttributeValues=@{':account'=@{S=$account}};Limit=100}
    $campaign=$null
    do {
        $page=Invoke-SmsAws dynamodb scan $scan
        $campaign=$page.Items|Where-Object {$_.CampaignID.S}|Select-Object -First 1
        if ($campaign) {break}
        $scan.ExclusiveStartKey=$page.LastEvaluatedKey
    } while ($page.LastEvaluatedKey.Count -gt 0)
    if (!$campaign) {throw "No owned campaign available for $runway preview."}
    foreach($target in @(@{id='wvvnee';suffix=''},@{id='74o8qc';suffix='/scheduled'},@{id='maxqof';suffix='/bulk'})) {
        $request=@{body='Gateway verification {{donation_link}}';preview_only=$true;resource_id=$campaign.CampaignID.S;resource_type='campaign';text_message_campaign_id=[Guid]::NewGuid().ToString();idempotency_key=[Guid]::NewGuid().ToString();country_code='US'}
        if ($target.suffix -eq '/bulk') {$request.group_ids=@()}
        if ($target.suffix -eq '/scheduled') {$request.scheduled_at_utc=[DateTime]::UtcNow.AddDays(1).ToString('o')}
        # No phone/contact is ever supplied. Even if preview handling regresses,
        # there is no recipient to dispatch to.
        $reply=Invoke-SmsAws apigateway test-invoke-method @{restApiId='6op50ujgu6';resourceId=$target.id;httpMethod='POST';pathWithQueryString="/organization/$account/text-messages$($target.suffix)";headers=@{'Content-Type'='application/json'};stageVariables=@{runwayAlias="gany_$runway"};body=($request|ConvertTo-Json -Depth 10 -Compress)}
        $result=$reply.body|ConvertFrom-Json -AsHashtable
        $previewConfirmed=if ($target.suffix -eq '/bulk') {$result.tracking_status -eq 'tracked' -and $result.ContainsKey('recipient_summary')} else {$result.preview_only -eq $true}
        if ($reply.status -ne 200 -or $result.errorMessage -or !$previewConfirmed) {
            $reply|ConvertTo-Json -Depth 20|Set-Content (Join-Path $directory "$runway-$($target.id)-failed-test.json")
            throw "$runway $($target.suffix) preview failed; inspect saved test result."
        }
        $marker='Endpoint request body after transformations:'
        $offset=$reply.log.IndexOf($marker)
        if ($offset -lt 0) {throw 'Gateway did not return its mapping diagnostic.'}
        $transformed=$reply.log.Substring($offset)
        if (!$transformed.Contains($request.idempotency_key) -or !$transformed.Contains($request.text_message_campaign_id)) {throw 'Retry/campaign fields were not forwarded.'}
        if (!$result.body_preview.Contains($expectedLink)) {throw 'Wrong redirect environment in preview.'}
        Write-Output "PASS $runway $($target.suffix) gateway mapping, retry key, campaign ID and preview-only tracking."
    }
    if ($runway -eq 'dev') {
        $senders=Invoke-SmsTestLambda 'scanpay_sms_senders' gany_dev @{account_id=$account;_crm_actor_id=$account;_crm_tenant_id=$account;action='get'}
        if ($senders.errorMessage -or !$senders.ContainsKey('senders')) {
            $senders|ConvertTo-Json -Depth 15|Set-Content (Join-Path $directory 'sender-read-failure.json')
            throw 'DEV sender read failed.'
        }
        Write-Output "PASS DEV sender Lambda authenticated organization read; count=$(@($senders.senders).Count)."
    }
}
