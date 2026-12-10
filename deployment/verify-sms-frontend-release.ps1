#requires -Version 7.5
param([Parameter(Mandatory)][string]$Manifest)
$ErrorActionPreference='Stop'
$release=Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/general-fund-support'))
$build=Join-Path $root "$($release.Target)/browser"
$status=& aws cloudfront get-invalidation --distribution-id $release.Distribution --id $release.Invalidation --profile giveanywhere-preview-deploy --query Invalidation.Status --output text
if($LASTEXITCODE -ne 0){throw 'Unable to read invalidation status.'}
if($status -ne 'Completed'){throw "Cache invalidation still $status; retry verification later."}
$files=@(Get-Item -LiteralPath (Join-Path $build 'index.html'))
$marker=if($release.Target.StartsWith('intake-')){'intake.sms:'}else{'Tracking destination'}
$tracking=@(Get-ChildItem -LiteralPath $build -Filter '*.js' -File | Where-Object {
    $text=[IO.File]::ReadAllText($_.FullName)
    $text.Contains($marker) -or (!$release.Target.StartsWith('intake-') -and $text.Contains('tinyurl.gogiveanywhere.com'))
})
if(!$tracking.Count){throw 'Expected tracking implementation missing from local artifact.'}
$files += $tracking
foreach($file in $files){
    $temporary=[IO.Path]::GetTempFileName()
    try {
        Invoke-WebRequest -Uri "https://$($release.HostName)/$($file.Name)" -OutFile $temporary
        if((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash){throw "Hosted artifact differs: $($file.Name)"}
    } finally {Remove-Item -LiteralPath $temporary -Force}
}
Write-Output "PASS $($release.Target): invalidation completed; public index and tracking bundle match the tested release."
