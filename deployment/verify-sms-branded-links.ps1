#requires -Version 7.5
param([Parameter(Mandatory)][ValidateSet('dev','prod')][string]$Runway,[Parameter(Mandatory)][string]$MessageID)
$ErrorActionPreference='Stop'
$id=[Guid]::ParseExact($MessageID,'D').ToString('D')
$token=[Convert]::ToBase64String([Convert]::FromHexString($id.Replace('-',''))).TrimEnd('=').Replace('+','-').Replace('/','_')
$code=if($Runway -eq 'dev'){'d'}else{'p'}
$handler=[Net.Http.HttpClientHandler]::new();$handler.AllowAutoRedirect=$false
$client=[Net.Http.HttpClient]::new($handler)
try {
    $short="https://tinyurl.gogiveanywhere.com/s/$code/$token"
    $legacy="https://api.gogiveanywhere.com/$Runway/sms/l/$id"
    $first=$client.GetAsync($short).GetAwaiter().GetResult()
    if([int]$first.StatusCode -ne 302 -or $first.Headers.Location.AbsoluteUri -ne $legacy -or !$first.Headers.CacheControl.NoStore){throw 'Branded edge redirect did not preserve the message/environment or cache policy.'}
    $next=$client.GetAsync($legacy).GetAwaiter().GetResult()
    if([int]$next.StatusCode -ne 302 -or !$next.Headers.Location.Query.Contains("smsid=$id")){throw 'Existing redirect did not preserve SMS payment attribution.'}
    $other=if($Runway -eq 'dev'){'prod'}else{'dev'}
    $wrong=$client.GetAsync("https://api.gogiveanywhere.com/$other/sms/l/$id").GetAwaiter().GetResult()
    if([int]$wrong.StatusCode -ne 404){throw 'Message was unexpectedly resolvable in another environment.'}
    Write-Output "PASS $Runway branded redirect and legacy redirect preserve the same message; cross-environment access rejected. Short=$($short.Length) chars; legacy=$($legacy.Length) chars. No checkout page loaded or click created."
} finally {$client.Dispose();$handler.Dispose()}
