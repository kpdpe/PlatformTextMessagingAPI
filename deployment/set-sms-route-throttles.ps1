param([switch]$Apply)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/sms-aws.ps1"
$routes=@(
    @{Path='~1sms~1l~1{message_id}';Method='GET';Rate=100;Burst=200},
    @{Path='~1sms~1clicks';Method='POST';Rate=50;Burst=100},
    @{Path='~1sms~1analytics';Method='GET';Rate=10;Burst=20}
)
foreach ($stage in @('dev','prod')) {
    $patches=@()
    foreach ($route in $routes) {
        $base="/$($route.Path)/$($route.Method)/throttling"
        $patches+=@{op='replace';path="$base/rateLimit";value=[string]$route.Rate}
        $patches+=@{op='replace';path="$base/burstLimit";value=[string]$route.Burst}
    }
    if ($Apply) {$null=Invoke-SmsAws apigateway update-stage @{restApiId='6op50ujgu6';stageName=$stage;patchOperations=$patches}}
    Write-Output "$stage SMS route limits: redirect 100/s burst 200, clicks 50/s burst 100, analytics 10/s burst 20"
}
