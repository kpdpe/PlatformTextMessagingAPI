#requires -Version 7.5
param([switch]$Apply,[switch]$Resume)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$dir=Join-Path $PSScriptRoot '../artifacts/sms-payment-attribution-fix'
$api='6op50ujgu6'
function Export-Snapshot($id,$file) {
    $name='sms-payment-review-'+[guid]::NewGuid().ToString('N').Substring(0,12)
    try {
        $null=Invoke-SmsAws apigateway create-stage @{restApiId=$api;stageName=$name;deploymentId=$id;variables=@{runwayAlias='gany_dev'}}
        & aws apigateway get-export --rest-api-id $api --stage-name $name --export-type oas30 --parameters extensions=integrations --profile default --region us-east-1 (Join-Path $dir $file) | Out-Null
        if($LASTEXITCODE -ne 0){throw 'Export failed'}
    } finally { $null=Invoke-SmsAws apigateway delete-stage @{restApiId=$api;stageName=$name} }
}
$before=Get-Content "$dir/integration-before.json" -Raw|ConvertFrom-Json -AsHashtable
$template=$before.requestTemplates['application/json']
if($template.Contains('sms_message_id')){throw 'Mapping already contains attribution; inspect before continuing'}
$addition=@'
#if($inputRoot.containsKey('sms_message_id'))
,"sms_message_id": $input.json('$.sms_message_id')
#end
'@
$template=$template.TrimEnd()
if(!$template.EndsWith('}')){throw 'Unexpected template structure'}
$template=$template.Substring(0,$template.Length-1)+$addition+"`n}"
$template|Set-Content "$dir/payment-request.vtl" -NoNewline
if(!$Resume) {
$snapshot=Invoke-SmsAws apigateway create-deployment @{restApiId=$api;description='Readiness snapshot for DEV SMS payment attribution'}
Export-Snapshot $snapshot.id 'control-before.json'
& node "$PSScriptRoot/verify-dev-payment-mapping.cjs" before
if($LASTEXITCODE -ne 0){throw 'Unrelated unpublished API changes; stopped'}
}
if(!$Apply){return}
$null=Invoke-SmsAws apigateway update-integration @{restApiId=$api;resourceId='shnome';httpMethod='POST';patchOperations=@(@{op='replace';path='/requestTemplates/application~1json';value=$template})}
# Positive amount and no payment source guarantees rejection before payment processing.
$marker='00000000-0000-4000-8000-000000000001'
$test=Invoke-SmsAws apigateway test-invoke-method @{restApiId=$api;resourceId='shnome';httpMethod='POST';stageVariables=@{runwayAlias='gany_dev'};body=(@{account_id='00000000-0000-0000-0000-000000000000';transaction_type_id='00000000-0000-0000-0000-000000000000';transaction_type=6000;amount=1;tip_amount=0;payer_cover_amount=0;allow_payer_cover_amount=$false;no_share_giving=$false;existing_payment_source=$false;key_values=@();sms_message_id=$marker}|ConvertTo-Json -Compress)}
if($test.log -notmatch ('(?s)Endpoint request body after transformations:.*"sms_message_id"\s*:\s*"'+$marker+'"')){throw 'Mapping test did not forward attribution'}
if(($test.body+$test.log) -notmatch 'No payment source was provided|Either AccountID or Email is required'){throw 'Expected safe pre-payment rejection was not observed'}
@{mappingForwarded=$true;paymentRejected=$true;status=$test.status}|ConvertTo-Json|Set-Content "$dir/mapping-test.json"
$deployment=Invoke-SmsAws apigateway create-deployment @{restApiId=$api;description='Forward sms_message_id for DEV one-time donations'}
$deployment|ConvertTo-Json|Set-Content "$dir/deployment.json"
Export-Snapshot $deployment.id 'prepared.json'
& node "$PSScriptRoot/verify-dev-payment-mapping.cjs" after
if($LASTEXITCODE -ne 0){throw 'Prepared deployment scope failed'}
$stages=(Get-Content "$dir/stages-before.json" -Raw|ConvertFrom-Json -AsHashtable).item
foreach($stage in @('dev','prod')) {
    $current=Invoke-SmsAws apigateway get-stage @{restApiId=$api;stageName=$stage}
    $expected=$stages|Where-Object stageName -eq $stage
    if($current.deploymentId -ne $expected.deploymentId){throw "$stage changed since backup"}
}
$null=Invoke-SmsAws apigateway update-stage @{restApiId=$api;stageName='dev';patchOperations=@(@{op='replace';path='/deploymentId';value=$deployment.id})}
Write-Output "DEV promoted to $($deployment.id); PROD unchanged. Safe mapping test passed."




