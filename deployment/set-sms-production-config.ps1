param([Parameter(Mandatory=$true)][string]$EventTopicArn)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-lib.ps1')
$script:AwsProfile = 'default'
$script:RunDir = $env:TEMP
$region = 'us-east-1'
$names = @('scanpay_process_delivery_events', 'scanpay_process_text_messages', 'scanpay_send_text_message', 'scanpay_schedule_text_message', 'scanpay_process_scheduled_text_messages', 'scanpay_send_bulk_text_messages')
foreach ($name in $names) {
    $dev = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_dev') $region
    $prod = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_prod') $region
    if ($prod.RoutingConfig.AdditionalVersionWeights.PSObject.Properties.Count -gt 0) { throw "Weighted production alias: $name" }
    $base = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name,'--qualifier',$prod.FunctionVersion) $region
    $latest = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
    $savedEnv = $latest.Environment
    $latest.Environment = $base.Environment
    if ($latest.CodeSha256 -ne $base.CodeSha256 -or (Config-Hash $latest) -ne (Config-Hash $base)) {
        throw "Latest code/config differs from production beyond environment: $name"
    }
    $latest.Environment = $savedEnv
    $vars = @{}
    foreach ($p in $base.Environment.Variables.PSObject.Properties) { $vars[$p.Name] = $p.Value }
    if ($name -eq 'scanpay_process_delivery_events') { $vars['AWS_SMS_EVENT_TOPIC_ARN'] = $EventTopicArn }
    else { $vars['AWS_SMS_CONFIGURATION_SET'] = 'GGA-PROD-CRM' }
    $changed = $false
    try {
        Invoke-Aws @('lambda','update-function-configuration') $region @{FunctionName=$name; RevisionId=$latest.RevisionId; Environment=@{Variables=$vars}} | Out-Null
        $changed = $true
        Invoke-Aws @('lambda','wait','function-updated','--function-name',$name) $region | Out-Null
        $ready = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
        $published = Invoke-Aws @('lambda','publish-version') $region @{FunctionName=$name;RevisionId=$ready.RevisionId;CodeSha256=$base.CodeSha256;Description='Production SMS delivery routing configuration'}
        Invoke-Aws @('lambda','update-alias') $region @{FunctionName=$name;Name='gany_prod';FunctionVersion=$published.Version;RevisionId=$prod.RevisionId} | Out-Null
        Write-Output "$name production: $($prod.FunctionVersion) -> $($published.Version)"
    } finally {
        if ($changed) {
            $current = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
            if ((Canonical $current.Environment.Variables) -ne (Canonical $vars)) { throw "Concurrent environment change; cannot restore latest for $name" }
            Invoke-Aws @('lambda','update-function-configuration') $region @{FunctionName=$name;RevisionId=$current.RevisionId;Environment=@{Variables=$savedEnv.Variables}} | Out-Null
            Invoke-Aws @('lambda','wait','function-updated','--function-name',$name) $region | Out-Null
        }
    }
    $devAfter = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_dev') $region
    if ((Canonical $dev) -ne (Canonical $devAfter)) { throw "DEV alias changed during work: $name" }
    Write-Output "$name DEV unchanged; latest environment restored."
}
