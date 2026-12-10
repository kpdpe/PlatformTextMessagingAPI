#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$directory=Join-Path $PSScriptRoot '../artifacts/gateway-tracking-fix'
$snapshot=Invoke-SmsAws apigateway create-deployment @{restApiId='6op50ujgu6';description='Readiness snapshot before SMS tracking mapping repair'}
$name='sms-mapping-audit-'+[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
try {
    $null=Invoke-SmsAws apigateway create-stage @{restApiId='6op50ujgu6';stageName=$name;deploymentId=$snapshot.id;variables=@{runwayAlias='gany_dev'}}
    & aws apigateway get-export --rest-api-id 6op50ujgu6 --stage-name $name --export-type oas30 --parameters extensions=integrations --profile default --region us-east-1 (Join-Path $directory 'control-plane-before.json')
    if ($LASTEXITCODE -ne 0) {throw 'Snapshot export failed.'}
} finally {
    $null=Invoke-SmsAws apigateway delete-stage @{restApiId='6op50ujgu6';stageName=$name}
}
Write-Output "Captured undeployed API snapshot $($snapshot.id); temporary audit stage removed."
