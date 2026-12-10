param([switch]$Apply)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-lib.ps1')
$script:AwsProfile = 'default'
$script:RunDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/sms-rejection-fix'))
$region = 'us-east-1'
$manifestPath = Join-Path $script:RunDir 'stage-update.json'
$assemblyPath = Join-Path $script:RunDir 'service/bin/Release/net8.0/ScanPay.TextMessagingService.dll'
$symbolsPath = [IO.Path]::ChangeExtension($assemblyPath, '.pdb')
$baselinePath = Join-Path $script:RunDir 'ScanPay.TextMessagingService.dll'
$functions = @('scanpay_send_text_message', 'scanpay_send_bulk_text_messages', 'scanpay_schedule_text_message')
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-EntryHash($Entry) {
    $stream = $Entry.Open()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [Convert]::ToBase64String($sha.ComputeHash($stream)) }
    finally { $stream.Dispose(); $sha.Dispose() }
}

if (!$Apply) {
    if (!(Test-Path -LiteralPath $assemblyPath)) { throw 'Build and test the isolated stage service first.' }
    $rows = @()
    foreach ($name in $functions) {
        # Bulk currently has newer tracking/send code than single and scheduled
        # sends. Each isolated build retains its own deployed source baseline.
        $assemblyPath = Join-Path $script:RunDir 'service/bin/Release/net8.0/ScanPay.TextMessagingService.dll'
        $baselinePath = Join-Path $script:RunDir 'ScanPay.TextMessagingService.dll'
        if ($name -eq 'scanpay_send_bulk_text_messages') {
            $assemblyPath = Join-Path $script:RunDir 'bulk-service/bin/Release/net8.0/ScanPay.TextMessagingService.dll'
            $baselinePath = Join-Path $script:RunDir 'bulk-ScanPay.TextMessagingService.dll'
        }
        $symbolsPath = [IO.Path]::ChangeExtension($assemblyPath, '.pdb')
        $dev = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_dev') $region
        $prod = Invoke-Aws @('lambda','get-alias','--function-name',$name,'--name','gany_prod') $region
        if ($dev.RoutingConfig.AdditionalVersionWeights.PSObject.Properties.Count -gt 0) { throw "Weighted DEV alias: $name" }
        $deployed = Invoke-Aws @('lambda','get-function','--function-name',$name,'--qualifier',$dev.FunctionVersion) $region
        $latest = Invoke-Aws @('lambda','get-function-configuration','--function-name',$name) $region
        if ($latest.CodeSha256 -ne $deployed.Configuration.CodeSha256 -or (Config-Hash $latest) -ne (Config-Hash $deployed.Configuration)) {
            throw "Latest differs from DEV: $name"
        }
        $original = Join-Path $script:RunDir "$name-original.zip"
        $patched = Join-Path $script:RunDir "$name-patched.zip"
        Invoke-WebRequest -Uri $deployed.Code.Location -OutFile $original
        if ((Hash-File $original) -ne $deployed.Configuration.CodeSha256) { throw 'Downloaded package hash mismatch.' }
        Copy-Item -LiteralPath $original -Destination $patched
        $zip = [IO.Compression.ZipFile]::Open($patched, [IO.Compression.ZipArchiveMode]::Update)
        try {
            if ((Get-EntryHash $zip.GetEntry('ScanPay.TextMessagingService.dll')) -ne (Hash-File $baselinePath)) {
                throw "Service differs from the verified stage baseline: $name"
            }
            foreach ($file in @($assemblyPath, $symbolsPath)) {
                $entryName = [IO.Path]::GetFileName($file)
                $entry = $zip.GetEntry($entryName)
                if (!$entry) { throw "Missing package entry: $entryName" }
                $entry.Delete()
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file, $entryName) | Out-Null
            }
        } finally { $zip.Dispose() }
        $before = [IO.Compression.ZipFile]::OpenRead($original)
        $after = [IO.Compression.ZipFile]::OpenRead($patched)
        try {
            if ($before.Entries.Count -ne $after.Entries.Count) { throw 'Package entry count changed.' }
            foreach ($entry in $before.Entries) {
                if ($entry.FullName -in @('ScanPay.TextMessagingService.dll','ScanPay.TextMessagingService.pdb')) { continue }
                $updated = $after.GetEntry($entry.FullName)
                if (!$updated -or (Get-EntryHash $entry) -ne (Get-EntryHash $updated)) { throw "Unrelated package change: $($entry.FullName)" }
            }
        } finally { $before.Dispose(); $after.Dispose() }
        $rows += [pscustomobject]@{
            FunctionName = $name; PreviousVersion = $dev.FunctionVersion; DevRevision = $dev.RevisionId
            ProductionVersion = $prod.FunctionVersion; ProductionRevision = $prod.RevisionId
            LatestRevision = $latest.RevisionId; OriginalHash = $latest.CodeSha256
            ConfigHash = Config-Hash $latest; Package = $patched; PackageHash = Hash-File $patched
            NewVersion = $null
        }
        Write-Output "$name prepared; only service assembly and symbols changed."
    }
    Write-Json $manifestPath $rows
    return
}

$rows = @(Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json)
if (($rows.FunctionName -join ',') -ne ($functions -join ',')) { throw 'Unexpected target functions.' }
# Validate every prepared target before updating any function.
foreach ($row in $rows) {
    $dev = Invoke-Aws @('lambda','get-alias','--function-name',$row.FunctionName,'--name','gany_dev') $region
    $latest = Invoke-Aws @('lambda','get-function-configuration','--function-name',$row.FunctionName) $region
    if ($dev.RevisionId -ne $row.DevRevision -or $latest.RevisionId -ne $row.LatestRevision -or
        (Config-Hash $latest) -ne $row.ConfigHash -or (Hash-File $row.Package) -ne $row.PackageHash) {
        throw "Prepared update is stale: $($row.FunctionName)"
    }
}
foreach ($row in $rows) {
    $version = Invoke-Aws @('lambda','update-function-code','--function-name',$row.FunctionName,
        '--revision-id',$row.LatestRevision,'--zip-file',('fileb://'+$row.Package),'--publish') $region
    Invoke-Aws @('lambda','wait','function-updated','--function-name',$row.FunctionName) $region | Out-Null
    $published = Invoke-Aws @('lambda','get-function-configuration','--function-name',$row.FunctionName,'--qualifier',$version.Version) $region
    if ($published.CodeSha256 -ne $row.PackageHash -or (Config-Hash $published) -ne $row.ConfigHash) { throw 'Published package/config verification failed.' }
    Invoke-Aws @('lambda','update-alias') $region @{FunctionName=$row.FunctionName;Name='gany_dev';FunctionVersion=$version.Version;RevisionId=$row.DevRevision} | Out-Null
    $row.NewVersion = $version.Version
    Write-Json $manifestPath $rows
    $verified = Invoke-Aws @('lambda','get-function-configuration','--function-name',$row.FunctionName,'--qualifier','gany_dev') $region
    $prod = Invoke-Aws @('lambda','get-alias','--function-name',$row.FunctionName,'--name','gany_prod') $region
    if ($verified.CodeSha256 -ne $row.PackageHash -or $verified.Version -ne $row.NewVersion -or
        $prod.RevisionId -ne $row.ProductionRevision -or $prod.FunctionVersion -ne $row.ProductionVersion) { throw 'Alias verification failed.' }
    Write-Output "$($row.FunctionName) DEV $($row.PreviousVersion) -> $($row.NewVersion); production unchanged."
}
