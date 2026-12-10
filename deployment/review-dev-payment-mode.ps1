#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
function Show-PaymentMode($Value,[string]$Path) {
    if ($Value -is [Collections.IDictionary]) {
        foreach($key in $Value.Keys) {Show-PaymentMode $Value[$key] "$Path.$key"}
    } elseif ($Value -is [array]) {
        for($index=0;$index -lt $Value.Count;$index++) {Show-PaymentMode $Value[$index] "$Path[$index]"}
    } elseif ($Path -match 'processor|stripe|payment|sms.*donation') {
        $description=if ($Value -is [bool]) {"$Value"} elseif ([string]$Value -match '^(sk|pk|rk)_(test|live)_') {"Stripe $($Matches[2]) key (redacted)"} elseif ([string]$Value -match '^(stripe|card|ach|dev|prod|sandbox|test|live|na)$') {"$Value"} else {if ([string]::IsNullOrWhiteSpace([string]$Value)) {'empty'} else {'configured (value withheld)'}}
        Write-Output "$Path : $description"
    }
}
$item=(Invoke-SmsAws dynamodb get-item @{TableName='AppConfig';Key=@{AppName=@{S='gany'};Environment=@{S='dev'}};ProjectionExpression='AppSettings';ConsistentRead=$true}).Item
$settings=$item.AppSettings.S|ConvertFrom-Json -AsHashtable
Show-PaymentMode $settings.processor_settings 'dev.processor_settings'
$request=@{TableName='Campaign';ProjectionExpression='CampaignID,AccountID,CampaignName,StatusState';FilterExpression='contains(CampaignName, :name)';ExpressionAttributeValues=@{':name'=@{S='General'}};Limit=1000}
do {
    $page=Invoke-SmsAws dynamodb scan $request
    foreach($row in $page.Items) {
        $owner=(Invoke-SmsAws dynamodb get-item @{TableName='Account';Key=@{AccountID=@{S=$row.AccountID.S}};ProjectionExpression='Runway,AppName'}).Item
        if ($owner.Runway.S -in @('dev','development')) {
            Write-Output ([ordered]@{CampaignID=$row.CampaignID.S;AccountID=$row.AccountID.S;Name=$row.CampaignName.S;App=$row.AppName.S;Runway=$row.Runway.S;Status=$row.StatusState.S}|ConvertTo-Json -Compress)
        }
    }
    $request.ExclusiveStartKey=$page.LastEvaluatedKey
} while ($page.LastEvaluatedKey.Count -gt 0)
