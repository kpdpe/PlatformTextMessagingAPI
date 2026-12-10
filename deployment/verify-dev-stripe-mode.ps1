#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/test-sms-runtime.ps1"
$item=(Invoke-SmsAws dynamodb get-item @{TableName='AppConfig';Key=@{AppName=@{S='gany'};Environment=@{S='dev'}};ProjectionExpression='AppSettings';ConsistentRead=$true}).Item
$settings=$item.AppSettings.S|ConvertFrom-Json -AsHashtable
$frontend=Get-Content 'E:/GiveAnywhere/WebApps/Web2.0/src/environments/environment.ts' -Raw
$frontendKey=[regex]::Match($frontend,'pk_(?:test|live)_[A-Za-z0-9]+').Value
foreach($processor in $settings.processor_settings.processors|Where-Object name -eq stripe) {
    # Decrypted keys are held in memory only and never printed or persisted in artifacts.
    $secret=Invoke-SmsTestLambda scanpay_encrypt_data gany_dev @{data=$processor.credentials.secret;is_encrypted=$true;method='rijndael';salt=''}
    $publishable=Invoke-SmsTestLambda scanpay_encrypt_data gany_dev @{data=$processor.credentials.key;is_encrypted=$true;method='rijndael';salt=''}
    if ($secret -isnot [string] -or $publishable -isnot [string]) {throw 'Unable to inspect encrypted DEV Stripe configuration.'}
    $secretMode=if ($secret.StartsWith('sk_test_')) {'test'} elseif ($secret.StartsWith('sk_live_')) {'live'} else {'unknown'}
    $publicMode=if ($publishable.StartsWith('pk_test_')) {'test'} elseif ($publishable.StartsWith('pk_live_')) {'live'} else {'unknown'}
    Write-Output "Stripe method=$($processor.method); secret mode=$secretMode; public mode=$publicMode; matches local frontend=$($publishable -eq $frontendKey)"
    if ($secretMode -ne 'test' -or $publicMode -ne 'test') {throw 'DEV is not confirmed test-only. No Stripe request or payment attempted.'}
    $headers=@{Authorization="Bearer $secret"}
    try {
        $balance=Invoke-RestMethod -Uri 'https://api.stripe.com/v1/balance' -Headers $headers -Method Get
        if ($balance.livemode -ne $false) {throw 'Stripe did not confirm test mode.'}
        Write-Output "PASS Stripe API confirmed livemode=false for $($processor.method)."
        if ($processor.method -eq 'na' -or [string]::IsNullOrWhiteSpace($processor.method)) {
            $webhooks=Invoke-RestMethod -Uri 'https://api.stripe.com/v1/webhook_endpoints?limit=100' -Headers $headers -Method Get
            foreach($endpoint in $webhooks.data) {
                Write-Output ([ordered]@{WebhookUrl=$endpoint.url;Status=$endpoint.status;LiveMode=$endpoint.livemode;Connect=$endpoint.application;Events=$endpoint.enabled_events}|ConvertTo-Json -Compress)
            }
        }
    } catch {throw "Stripe test-mode verification failed for method $($processor.method); details withheld to protect credentials."}
    finally {$headers.Clear();$secret=$null;$publishable=$null}
}
Write-Output "DEV should_process=$($settings.processor_settings.should_process); card processor=$($settings.processor_settings.charge_card_processor). No payment was created."
