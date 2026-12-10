#requires -Version 7.5
param([ValidateSet('TextMessage','TransactionAmount','TextMessageConsent')][string]$TableName, [switch]$Apply)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$applyIndexes=$Apply
. "$PSScriptRoot/migrate-sms-insights.ps1"
$Apply=$applyIndexes
$specs = switch ($TableName) {
    'TextMessage' {
        foreach ($key in @('AccountScopeKey','BatchScopeKey','CampaignScopeKey','DispatchScopeKey','ProviderScopeKey')) {
            @{Name="$key-index";Partition=$key;Sort='CreateDate'}
        }
        @{Name='AccountSentAt-index';Partition='AccountScopeKey';Sort='AnalyticsSentAtUtc'}
    }
    'TransactionAmount' { @{Name='SmsMessageID-index';Partition='SmsMessageID';Sort=''}; @{Name='SmsAccountScopeKey-index';Partition='SmsAccountScopeKey';Sort='CreateDate'} }
    'TextMessageConsent' { @{Name='AccountID-index';Partition='AccountID';Sort=''} }
}
foreach ($spec in $specs) {
    $table=(Invoke-SmsAws dynamodb describe-table @{TableName=$TableName}).Table
    $index=Get-SmsIndex $table $spec.Name $spec.Partition $spec.Sort
    if (!$index) {
        Write-Output "Missing $TableName/$($spec.Name)"
        if (!$Apply) { continue }
        $attrs=@(@{AttributeName=$spec.Partition;AttributeType='S'})
        $schema=@(@{AttributeName=$spec.Partition;KeyType='HASH'})
        if ($spec.Sort) { $attrs+=@{AttributeName=$spec.Sort;AttributeType='S'}; $schema+=@{AttributeName=$spec.Sort;KeyType='RANGE'} }
        $create=@{IndexName=$spec.Name;KeySchema=$schema;Projection=@{ProjectionType='ALL'}}
        if ($table.BillingModeSummary.BillingMode -ne 'PAY_PER_REQUEST') { $create.ProvisionedThroughput=@{ReadCapacityUnits=5;WriteCapacityUnits=5} }
        $null=Invoke-SmsAws dynamodb update-table @{TableName=$TableName;AttributeDefinitions=$attrs;GlobalSecondaryIndexUpdates=@(@{Create=$create})}
    }
    if ($Apply) {
        $ready=$false
        for ($attempt=0;$attempt -lt 240;$attempt++) {
            $table=(Invoke-SmsAws dynamodb describe-table @{TableName=$TableName}).Table
            $index=Get-SmsIndex $table $spec.Name $spec.Partition $spec.Sort
            if ($table.TableStatus -eq 'ACTIVE' -and $index.IndexStatus -eq 'ACTIVE') { $ready=$true;break }
            Start-Sleep -Seconds 15
        }
        if (!$ready) { throw "Index readiness timeout: $($spec.Name)" }
    }
    Write-Output "$TableName/$($spec.Name) $($index.IndexStatus)"
}
