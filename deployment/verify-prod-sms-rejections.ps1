$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-lib.ps1')
$script:AwsProfile = 'default'
$script:RunDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/sms-rejection-fix'))
$region = 'us-east-1'
$releases = @(Get-Content (Join-Path $script:RunDir 'production-update.json') -Raw | ConvertFrom-Json)
foreach ($kind in @('single','bulk','scheduled')) {
    $name = switch ($kind) {
        'single' { 'scanpay_send_text_message' }
        'bulk' { 'scanpay_send_bulk_text_messages' }
        'scheduled' { 'scanpay_schedule_text_message' }
    }
    $release = $releases | Where-Object FunctionName -eq $name
    if (!$release) { throw "Missing production release record: $name" }
    # This impossible destination fails before consent reads, credit reservation,
    # persistence or sending. The synthetic account is never created.
    $message = @{account_id='00000000-0000-4000-8000-000000000001';to_phone_number='123';country_code='US';body='Invalid-destination regression check'}
    $request = $message
    if ($kind -eq 'scheduled') { $request.scheduled_at_utc = [DateTime]::UtcNow.AddDays(1).ToString('o') }
    if ($kind -eq 'bulk') { $request = @{account_id=$message.account_id;country_code='US';preview_only=$false;messages=@($message)} }
    $inputPath = Join-Path $script:RunDir "production-invalid-$kind.json"
    $outputPath = Join-Path $script:RunDir "production-response-$kind.json"
    Write-Json $inputPath $request
    $invocation = Invoke-Aws @('lambda','invoke','--function-name',$name,'--qualifier','gany_prod','--payload',('fileb://'+$inputPath),$outputPath) $region
    $response = Get-Content -LiteralPath $outputPath -Raw | ConvertFrom-Json
    $details = $response.errorMessage | ConvertFrom-Json
    if ($invocation.ExecutedVersion -ne $release.Version -or $details.Status -ne 400 -or $details.Message -notmatch '^Invalid.*phone') {
        throw "Unexpected production rejection: $name"
    }
    Write-Output "$name version $($invocation.ExecutedVersion): $($details.Message)"
}
