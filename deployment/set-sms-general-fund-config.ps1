#requires -Version 7.5
param([ValidateSet('dev','prod')][string[]]$Runways=@('dev','prod'), [switch]$Apply)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-dynamo-sdk.ps1"
$client=New-SmsDynamoClient
try {
    foreach($runway in $Runways) {
        $read=[Amazon.DynamoDBv2.Model.GetItemRequest]::new()
        $read.TableName='AppConfig'; $read.ConsistentRead=$true; $read.ProjectionExpression='AppSettings'
        $read.Key=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
        $read.Key.Add('AppName',[Amazon.DynamoDBv2.Model.AttributeValue]::new('gany'))
        $read.Key.Add('Environment',[Amazon.DynamoDBv2.Model.AttributeValue]::new($runway))
        $item=$client.GetItemAsync($read).GetAwaiter().GetResult().Item
        if (!$item.ContainsKey('AppSettings')) {throw "Missing AppConfig gany/$runway"}
        $config=[Text.Json.Nodes.JsonNode]::Parse($item['AppSettings'].S)
        $sms=$config['cloud_services']['aws']['sms']
        if (!$sms) {throw "Missing SMS configuration for $runway"}
        $hostName=if($runway -eq 'prod') {'givenow.gogiveanywhere.com'} else {'stage.givenow.gogiveanywhere.com'}
        $hosts=$sms['tracking-allowed-hosts']
        if ($hosts -isnot [Text.Json.Nodes.JsonArray]) {throw 'Expected an existing host allowlist array.'}
        if ($hostName -notin @($hosts | ForEach-Object {$_.GetValue[string]()})) {
            $hosts.Add([Text.Json.Nodes.JsonValue]::Create[string]($hostName))
        }
        $sms['general-fund-url-template']=[Text.Json.Nodes.JsonValue]::Create[string]("https://$hostName/?data=6000:{account_id}:{offering_id}:us")
        if($Apply) {
            $write=[Amazon.DynamoDBv2.Model.UpdateItemRequest]::new()
            $write.TableName='AppConfig'; $write.Key=$read.Key
            $write.UpdateExpression='SET AppSettings = :new'; $write.ConditionExpression='AppSettings = :old'
            $write.ExpressionAttributeValues=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
            $write.ExpressionAttributeValues.Add(':old',$item['AppSettings'])
            $write.ExpressionAttributeValues.Add(':new',[Amazon.DynamoDBv2.Model.AttributeValue]::new($config.ToJsonString()))
            $null=$client.UpdateItemAsync($write).GetAwaiter().GetResult()
        }
        Write-Output "$(if($Apply){'Updated'}else{'Planned'}) gany/${runway}: General Fund host=$hostName; existing SMS flags, credentials and payment configuration preserved."
    }
} finally {$client.Dispose()}
