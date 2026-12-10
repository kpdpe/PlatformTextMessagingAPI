#requires -Version 7.5
param([switch]$Apply)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
# Only derived keys are changed. Every source and previous target value is compared
# atomically, so concurrent send/delivery changes cause a safe failure and rerun.
# Untagged legacy rows stay excluded; no guessed environment, dispatch or engagement.
$fields=@('MessageID','AccountID','AppName','Runway','BatchID','TextMessageCampaignID','Provider','ProviderMessageID','Status','SentAtUtc','AccountScopeKey','BatchScopeKey','CampaignScopeKey','ProviderScopeKey','DispatchScopeKey','AnalyticsSentAtUtc')
$names=@{};for ($i=0;$i -lt $fields.Count;$i++) {$names["#f$i"]=$fields[$i]}
$scan=@{TableName='TextMessage';ConsistentRead=$true;ProjectionExpression=($names.Keys -join ',');ExpressionAttributeNames=$names}
$changed=0;$unassigned=0;$selected=0;$accepted=0
do {
    $page=Invoke-SmsAws dynamodb scan $scan
    foreach ($row in $page.Items) {
        if ($row.AppName.S -ne 'gany' -or $row.Runway.S -notin @('dev','prod')) {$unassigned++;continue}
        $selected++
        $prefix="gany:$($row.Runway.S):"
        if ([string]::IsNullOrWhiteSpace($row.AccountID.S)) {throw 'Tagged message has no account; reconcile before backfill.'}
        $updates=@{AccountScopeKey=@{S=$prefix+$row.AccountID.S}}
        foreach ($pair in @(@('BatchID','BatchScopeKey'),@('TextMessageCampaignID','CampaignScopeKey'))) {
            $value=[string]$row[$pair[0]].S
            if (![string]::IsNullOrWhiteSpace($value) -and $value -ne 'null') { $updates[$pair[1]]=@{S=$prefix+$value} }
        }
        if (![string]::IsNullOrWhiteSpace($row.ProviderMessageID.S) -and $row.ProviderMessageID.S -ne 'null') {
            $updates['ProviderScopeKey']=@{S=$prefix+$row.Provider.S+':'+$row.ProviderMessageID.S}
        }
        if ($row.Status.S -in @('queued','scheduled')) {$updates['DispatchScopeKey']=@{S=$prefix+'pending'}}
        if (![string]::IsNullOrWhiteSpace($row.SentAtUtc.S)) {
            if ($row.SentAtUtc.S -notmatch '(Z|[+-]\d{2}:\d{2})$') {throw 'Acceptance timestamp has no timezone.'}
            $accepted++
            $updates['AnalyticsSentAtUtc']=@{S=([DateTimeOffset]::Parse($row.SentAtUtc.S,[Globalization.CultureInfo]::InvariantCulture).UtcDateTime.ToString('o'))}
        }
        $sets=@();$values=@{};$conditions=@()
        for ($i=0;$i -lt $fields.Count;$i++) {
            $field=$fields[$i]
            if ($row.ContainsKey($field)) {$conditions+="#f$i = :old$i";$values[":old$i"]=$row[$field]}
            else {$conditions+="attribute_not_exists(#f$i)"}
            if ($updates.ContainsKey($field) -and $updates[$field].S -ne $row[$field].S) {
                $sets+="#f$i = :new$i";$values[":new$i"]=$updates[$field]
            }
        }
        if (!$sets.Count) {continue}
        $changed++
        if ($Apply) {
            $null=Invoke-SmsAws dynamodb update-item @{TableName='TextMessage';Key=@{MessageID=$row.MessageID};UpdateExpression=('SET '+($sets -join ', '));ConditionExpression=($conditions -join ' AND ');ExpressionAttributeNames=$names;ExpressionAttributeValues=$values}
        }
    }
    if ($page.LastEvaluatedKey) {$scan.ExclusiveStartKey=$page.LastEvaluatedKey} else {$scan.Remove('ExclusiveStartKey')}
} while ($page.LastEvaluatedKey.Count -gt 0)
Write-Output "$(if ($Apply) {'APPLY'} else {'PLAN'}): tagged=$selected; accepted=$accepted; derived-key changes=$changed; unassigned/excluded=$unassigned"
