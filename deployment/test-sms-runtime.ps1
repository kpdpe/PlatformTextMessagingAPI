#requires -Version 7.5
param([switch]$ExpectInsightsEnabled,
    [ValidateSet('dev','prod')][string[]]$Runways=@('dev','prod'))
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
function Get-SmsPreviewLink([string]$Runway) {
    $item=(Invoke-SmsAws dynamodb get-item @{TableName='AppConfig';Key=@{AppName=@{S='gany'};Environment=@{S=$Runway}};ProjectionExpression='AppSettings';ConsistentRead=$true}).Item
    $sms=($item.AppSettings.S|ConvertFrom-Json -AsHashtable -DateKind String).cloud_services.aws.sms
    $id=if($sms.'tracking-link-format' -eq 'compact_guid'){'AAAAAAAAAAAAAAAAAAAAAA'}else{'00000000-0000-0000-0000-000000000000'}
    return $sms.'tracking-base-url'.TrimEnd('/')+'/'+$id
}
function Invoke-SmsTestLambda([string]$Name,[string]$Alias,[hashtable]$Payload) {
    $inputFile=[IO.Path]::GetTempFileName();$outputFile=[IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($inputFile,($Payload | ConvertTo-Json -Depth 20 -Compress),[Text.UTF8Encoding]::new($false))
        $meta=& aws lambda invoke --function-name $Name --qualifier $Alias --invocation-type RequestResponse --payload "fileb://$inputFile" $outputFile --profile default --region us-east-1 --output json --no-cli-pager 2>&1
        if ($LASTEXITCODE -ne 0) {throw ($meta -join [Environment]::NewLine)}
        return Get-Content -LiteralPath $outputFile -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    } finally {Remove-Item -LiteralPath $inputFile,$outputFile -Force}
}
if ($MyInvocation.InvocationName -eq '.') { return }
$config=@{}
foreach ($runway in @('dev','prod')) {
    $item=(Invoke-SmsAws dynamodb get-item @{TableName='AppConfig';Key=@{AppName=@{S='gany'};Environment=@{S=$runway}};ProjectionExpression='AppSettings';ConsistentRead=$true}).Item
    $config[$runway]=($item.AppSettings.S | ConvertFrom-Json -AsHashtable -DateKind String).cloud_services.aws.sms
}
foreach ($runway in $Runways) {
    $other=if ($runway -eq 'dev') {'prod'} else {'dev'}
    # Deliberately omit app/runway context: trusted-source test rejects BEFORE any
    # delivery-event write. RequestResponse prevents asynchronous retries or DLQ use.
    foreach ($trusted in @($true,$false)) {
        $topic=if ($trusted) {$config[$runway].'event-topic-arn'} else {$config[$other].'event-topic-arn'}
        $payload=@{Records=@(@{EventSource='aws:sns';Sns=@{TopicArn=$topic;Message='{}'}})}
        $reply=Invoke-SmsTestLambda 'scanpay_process_delivery_events' "gany_$runway" $payload
        $expected=if ($trusted) {'SMS event belongs to another environment.'} else {'Untrusted SMS event source.'}
        if ($reply.errorMessage -ne $expected) {throw "Delivery trust check failed for $runway (own-topic=$trusted): $($reply.errorMessage)"}
    }
    Write-Output "PASS $runway delivery processor trusts its own topic and rejects the other environment"
}
if ($ExpectInsightsEnabled) {
    $messages=(Invoke-SmsAws dynamodb scan @{TableName='TextMessage';ProjectionExpression='AccountID,AppName,Runway,SentAtUtc'}).Items
    foreach ($runway in $Runways) {
        if (!$config[$runway].'insights-enabled') {throw "Insights disabled in $runway"}
        $row=$messages | Where-Object {$_.AppName.S -eq 'gany' -and $_.Runway.S -eq $runway -and ![string]::IsNullOrWhiteSpace($_.SentAtUtc.S)} | Select-Object -First 1
        if (!$row) {throw "No tagged accepted message is available for $runway read-only smoke testing."}
        $to=[DateTime]::UtcNow.AddMinutes(-1)
        $payload=@{httpMethod='GET';path='/sms/analytics';requestContext=@{authorizer=@{claims=@{sub=$row.AccountID.S}}};queryStringParameters=@{contract='cohort_v1';view='messages';limit='1';from_utc=$to.AddDays(-89).ToString('o');to_utc=$to.ToString('o')}}
        $reply=Invoke-SmsTestLambda 'scanpay_get_text_message_analytics' "gany_$runway" $payload
        if ($reply.statusCode -ne 200) {throw "Insights read failed for ${runway}: HTTP $($reply.statusCode)"}
        $body=$reply.body | ConvertFrom-Json -AsHashtable -DateKind String
        if ($body.contract -ne 'cohort_v1' -or $body.code -ne 200) {throw 'Unexpected insights response.'}
        if ($body.next_token) {
            $payload.queryStringParameters.next_token=$body.next_token
            $next=Invoke-SmsTestLambda 'scanpay_get_text_message_analytics' "gany_$runway" $payload
            if ($next.statusCode -ne 200) {throw "Cursor continuation failed for $runway"}
        }
        Write-Output "PASS $runway index-backed insights and Secrets Manager signing-key access"
    }
}
Write-Output 'Runtime smoke checks passed; no SMS sends, clicks or payments were created.'
