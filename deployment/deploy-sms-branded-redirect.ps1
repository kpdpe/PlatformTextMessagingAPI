#requires -Version 7.5
param([switch]$Apply,[switch]$Resume)
$ErrorActionPreference='Stop'
$profile='giveanywhere-preview-deploy'; $name='giveanywhere-sms-branded-redirect'; $distributionID='E3DKB16SA1IKTN'
$directory=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/sms-short-links'))
$null=New-Item -ItemType Directory -Path $directory -Force
function Invoke-Edge([string]$Operation,[hashtable]$InputData,[string[]]$Extra=@()) {
    $file=[IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file,($InputData|ConvertTo-Json -Depth 100),[Text.UTF8Encoding]::new($false))
        $result=& aws cloudfront $Operation --cli-input-json "file://$file" --profile $profile --output json --no-cli-pager @Extra
        if($LASTEXITCODE -ne 0){throw "CloudFront $Operation failed."}
        if($result){return ($result -join "`n")|ConvertFrom-Json -AsHashtable -DateKind String}
    } finally {Remove-Item -LiteralPath $file -Force}
}
$current=Invoke-Edge 'get-distribution-config' @{Id=$distributionID}
if('tinyurl.gogiveanywhere.com' -notin $current.DistributionConfig.Aliases.Items){throw 'Wrong tinyurl distribution.'}
if($current.DistributionConfig.DefaultCacheBehavior.FunctionAssociations.Quantity -ne 0){throw 'An edge association already exists; inspect it before modifying.'}
if(!$Apply){Write-Output 'Planned compact DEV/PROD SMS edge routing; existing origins, cache policy and legacy routes retained.';return}
$backup=Join-Path $directory 'distribution-before.json'
if($Resume) {
    $previous=Get-Content -LiteralPath $backup -Raw|ConvertFrom-Json -AsHashtable
    if($previous.ETag -ne $current.ETag){throw 'Distribution changed since preparation.'}
    $created=Get-Content (Join-Path $directory 'function-created.json') -Raw|ConvertFrom-Json -AsHashtable
    $download=Join-Path $directory 'function-verified.js'
    $downloadMeta=& aws cloudfront get-function --name $name --stage DEVELOPMENT $download --profile $profile --output json --no-cli-pager
    if($LASTEXITCODE -ne 0){throw 'Unable to verify prepared function code.'}
    $downloadMeta=($downloadMeta -join "`n")|ConvertFrom-Json
    if($downloadMeta.ETag -ne $created.ETag){throw 'Prepared function revision changed.'}
    if((Get-FileHash $download).Hash -ne (Get-FileHash "$PSScriptRoot/sms-branded-redirect.js").Hash){throw 'Prepared function code changed.'}
} else {
    if(Test-Path -LiteralPath $backup){throw 'Existing deployment backup found; inspect the previous run before retrying.'}
    $current|ConvertTo-Json -Depth 100|Set-Content -LiteralPath $backup
    $created=Invoke-Edge 'create-function' @{Name=$name;FunctionConfig=@{Comment='Compact SMS GUID redirect; DEV/PROD isolated; legacy tinyurl passthrough';Runtime='cloudfront-js-2.0'}} @('--function-code',"fileb://$PSScriptRoot/sms-branded-redirect.js")
    $created|ConvertTo-Json -Depth 20|Set-Content (Join-Path $directory 'function-created.json')
}
foreach($path in @('/s/d/_BWrXC1rSjSEKrJ8oWlrYg','/s/p/_BWrXC1rSjSEKrJ8oWlrYg','/legacyCode','/s/d/invalid')) {
    $event=@{version='1.0';context=@{eventType='viewer-request'};viewer=@{ip='192.0.2.1'};
        request=@{method='GET';uri=$path;querystring=@{};headers=@{host=@{value='tinyurl.gogiveanywhere.com'}};cookies=@{}}}
    $eventFile=Join-Path $directory 'test-event.json'
    [IO.File]::WriteAllText($eventFile,($event|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
    $test=Invoke-Edge 'test-function' @{Name=$name;IfMatch=$created.ETag;Stage='DEVELOPMENT'} @('--event-object',"fileb://$eventFile")
    if($test.TestResult.FunctionErrorMessage){throw 'CloudFront runtime test failed.'}
    $output=$test.TestResult.FunctionOutput|ConvertFrom-Json -AsHashtable
    $output=if($output.ContainsKey('response')){$output.response}else{$output.request}
    if($path -eq '/legacyCode') {if($output.uri -ne $path){throw 'Legacy route changed.'}}
    elseif($path -eq '/s/d/invalid') {if($output.statusCode -ne 404){throw 'Malformed token not rejected.'}}
    else {
        $envName=if($path.StartsWith('/s/d/')){'dev'}else{'prod'}
        if($output.statusCode -ne 302 -or $output.headers.location.value -ne "https://api.gogiveanywhere.com/$envName/sms/l/fc15ab5c-2d6b-4a34-842a-b27ca1696b62"){throw 'Incorrect compact token/environment routing.'}
    }
    Write-Output "PASS CloudFront runtime $path"
}
$published=Invoke-Edge 'publish-function' @{Name=$name;IfMatch=$created.ETag}
$arn=$published.FunctionSummary.FunctionMetadata.FunctionARN
$current.DistributionConfig.DefaultCacheBehavior.FunctionAssociations=@{Quantity=1;Items=@(@{FunctionARN=$arn;EventType='viewer-request'})}
$updated=Invoke-Edge 'update-distribution' @{Id=$distributionID;IfMatch=$current.ETag;DistributionConfig=$current.DistributionConfig}
@{Distribution=$distributionID;Function=$name;FunctionARN=$arn;ETag=$updated.ETag;Status=$updated.Distribution.Status;PublishedUtc=[DateTime]::UtcNow.ToString('o')}|
    ConvertTo-Json|Set-Content (Join-Path $directory 'deployment.json')
Write-Output "Published SMS branded routing; distribution status=$($updated.Distribution.Status). Sending configuration is unchanged."
