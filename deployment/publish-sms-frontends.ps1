#requires -Version 7.5
param([Parameter(Mandatory)][ValidateSet('intake-dev','intake-prod','web-dev','web-prod')][string]$Target,
    [switch]$Apply)
$ErrorActionPreference='Stop'
$targets=@{
    'intake-dev'=@{Bucket='givenow2.gogiveanywhere.com';Distribution='E1PIY8XCR3AMMP';HostName='stage.givenow.gogiveanywhere.com';Environment='dev'}
    'intake-prod'=@{Bucket='givenow1.gogiveanywhere.com';Distribution='EP3CSY54R3V37';HostName='givenow.gogiveanywhere.com';Environment='prod'}
    'web-dev'=@{Bucket='gogiveanywhere2.com';Distribution='EYXLHZQDOM7BL';HostName='stage.gogiveanywhere.com';Environment='dev'}
    'web-prod'=@{Bucket='gogiveanywhere1.com';Distribution='E3293012YDHW2L';HostName='gogiveanywhere.com';Environment='prod'}
}
$targetInfo=$targets[$Target]
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/general-fund-support'))
$build=Join-Path $root "$Target/browser"
$index=Join-Path $build 'index.html'
if(!(Test-Path -LiteralPath $index)){throw "Missing built index for $Target"}
$scripts=@(Get-ChildItem -LiteralPath $build -Filter '*.js' -File)
$bundleText=($scripts | ForEach-Object {[IO.File]::ReadAllText($_.FullName)}) -join "`n"
if(!$bundleText.Contains("https://api.gogiveanywhere.com/$($targetInfo.Environment)")){throw 'Expected API environment is absent from the release.'}
if($Target.StartsWith('intake-') -and !$bundleText.Contains('intake.sms:')){throw 'SMS attribution is absent from checkout build.'}
if($Target -eq 'intake-dev' -and $bundleText -match 'pk_live_'){throw 'Live publishable key found in DEV checkout.'}
$distribution=& aws cloudfront get-distribution --id $targetInfo.Distribution --profile giveanywhere-preview-deploy --output json --no-cli-pager
if($LASTEXITCODE -ne 0){throw 'Unable to verify hosting distribution.'}
$distribution=($distribution -join "`n")|ConvertFrom-Json
if($targetInfo.HostName -notin $distribution.Distribution.DistributionConfig.Aliases.Items){throw 'Hosting alias mismatch.'}
if(!$Apply){Write-Output "Planned $Target -> $($targetInfo.HostName); environment and distribution verified.";return}
$release=Join-Path $root ("releases/"+$Target+'-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ'))
$null=New-Item -ItemType Directory -Path $release -Force
& aws s3 cp "s3://$($targetInfo.Bucket)/index.html" (Join-Path $release 'previous-index.html') --profile giveanywhere-preview-deploy --region us-east-1 --only-show-errors
if($LASTEXITCODE -ne 0){throw 'Cannot back up existing entry point; nothing published.'}
# Retain previous hashed assets for active sessions and entry-point rollback.
& aws s3 sync $build "s3://$($targetInfo.Bucket)/" --exclude index.html --exclude '*.map' --cache-control 'public,max-age=86400' --profile giveanywhere-preview-deploy --region us-east-1 --only-show-errors
if($LASTEXITCODE -ne 0){throw 'Asset upload failed; previous entry point retained.'}
& aws s3 cp $index "s3://$($targetInfo.Bucket)/index.html" --content-type 'text/html' --cache-control 'no-cache,max-age=0,must-revalidate' --profile giveanywhere-preview-deploy --region us-east-1 --only-show-errors
if($LASTEXITCODE -ne 0){throw 'Entry point upload failed.'}
$invalidation=& aws cloudfront create-invalidation --distribution-id $targetInfo.Distribution --paths '/*' --profile giveanywhere-preview-deploy --output json --no-cli-pager
if($LASTEXITCODE -ne 0){throw 'Published, but cache invalidation failed; inspect before retrying.'}
$invalidation=($invalidation -join "`n")|ConvertFrom-Json
@{Target=$Target;Bucket=$targetInfo.Bucket;HostName=$targetInfo.HostName;Distribution=$targetInfo.Distribution;
    Invalidation=$invalidation.Invalidation.Id;IndexSha256=(Get-FileHash -LiteralPath $index -Algorithm SHA256).Hash;
    PreviousIndexSha256=(Get-FileHash -LiteralPath (Join-Path $release 'previous-index.html') -Algorithm SHA256).Hash;
    PublishedUtc=[DateTime]::UtcNow.ToString('o')}|ConvertTo-Json|Set-Content (Join-Path $release 'manifest.json')
Write-Output "Published $Target; invalidation=$($invalidation.Invalidation.Id); rollback=$release"
