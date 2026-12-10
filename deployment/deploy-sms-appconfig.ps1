#requires -Version 7.5
param([switch]$Apply)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$root=Split-Path $PSScriptRoot -Parent
$out=Join-Path $root 'artifacts/sms-appconfig'
$packages=Get-Content (Join-Path $out 'packages.json') -Raw | ConvertFrom-Json -AsHashtable
$results=@()
function Wait-SmsFunction([string]$Name) {
    for ($i=0;$i -lt 60;$i++) {
        $state=Invoke-SmsAws lambda get-function-configuration @{FunctionName=$Name}
        if ($state.LastUpdateStatus -eq 'Successful') {return $state}
        if ($state.LastUpdateStatus -eq 'Failed') {throw "Lambda update failed: $Name"}
        Start-Sleep -Seconds 3
    }
    throw "Lambda update timed out: $Name"
}
$obsolete=@('SMS_AUTO_TRACKING_ENABLED','SMS_TRACKING_BASE_URL','SMS_TRACKING_ALLOWED_HOSTS','SMS_DONATION_URL_TEMPLATE','SMS_INSIGHTS_ENABLED','SMS_ANALYTICS_CURSOR_KEY','AWS_SMS_CONFIGURATION_SET','AWS_SMS_EVENT_TOPIC_ARN')
foreach ($package in $packages) {
    $name=$package.FunctionName
    $dev=Invoke-SmsAws lambda get-alias @{FunctionName=$name;Name='gany_dev'}
    $prod=Invoke-SmsAws lambda get-alias @{FunctionName=$name;Name='gany_prod'}
    if ($dev.FunctionVersion -ne $prod.FunctionVersion -or $dev.RoutingConfig.AdditionalVersionWeights.Count -gt 0 -or $prod.RoutingConfig.AdditionalVersionWeights.Count -gt 0) {throw "Aliases diverged for $name; inspect before deploying."}
    $base=Invoke-SmsAws lambda get-function-configuration @{FunctionName=$name;Qualifier=$dev.FunctionVersion}
    $latest=Invoke-SmsAws lambda get-function-configuration @{FunctionName=$name}
    foreach ($field in @('Handler','Runtime','Role','MemorySize','Timeout','Architectures','VpcConfig','Layers','KMSKeyArn','TracingConfig','EphemeralStorage')) {
        if (($latest[$field] | ConvertTo-Json -Depth 10 -Compress) -ne ($base[$field] | ConvertTo-Json -Depth 10 -Compress)) {throw "Latest $field differs from deployed $name; reconcile configuration first."}
    }
    if ($package.Handler -ne $base.Handler -or $base.Runtime -ne 'dotnet10') {throw "Package runtime/handler mismatch: $name"}
    $hash=[Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($package.Package)))
    if ($hash -ne $package.Sha256) {throw "Package changed: $name"}
    Write-Output "$name preflight passed; current DEV/PROD version $($base.Version)"
    if (!$Apply) {continue}
    $variables=@{};foreach ($key in $base.Environment.Variables.Keys) {if ($key -notin $obsolete) {$variables[$key]=$base.Environment.Variables[$key]}}
    $null=Invoke-SmsAws lambda update-function-configuration @{FunctionName=$name;RevisionId=$latest.RevisionId;Environment=@{Variables=$variables}}
    $ready=Wait-SmsFunction $name
    # ZIP bytes are passed as a file, never interpolated into command text.
    $response=& aws lambda update-function-code --function-name $name --revision-id $ready.RevisionId --zip-file "fileb://$($package.Package)" --profile default --region us-east-1 --output json --no-cli-pager 2>&1
    if ($LASTEXITCODE -ne 0) {throw ($response -join [Environment]::NewLine)}
    $ready=Wait-SmsFunction $name
    if ($ready.CodeSha256 -ne $hash) {throw "Uploaded code hash mismatch: $name"}
    $published=Invoke-SmsAws lambda publish-version @{FunctionName=$name;RevisionId=$ready.RevisionId;CodeSha256=$hash;Description='SMS AppConfig DEV/PROD isolation and first-release tracking insights'}
    $entry=@{FunctionName=$name;PreviousDev=$dev.FunctionVersion;PreviousProd=$prod.FunctionVersion;Version=$published.Version;CodeSha256=$hash;DevUpdated=$false;ProdUpdated=$false}
    $results+=$entry
    $results | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'deployment.json') -Encoding utf8NoBOM
    foreach ($alias in @($dev,$prod)) {
        $null=Invoke-SmsAws lambda update-alias @{FunctionName=$name;Name=$alias.Name;FunctionVersion=$published.Version;RevisionId=$alias.RevisionId}
        $verified=Invoke-SmsAws lambda get-function-configuration @{FunctionName=$name;Qualifier=$alias.Name}
        if ($verified.CodeSha256 -ne $hash -or $verified.Version -ne $published.Version) {throw "Alias verification failed: $name/$($alias.Name)"}
        $entry[$(if ($alias.Name -eq 'gany_dev') {'DevUpdated'} else {'ProdUpdated'})]=$true
        $results | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'deployment.json') -Encoding utf8NoBOM
    }
    Write-Output "$name DEV/PROD -> $($published.Version), hash verified"
}
