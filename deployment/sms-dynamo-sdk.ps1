function New-SmsDynamoClient {
    $root=Split-Path $PSScriptRoot -Parent
    $sdk=Join-Path $root 'TextMessagingAPIGetTextMessageAnalytics/bin/Release/net10.0/publish'
    foreach ($assembly in @('AWSSDK.Core.dll','AWSSDK.DynamoDBv2.dll')) {
        $path=Join-Path $sdk $assembly
        if (!(Test-Path -LiteralPath $path)) {throw 'Build/package the analytics Lambda before updating AppConfig.'}
        $null=[Reflection.Assembly]::LoadFrom($path)
    }
    $chain=[Amazon.Runtime.CredentialManagement.CredentialProfileStoreChain]::new()
    [Amazon.Runtime.AWSCredentials]$credentials=$null
    if (!$chain.TryGetAWSCredentials('default',[ref]$credentials)) {throw 'AWS default profile unavailable.'}
    return [Amazon.DynamoDBv2.AmazonDynamoDBClient]::new($credentials,[Amazon.RegionEndpoint]::USEast1)
}
