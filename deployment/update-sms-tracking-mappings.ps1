#requires -Version 7.5
param([switch]$Apply,[switch]$PrepareOnly)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$directory=Join-Path $PSScriptRoot '../artifacts/gateway-tracking-fix'
foreach($stage in @('dev','prod')) {
    $differences=Get-Content (Join-Path $directory "$stage-pending-diff.json") -Raw|ConvertFrom-Json
    if (@($differences).Count -ne 0) {throw "Unrelated unpublished API differences exist for $stage."}
}
$resources=@{wvvnee='text-message-request.vtl';'74o8qc'='text-message-request.vtl';maxqof='bulk-text-messages-request.vtl'}
foreach($id in $resources.Keys) {
    $before=Invoke-SmsAws apigateway get-integration @{restApiId='6op50ujgu6';resourceId=$id;httpMethod='POST'}
    $before|ConvertTo-Json -Depth 30|Set-Content (Join-Path $directory "$id-integration-before.json")
    $template=Get-Content (Join-Path $PSScriptRoot $resources[$id]) -Raw
    if ($Apply) {
        $null=Invoke-SmsAws apigateway update-integration @{restApiId='6op50ujgu6';resourceId=$id;httpMethod='POST';patchOperations=@(@{op='replace';path='/requestTemplates/application~1json';value=$template})}
    }
}
if (!$Apply) {Write-Output 'Readiness checked; use -Apply to update the three mappings.';return}
$deployment=Invoke-SmsAws apigateway create-deployment @{restApiId='6op50ujgu6';description='Forward SMS tracking, preview and idempotency fields for single, scheduled and bulk sends'}
$deployment|ConvertTo-Json|Set-Content (Join-Path $directory 'mapping-deployment.json')
if ($PrepareOnly) {Write-Output "Prepared deployment $($deployment.id); live stages are unchanged.";return}
& "$PSScriptRoot/promote-sms-tracking-mappings.ps1"
