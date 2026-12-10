$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../deployment/migrate-sms-insights.ps1"
$checks = 0
function Check([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw $Name }
    $script:checks++
    Write-Output "PASS $Name"
}
Check ((ConvertTo-SmsAcceptanceKey '2026-11-01T12:00:00.1234567Z') -eq '2026-11-01T12:00:00.1234567Z') 'preserve seventh fractional digit'
Check ((ConvertTo-SmsAcceptanceKey '2026-11-01T01:00:00-07:00') -eq '2026-11-01T08:00:00.0000000Z') 'normalize offset to UTC'
Check ((ConvertTo-SmsAcceptanceKey '2026-11-01T23:00:00-07:00') -eq '2026-11-02T06:00:00.0000000Z') 'normalize across date boundary'
$wire = '{"SentAtUtc":{"S":"2026-11-01T12:00:00.1234567Z"}}' | ConvertFrom-Json -AsHashtable -DateKind String
Check ($wire.SentAtUtc.S -is [string] -and (ConvertTo-SmsAcceptanceKey $wire.SentAtUtc.S) -eq '2026-11-01T12:00:00.1234567Z') 'DynamoDB timestamps remain strings through JSON parsing'
$rejected = $false
try { ConvertTo-SmsAcceptanceKey '2026-11-01T12:00:00' } catch { $rejected = $true }
Check $rejected 'reject ambiguous timestamp without timezone'
$table = @{AttributeDefinitions=@(@{AttributeName='AccountScopeKey';AttributeType='S'},@{AttributeName='AnalyticsSentAtUtc';AttributeType='S'});GlobalSecondaryIndexes=@(@{
    IndexName='AccountSentAt-index'; IndexStatus='ACTIVE'; Projection=@{ProjectionType='ALL'};
    KeySchema=@(@{AttributeName='AccountScopeKey';KeyType='HASH'},@{AttributeName='AnalyticsSentAtUtc';KeyType='RANGE'})
})}
Check ((Get-SmsIndex $table 'AccountSentAt-index' 'AccountScopeKey' 'AnalyticsSentAtUtc').IndexStatus -eq 'ACTIVE') 'accept expected index schema'
Check ($null -eq (Get-SmsIndex $table 'missing' 'AccountScopeKey' 'AnalyticsSentAtUtc')) 'missing index reported'
$rejected = $false
try { Get-SmsIndex $table 'AccountSentAt-index' 'AccountScopeKey' 'CreateDate' } catch { $rejected = $true }
Check $rejected 'reject wrong index sort key'
$table.AttributeDefinitions[1].AttributeType = 'N'
$rejected = $false
try { Get-SmsIndex $table 'AccountSentAt-index' 'AccountScopeKey' 'AnalyticsSentAtUtc' } catch { $rejected = $true }
Check $rejected 'reject wrong key type'
Write-Output "All $checks migration checks passed."
