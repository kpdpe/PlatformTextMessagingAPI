$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-lib.ps1')
$script:AwsProfile = 'default'
$script:RunDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/sms-rejection-fix'))
$tested = @(Get-Content (Join-Path $script:RunDir 'stage-update.json') -Raw | ConvertFrom-Json)
$prepared = @()
$results = @()
$region = 'us-east-1'
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Entry-Hash($Entry) {
    $stream = $Entry.Open(); $sha = [Security.Cryptography.SHA256]::Create()
    try { return [Convert]::ToBase64String($sha.ComputeHash($stream)) }
    finally { $stream.Dispose(); $sha.Dispose() }
}
foreach ($name in @('scanpay_send_text_message','scanpay_send_bulk_text_messages','scanpay_schedule_text_message')) {
    $dev = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_dev') $region
    $prod = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_prod') $region
    if ($prod.RoutingConfig.AdditionalVersionWeights.PSObject.Properties.Count -gt 0) { throw "Weighted alias: $name" }
    $devFunction = Invoke-Aws @('lambda','get-function','--function-name',$name,'--qualifier',$dev.FunctionVersion) $region
    $prodFunction = Invoke-Aws @('lambda','get-function','--function-name',$name,'--qualifier',$prod.FunctionVersion) $region
    $record = $tested | Where-Object FunctionName -eq $name
    if (!$record -or $dev.FunctionVersion -ne $record.NewVersion -or $devFunction.Configuration.CodeSha256 -ne $record.PackageHash) { throw "DEV differs from verified release: $name" }
    if ((Hash-File $record.Package) -ne $record.PackageHash) { throw 'Tested package hash mismatch' }
    $base = $prodFunction.Configuration
    if ($base.Environment.Variables.AWS_SMS_CONFIGURATION_SET -ne 'GGA-PROD-CRM') { throw "Unexpected production routing: $name" }
    $latest = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
    if ($latest.CodeSha256 -ne $devFunction.Configuration.CodeSha256 -or (Config-Hash $latest) -ne (Config-Hash $devFunction.Configuration)) { throw "Latest differs from DEV: $name" }
    $savedEnv = $latest.Environment
    $latest.Environment = $base.Environment
    if ((Config-Hash $latest) -ne (Config-Hash $base)) { throw "Non-environment config differs: $name" }
    $latest.Environment = $savedEnv
    $archives = @()
    try {
        foreach ($function in @($devFunction,$prodFunction)) {
            $path = Join-Path $script:RunDir ($name + '-promotion-' + $function.Configuration.Version + '.zip')
            Invoke-WebRequest -Uri $function.Code.Location -OutFile $path
            if ((Hash-File $path) -ne $function.Configuration.CodeSha256) { throw 'Downloaded package hash mismatch' }
            $archives += [IO.Compression.ZipFile]::OpenRead($path)
        }
        if ($archives[0].Entries.Count -ne $archives[1].Entries.Count) { throw "Package entries differ: $name" }
        foreach ($entry in $archives[0].Entries) {
            $old = $archives[1].GetEntry($entry.FullName)
            if (!$old) { throw "Missing production entry: $($entry.FullName)" }
            if ($entry.FullName -in @('ScanPay.TextMessagingService.dll', 'ScanPay.TextMessagingService.pdb')) {
                # The complete DEV package hash matches the tested stage manifest.
            } elseif ((Entry-Hash $entry) -ne (Entry-Hash $old)) { throw "Unrelated package difference: $($entry.FullName)" }
        }
    } finally { foreach ($archive in $archives) { $archive.Dispose() } }
    $prepared += @{ Name=$name; Dev=$dev; Prod=$prod; DevFunction=$devFunction; Base=$base; Latest=$latest; SavedEnv=$savedEnv }
    Write-Output "$name preflight passed; only tested SMS service assembly/symbols differ."
}
foreach ($item in $prepared) {
    $name=$item.Name; $dev=$item.Dev; $prod=$item.Prod; $devFunction=$item.DevFunction
    $base=$item.Base; $latest=$item.Latest; $savedEnv=$item.SavedEnv
    $changed = $false
    try {
        Invoke-Aws @('lambda','update-function-configuration') $region @{FunctionName=$name;RevisionId=$latest.RevisionId;Environment=@{Variables=$base.Environment.Variables}} | Out-Null
        $changed = $true
        Invoke-Aws @('lambda','wait','function-updated','--function-name',$name) $region | Out-Null
        $ready = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
        if ((Config-Hash $ready) -ne (Config-Hash $base) -or $ready.CodeSha256 -ne $devFunction.Configuration.CodeSha256) { throw 'Publication verification failed' }
        $version = Invoke-Aws @('lambda','publish-version') $region @{FunctionName=$name;RevisionId=$ready.RevisionId;CodeSha256=$ready.CodeSha256;Description='Structured SMS phone validation and detailed credit rejections; production routing preserved'}
        Invoke-Aws @('lambda','update-alias') $region @{FunctionName=$name;Name='gany_prod';FunctionVersion=$version.Version;RevisionId=$prod.RevisionId} | Out-Null
        $results += @{FunctionName=$name;PreviousVersion=$prod.FunctionVersion;Version=$version.Version;CodeSha256=$ready.CodeSha256;ConfigSha256=(Config-Hash $ready);DevVersion=$dev.FunctionVersion}
        Write-Json (Join-Path $script:RunDir 'production-update.json') $results
        Write-Output "$name production $($prod.FunctionVersion) -> $($version.Version)"
    } finally {
        if ($changed) {
            $current = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
            if ((Canonical $current.Environment) -ne (Canonical $base.Environment)) { throw 'Concurrent environment change; cannot restore latest' }
            Invoke-Aws @('lambda','update-function-configuration') $region @{FunctionName=$name;RevisionId=$current.RevisionId;Environment=@{Variables=$savedEnv.Variables}} | Out-Null
            Invoke-Aws @('lambda','wait','function-updated','--function-name',$name) $region | Out-Null
        }
    }
    $devAfter = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_dev') $region
    if ((Canonical $dev) -ne (Canonical $devAfter)) { throw "DEV alias changed: $name" }
    $verified = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name,'--qualifier','gany_prod') $region
    if ($verified.Version -ne $version.Version -or (Config-Hash $verified) -ne (Config-Hash $base) -or $verified.CodeSha256 -ne $devFunction.Configuration.CodeSha256) { throw 'Production alias verification failed' }
    Write-Output "$name verified; production configuration preserved; DEV unchanged."
}
