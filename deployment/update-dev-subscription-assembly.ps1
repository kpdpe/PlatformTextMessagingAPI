param([string]$FunctionName = 'scanpay_send_bulk_text_messages')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-lib.ps1')
$script:AwsProfile = 'default'
$script:RunDir = $env:TEMP
$region = 'us-east-1'
$dll = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../PlatformLibrary/SubscriptionModel/bin/Release/net8.0/ScanPay.Subscription.Model.dll'))
if (!(Test-Path -LiteralPath $dll)) { throw 'Build SubscriptionModel in Release first' }
$prod = Invoke-Aws @('lambda','get-alias','--function-name',$FunctionName,'--name','gany_prod') $region
$dev = Invoke-Aws @('lambda','get-alias','--function-name',$FunctionName,'--name','gany_dev') $region
$deployed = Invoke-Aws @('lambda','get-function','--function-name',$FunctionName,'--qualifier',$dev.FunctionVersion) $region
$latest = Invoke-Aws @('lambda','get-function-configuration','--function-name',$FunctionName) $region
if ($latest.CodeSha256 -ne $deployed.Configuration.CodeSha256 -or (Config-Hash $latest) -ne (Config-Hash $deployed.Configuration)) { throw 'Latest differs from DEV; refusing unrelated changes' }
$zipPath = Join-Path $env:TEMP ('sms-dev-fix-' + [guid]::NewGuid() + '.zip')
Invoke-WebRequest -Uri $deployed.Code.Location -OutFile $zipPath
if ((Hash-File $zipPath) -ne $deployed.Configuration.CodeSha256) { throw 'Downloaded package hash mismatch' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Update)
try {
    $entry = $zip.GetEntry('ScanPay.Subscription.Model.dll')
    if (!$entry) { throw 'Subscription assembly missing from deployment package' }
    $entry.Delete()
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dll, 'ScanPay.Subscription.Model.dll') | Out-Null
} finally { $zip.Dispose() }
$updated = Invoke-Aws @('lambda','update-function-code','--function-name',$FunctionName,'--revision-id',$latest.RevisionId,'--zip-file',('fileb://'+$zipPath)) $region
Invoke-Aws @('lambda','wait','function-updated','--function-name',$FunctionName) $region | Out-Null
$ready = Invoke-Aws @('lambda','get-function-configuration','--function-name',$FunctionName) $region
if ($ready.CodeSha256 -ne (Hash-File $zipPath) -or (Config-Hash $ready) -ne (Config-Hash $deployed.Configuration)) { throw 'Updated package/config verification failed' }
$version = Invoke-Aws @('lambda','publish-version') $region @{FunctionName=$FunctionName;RevisionId=$ready.RevisionId;CodeSha256=$ready.CodeSha256;Description='Skip carted and inactive-period add-ons during monthly subscription initialization'}
Invoke-Aws @('lambda','update-alias') $region @{FunctionName=$FunctionName;Name='gany_dev';FunctionVersion=$version.Version;RevisionId=$dev.RevisionId} | Out-Null
$prodAfter = Invoke-Aws @('lambda','get-alias','--function-name',$FunctionName,'--name','gany_prod') $region
if ((Canonical $prod) -ne (Canonical $prodAfter)) { throw 'Production alias changed during deployment' }
Write-Output "$FunctionName DEV $($dev.FunctionVersion) -> $($version.Version); production unchanged at $($prod.FunctionVersion)."
