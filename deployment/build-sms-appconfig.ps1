$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$out=Join-Path $root 'artifacts/sms-appconfig'
$null=New-Item -ItemType Directory -Force -Path $out
$projects=@('TextMessagingSend','TextMessagingSendBulk','TextMessagingSchedule','TextMessagingAPIProcessTextMessages','TextMessagingAPIProcessScheduledTextMessages','TextMessagingAPIProcessDeliveryEvents','TextMessagingAPIGetTextMessageAnalytics','TextMessagingAPIGetTextMessageLink','TextMessagingAPIRecordTextMessageClick')
$manifest=@()
foreach ($project in $projects) {
    $directory=Join-Path $root $project
    $settings=Get-Content (Join-Path $directory 'aws-lambda-tools-defaults.json') -Raw | ConvertFrom-Json
    $name=$settings.'function-name'
    $zip=Join-Path $out "$name.zip"
    Push-Location $directory
    try {
        & dotnet lambda package --configuration Release --framework net10.0 --output-package $zip > (Join-Path $out "$name.build.log") 2>&1
        if ($LASTEXITCODE -ne 0) { Get-Content (Join-Path $out "$name.build.log") -Tail 40; throw "Package failed: $name" }
    } finally { Pop-Location }
    $manifest+=@{FunctionName=$name;Package=$zip;Sha256=[Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($zip)));Handler=$settings.'function-handler'}
    Write-Output "Packaged $name"
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $out 'packages.json') -Encoding utf8NoBOM
