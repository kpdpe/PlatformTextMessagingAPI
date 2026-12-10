param(
    [Parameter(Mandatory)][uri]$SummaryUrl,
    [Parameter(Mandatory)][SecureString]$BearerToken,
    [ValidateRange(1, 1000)][int]$Requests = 100,
    [ValidateRange(1, 25)][double]$P95LimitSeconds = 15
)
$ErrorActionPreference = 'Stop'
if ($SummaryUrl.Scheme -ne 'https' -or $SummaryUrl.Query -notmatch 'contract=cohort_v1') {
    throw 'Use an HTTPS cohort_v1 summary URL with the desired campaign/send-date filters.'
}
$authorization = 'Bearer ' + (ConvertFrom-SecureString $BearerToken -AsPlainText)
$samples = @()
try {
    for ($i = 0; $i -lt $Requests; $i++) {
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $response = Invoke-RestMethod -Uri $SummaryUrl -Headers @{Authorization=$authorization} -TimeoutSec 28
        $watch.Stop()
        if ($response.status -ne 'success' -or $response.contract -ne 'cohort_v1' -or $null -eq $response.analytics) {
            throw 'An analytics request failed or returned the wrong contract. Benchmark aborted.'
        }
        $samples += [pscustomobject]@{
            Seconds=$watch.Elapsed.TotalSeconds
            ReadCapacity=$response.consumed_read_capacity_units
            EvaluatedRecords=$response.evaluated_records
            Accepted=$response.analytics.provider_accepted
            Donations=$response.analytics.donations
        }
    }
} finally {
    $authorization = $null
}
$sorted = @($samples.Seconds | Sort-Object)
$p95 = $sorted[[Math]::Ceiling($sorted.Count * 0.95) - 1]
[pscustomobject]@{
    Requests=$samples.Count
    P95Seconds=[Math]::Round($p95, 3)
    MaximumSeconds=[Math]::Round($sorted[-1], 3)
    TotalReadCapacity=($samples.ReadCapacity | Measure-Object -Sum).Sum
    MaximumEvaluatedRecords=($samples.EvaluatedRecords | Measure-Object -Maximum).Maximum
    MinimumAccepted=($samples.Accepted | Measure-Object -Minimum).Minimum
    MaximumAccepted=($samples.Accepted | Measure-Object -Maximum).Maximum
} | ConvertTo-Json
if ($p95 -ge $P95LimitSeconds) { throw "p95 exceeded the $P95LimitSeconds second release target." }
