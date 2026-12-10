#requires -Version 7.5
param(
    [Alias('Profile')][string]$AwsProfile = 'default',
    [string]$Region = 'us-east-1',
    [string]$App = '',
    [string]$Runway = '',
    [switch]$Apply,
    [switch]$WritersPaused,
    [switch]$Verify
)
$ErrorActionPreference = 'Stop'

function ConvertTo-SmsAcceptanceKey([string]$Value) {
    if ($Value -notmatch '(Z|[+-]\d{2}:\d{2})$') { throw 'Acceptance timestamps must include a timezone.' }
    $date = [DateTimeOffset]::Parse($Value, [Globalization.CultureInfo]::InvariantCulture)
    return $date.UtcDateTime.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
}

function Get-SmsIndex([hashtable]$Table, [string]$Name, [string]$Partition, [string]$Sort) {
    $index = @($Table.GlobalSecondaryIndexes | Where-Object IndexName -EQ $Name)
    if ($index.Count -eq 0) { return $null }
    $index = $index[0]
    $hash = @($index.KeySchema | Where-Object KeyType -EQ 'HASH')
    $range = @($index.KeySchema | Where-Object KeyType -EQ 'RANGE')
    if ($hash.Count -ne 1 -or $hash[0].AttributeName -ne $Partition -or
        ($Sort -and ($range.Count -ne 1 -or $range[0].AttributeName -ne $Sort)) -or
        (-not $Sort -and $range.Count -ne 0) -or $index.Projection.ProjectionType -ne 'ALL') {
        throw "Unexpected schema for $Name; do not replace a live index automatically."
    }
    foreach ($key in $index.KeySchema) {
        $definition = @($Table.AttributeDefinitions | Where-Object AttributeName -EQ $key.AttributeName)
        if ($definition.Count -ne 1 -or $definition[0].AttributeType -ne 'S') { throw "Unexpected key type for $Name." }
    }
    return $index
}

function Invoke-SmsDynamo([string]$Operation, [hashtable]$Request) {
    $file = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file, ($Request | ConvertTo-Json -Depth 30), [Text.UTF8Encoding]::new($false))
        $result = & aws dynamodb $Operation --cli-input-json "file://$file" --profile $AwsProfile --region $Region --output json --no-cli-pager --no-paginate 2>&1
        if ($LASTEXITCODE -ne 0) { throw ($result -join [Environment]::NewLine) }
        # DynamoDB S values must stay strings, especially seven-digit UTC timestamps.
        return ($result -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable -DateKind String
    } finally { Remove-Item -LiteralPath $file -Force }
}

# Dot-sourcing loads pure helpers for the offline tests, without contacting AWS.
if ($MyInvocation.InvocationName -eq '.') { return }
if (-not $App -or -not $Runway) { throw 'Supply -App and -Runway.' }
if ($Apply -and (-not $WritersPaused -or $Verify)) { throw '-Apply requires -WritersPaused and cannot be combined with -Verify.' }

$pending = 0
$accepted = 0
$scan = @{ TableName='TextMessage'; Limit=250; ProjectionExpression='MessageID,AccountID,AccountScopeKey,AppName,Runway,SentAtUtc,AnalyticsSentAtUtc' }
do {
    $page = Invoke-SmsDynamo 'scan' $scan
    foreach ($row in $page.Items) {
        if ($row.AppName.S -ne $App -or $row.Runway.S -ne $Runway -or [string]::IsNullOrWhiteSpace($row.SentAtUtc.S)) { continue }
        $accepted++
        if ($row.AccountScopeKey.S -ne "${App}:${Runway}:$($row.AccountID.S)") {
            throw 'Account scope is missing/incorrect. Run the baseline tracking migration first.'
        }
        $canonical = ConvertTo-SmsAcceptanceKey $row.SentAtUtc.S
        if ($row.AnalyticsSentAtUtc.S -eq $canonical) { continue }
        $pending++
        if ($Apply) {
            $null = Invoke-SmsDynamo 'update-item' @{
                TableName='TextMessage'; Key=@{MessageID=$row.MessageID}
                UpdateExpression='SET AnalyticsSentAtUtc = :date'
                ConditionExpression='AppName = :app AND Runway = :runway AND SentAtUtc = :sent'
                ExpressionAttributeValues=@{':date'=@{S=$canonical}; ':app'=@{S=$App}; ':runway'=@{S=$Runway}; ':sent'=$row.SentAtUtc}
            }
        }
    }
    $scan.ExclusiveStartKey = $page.LastEvaluatedKey
} while ($page.LastEvaluatedKey.Count -gt 0)
Write-Output "Accepted messages: $accepted; keys requiring backfill: $pending"
if ($Verify -and $pending -gt 0) { throw 'Backfill incomplete; keep SMS_INSIGHTS_ENABLED=false.' }

$indexes = @(
    @{Table='TextMessage'; Name='AccountSentAt-index'; Partition='AccountScopeKey'; Sort='AnalyticsSentAtUtc'},
    @{Table='TextMessageClick'; Name='MessageID-index'; Partition='MessageID'; Sort=''},
    @{Table='TransactionAmount'; Name='SmsMessageID-index'; Partition='SmsMessageID'; Sort=''}
)
foreach ($spec in $indexes) {
    $table = (Invoke-SmsDynamo 'describe-table' @{TableName=$spec.Table}).Table
    $index = Get-SmsIndex $table $spec.Name $spec.Partition $spec.Sort
    if (-not $index) {
        Write-Output "Missing index: $($spec.Table)/$($spec.Name)"
        if ($Verify) { throw 'Required index is missing.' }
        if (-not $Apply) { continue }
        $schema = @(@{AttributeName=$spec.Partition; KeyType='HASH'})
        $attributes = @(@{AttributeName=$spec.Partition; AttributeType='S'})
        if ($spec.Sort) {
            $schema += @{AttributeName=$spec.Sort; KeyType='RANGE'}
            $attributes += @{AttributeName=$spec.Sort; AttributeType='S'}
        }
        $create = @{IndexName=$spec.Name; KeySchema=$schema; Projection=@{ProjectionType='ALL'}}
        if ($table.BillingModeSummary.BillingMode -ne 'PAY_PER_REQUEST') {
            $create.ProvisionedThroughput = @{ReadCapacityUnits=5; WriteCapacityUnits=5}
        }
        $null = Invoke-SmsDynamo 'update-table' @{TableName=$spec.Table; AttributeDefinitions=$attributes; GlobalSecondaryIndexUpdates=@(@{Create=$create})}
    }
    if ($Apply) {
        $ready = $false
        for ($attempt = 0; $attempt -lt 240; $attempt++) {
            $table = (Invoke-SmsDynamo 'describe-table' @{TableName=$spec.Table}).Table
            $index = Get-SmsIndex $table $spec.Name $spec.Partition $spec.Sort
            if ($table.TableStatus -eq 'ACTIVE' -and $index.IndexStatus -eq 'ACTIVE') { $ready = $true; break }
            Start-Sleep -Seconds 15
        }
        if (-not $ready) { throw "Index readiness timed out: $($spec.Name)" }
    } elseif ($Verify -and $index.IndexStatus -ne 'ACTIVE') { throw "Index not ACTIVE: $($spec.Name)" }
}
$requests = (Invoke-SmsDynamo 'describe-table' @{TableName='TextMessageSendRequest'}).Table
if ($requests.TableStatus -ne 'ACTIVE') { throw 'Send-request table not ACTIVE.' }
Write-Output $(if ($Verify) { 'Readiness checks passed.' } elseif ($Apply) { 'Migration applied; run -Verify.' } else { 'Read-only plan complete.' })
