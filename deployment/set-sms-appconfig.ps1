#requires -Version 7.5
param([switch]$EnableInsights, [switch]$EnableAutoTracking, [switch]$Apply,
    [ValidateSet('dev','prod')][string[]]$Runways=@('dev','prod'))
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
. "$PSScriptRoot/sms-dynamo-sdk.ps1"
$outputs=(Invoke-SmsAws cloudformation describe-stacks @{StackName='giveanywhere-sms-runtime-config'}).Stacks[0].Outputs
$client=New-SmsDynamoClient
try {
foreach ($runway in $Runways) {
    $read=[Amazon.DynamoDBv2.Model.GetItemRequest]::new()
    $read.TableName='AppConfig';$read.ConsistentRead=$true;$read.ProjectionExpression='AppSettings'
    $read.Key=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
    $read.Key.Add('AppName',[Amazon.DynamoDBv2.Model.AttributeValue]::new('gany'))
    $read.Key.Add('Environment',[Amazon.DynamoDBv2.Model.AttributeValue]::new($runway))
    $item=$client.GetItemAsync($read).GetAwaiter().GetResult().Item
    if (!$item.ContainsKey('AppSettings') -or !$item['AppSettings'].S) { throw "Missing AppConfig gany/$runway" }
    # JsonNode preserves unknown values, date strings and numeric representations.
    $config=[Text.Json.Nodes.JsonNode]::Parse($item['AppSettings'].S)
    $sms=$config['cloud_services']['aws']['sms']
    if (!$sms['text-messaging-pool'].GetValue[string]()) { throw 'Missing origination pool; refusing to overwrite configuration.' }
    $isProd=$runway -eq 'prod'
    $site=if ($isProd) {'gogiveanywhere.com'} else {'stage.gogiveanywhere.com'}
    $intake=if ($isProd) {'givenow.gogiveanywhere.com'} else {'stage.givenow.gogiveanywhere.com'}
    $sms['configuration-set']=[Text.Json.Nodes.JsonValue]::Create[string]($(if ($isProd) {'GGA-PROD-CRM'} else {'GGA-DEV-CRM'}))
    $sms['event-topic-arn']=[Text.Json.Nodes.JsonValue]::Create[string]($(if ($isProd) {'arn:aws:sns:us-east-1:145505076425:giveanywhere-sms-delivery-prod-Topic-SRARUUQxWH5H'} else {'arn:aws:sns:us-east-1:145505076425:giveanywhere-sms-delivery-dev-Topic-JZkxwDpmrXhY'}))
    $sms['auto-tracking-enabled']=[Text.Json.Nodes.JsonValue]::Create[bool]([bool]$EnableAutoTracking)
    $sms['insights-enabled']=[Text.Json.Nodes.JsonValue]::Create[bool]([bool]$EnableInsights)
    $code=if($isProd){'p'}else{'d'}
    $base=if($sms['tracking-link-format'] -and $sms['tracking-link-format'].GetValue[string]() -eq 'compact_guid'){"https://tinyurl.gogiveanywhere.com/s/$code"}else{"https://api.gogiveanywhere.com/$runway/sms/l"}
    $sms['tracking-base-url']=[Text.Json.Nodes.JsonValue]::Create[string]($base)
    $hosts=[Text.Json.Nodes.JsonArray]::new();$hosts.Add([Text.Json.Nodes.JsonValue]::Create[string]($site))
    $hosts.Add([Text.Json.Nodes.JsonValue]::Create[string]($intake))
    $sms['tracking-allowed-hosts']=$hosts
    $sms['donation-url-template']=[Text.Json.Nodes.JsonValue]::Create[string]("https://$site/individual/pledgedonation/{campaign_id}")
    $sms['general-fund-url-template']=[Text.Json.Nodes.JsonValue]::Create[string]("https://$intake/?data=6000:{account_id}:{offering_id}:us")
    $outputName=if ($isProd) {'ProdCursorSecretArn'} else {'DevCursorSecretArn'}
    $secretArn=($outputs | Where-Object OutputKey -EQ $outputName).OutputValue
    if (!$secretArn) { throw 'Cursor secret stack output missing.' }
    $sms['analytics-cursor-secret-arn']=[Text.Json.Nodes.JsonValue]::Create[string]($secretArn)
    if ($Apply) {
        $write=[Amazon.DynamoDBv2.Model.UpdateItemRequest]::new()
        $write.TableName='AppConfig';$write.Key=$read.Key
        $write.UpdateExpression='SET AppSettings = :new';$write.ConditionExpression='AppSettings = :old'
        $write.ExpressionAttributeValues=[Collections.Generic.Dictionary[string,Amazon.DynamoDBv2.Model.AttributeValue]]::new()
        $write.ExpressionAttributeValues.Add(':old',$item['AppSettings'])
        $write.ExpressionAttributeValues.Add(':new',[Amazon.DynamoDBv2.Model.AttributeValue]::new($config.ToJsonString()))
        $null=$client.UpdateItemAsync($write).GetAwaiter().GetResult()
    }
    Write-Output "$(if ($Apply) {'Updated'} else {'Planned'}) gany/$runway SMS settings: insights=$EnableInsights, auto-tracking=$EnableAutoTracking, donation host=$site"
}
} finally {$client.Dispose()}
