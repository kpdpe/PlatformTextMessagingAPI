#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$directory=Join-Path $PSScriptRoot '../artifacts/gateway-tracking-fix'
$deployment=Get-Content (Join-Path $directory 'mapping-deployment.json') -Raw|ConvertFrom-Json -AsHashtable
$name='sms-mapping-review-'+[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
try {
    $null=Invoke-SmsAws apigateway create-stage @{restApiId='6op50ujgu6';stageName=$name;deploymentId=$deployment.id;variables=@{runwayAlias='gany_dev'}}
    & aws apigateway get-export --rest-api-id 6op50ujgu6 --stage-name $name --export-type oas30 --parameters extensions=integrations --profile default --region us-east-1 (Join-Path $directory 'prepared-export.json')
    if ($LASTEXITCODE -ne 0) {throw 'Prepared deployment export failed.'}
} finally {
    $null=Invoke-SmsAws apigateway delete-stage @{restApiId='6op50ujgu6';stageName=$name}
}
& node "$PSScriptRoot/verify-sms-gateway-scope.cjs"
if ($LASTEXITCODE -ne 0) {throw 'Deployment scope validation failed.'}
foreach($stage in @('dev','prod')) {
    $expected=(Get-Content (Join-Path $directory 'stages-before.json') -Raw|ConvertFrom-Json -AsHashtable).item|Where-Object stageName -eq $stage
    $current=Invoke-SmsAws apigateway get-stage @{restApiId='6op50ujgu6';stageName=$stage}
    if ($current.deploymentId -ne $expected.deploymentId) {throw "$stage changed since preparation; refusing to overwrite it."}
    $null=Invoke-SmsAws apigateway update-stage @{restApiId='6op50ujgu6';stageName=$stage;patchOperations=@(@{op='replace';path='/deploymentId';value=$deployment.id})}
    & aws apigateway get-export --rest-api-id 6op50ujgu6 --stage-name $stage --export-type oas30 --parameters extensions=integrations --profile default --region us-east-1 (Join-Path $directory "$stage-after.json")
    if ($LASTEXITCODE -ne 0) {throw "$stage post-deployment export failed."}
    Write-Output "Deployed $stage=$($deployment.id). Rollback deployment=$($expected.deploymentId)."
}
