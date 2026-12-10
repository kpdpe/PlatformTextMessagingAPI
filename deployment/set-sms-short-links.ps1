#requires -Version 7.5
param([ValidateSet('dev','prod')][string[]]$Runways=@('dev','prod'),[switch]$Apply,[switch]$Legacy)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-dynamo-sdk.ps1"
$client=New-SmsDynamoClient
try {
    foreach($runway in $Runways) {
        $read=[Amazon.DynamoDBv2.Model.GetItemRequest]::new()
        $read.TableName='AppConfig';$read.ConsistentRead=$true;$read.ProjectionExpression='AppSettings'
        $read.Key=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
        $read.Key.Add('AppName',[Amazon.DynamoDBv2.Model.AttributeValue]::new('gany'))
        $read.Key.Add('Environment',[Amazon.DynamoDBv2.Model.AttributeValue]::new($runway))
        $item=$client.GetItemAsync($read).GetAwaiter().GetResult().Item
        if(!$item.ContainsKey('AppSettings')){throw "Missing AppConfig $runway"}
        $config=[Text.Json.Nodes.JsonNode]::Parse($item['AppSettings'].S)
        $sms=$config['cloud_services']['aws']['sms']
        if(!$sms){throw 'Missing SMS configuration.'}
        $code=if($runway -eq 'dev'){'d'}else{'p'}
        $base=if($Legacy){"https://api.gogiveanywhere.com/$runway/sms/l"}else{"https://tinyurl.gogiveanywhere.com/s/$code"}
        $format=if($Legacy){'guid'}else{'compact_guid'}
        $sms['tracking-base-url']=[Text.Json.Nodes.JsonValue]::Create[string]($base)
        $sms['tracking-link-format']=[Text.Json.Nodes.JsonValue]::Create[string]($format)
        if($Apply){
            $write=[Amazon.DynamoDBv2.Model.UpdateItemRequest]::new()
            $write.TableName='AppConfig';$write.Key=$read.Key
            $write.UpdateExpression='SET AppSettings = :new';$write.ConditionExpression='AppSettings = :old'
            $write.ExpressionAttributeValues=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
            $write.ExpressionAttributeValues.Add(':old',$item['AppSettings'])
            $write.ExpressionAttributeValues.Add(':new',[Amazon.DynamoDBv2.Model.AttributeValue]::new($config.ToJsonString()))
            $null=$client.UpdateItemAsync($write).GetAwaiter().GetResult()
        }
        Write-Output "$(if($Apply){'Updated'}else{'Planned'}) $runway SMS links: $base format=$format. Donation/payment settings preserved."
    }
} finally {$client.Dispose()}
