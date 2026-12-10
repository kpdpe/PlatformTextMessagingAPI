#requires -Version 7.5
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$directory=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/gateway-tracking-fix'))
$package=Join-Path $directory 'sms-senders-restored.zip'
if (Test-Path -LiteralPath $package) {throw 'Package already exists; inspect previous restore before retrying.'}
[IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $directory 'sms-senders'),$package)
$reference=Get-Content (Join-Path $directory 'runtime-reference.json') -Raw | ConvertFrom-Json -AsHashtable
$request=@{
    FunctionName='scanpay_sms_senders';Runtime=$reference.Runtime;Role=$reference.Role
    Handler='ScanPay.Lambda.SmsSenders::ScanPay.Lambda.SmsSenders.Function::FunctionHandler'
    Description='Organization SMS signatures; restored DEV endpoint'
    Timeout=$reference.Timeout;MemorySize=$reference.MemorySize;Architectures=$reference.Architectures
    Environment=@{Variables=@{account_number='145505076425';runway_type='development';region='us-east-1'}}
    VpcConfig=@{SubnetIds=$reference.VpcConfig.SubnetIds;SecurityGroupIds=$reference.VpcConfig.SecurityGroupIds}
    Publish=$true
}
$config=Join-Path $directory 'sender-create.json'
[IO.File]::WriteAllText($config,($request|ConvertTo-Json -Depth 20),[Text.UTF8Encoding]::new($false))
$created=& aws lambda create-function --cli-input-json "file://$config" --zip-file "fileb://$package" --profile default --region us-east-1 --output json --no-cli-pager
if ($LASTEXITCODE -ne 0) {throw 'Sender Lambda creation failed.'}
$created=$created|ConvertFrom-Json -AsHashtable
& aws lambda wait function-active-v2 --function-name scanpay_sms_senders --profile default --region us-east-1
if ($LASTEXITCODE -ne 0) {throw 'Sender Lambda did not become active.'}
$alias=Invoke-SmsAws lambda create-alias @{FunctionName='scanpay_sms_senders';Name='gany_dev';FunctionVersion=$created.Version;Description='Restored DEV SMS sender API'}
foreach($method in @('GET','POST','DELETE')) {
    $null=Invoke-SmsAws lambda add-permission @{FunctionName='scanpay_sms_senders';Qualifier='gany_dev';StatementId="sms-senders-dev-$($method.ToLower())";Action='lambda:InvokeFunction';Principal='apigateway.amazonaws.com';SourceAccount='145505076425';SourceArn="arn:aws:execute-api:us-east-1:145505076425:6op50ujgu6/dev/$method/organization/*/crm/sms/senders"}
}
@{FunctionName=$created.FunctionName;Version=$created.Version;CodeSha256=$created.CodeSha256;Alias=$alias.Name}|ConvertTo-Json | Set-Content (Join-Path $directory 'sender-restored.json')
Write-Output "Restored DEV sender Lambda version $($created.Version), gany_dev alias, and stage-scoped invocation permissions."
