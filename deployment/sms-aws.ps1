#requires -Version 7.5
# Keep secret-bearing requests/results in memory and temporary files, never in logs.
function Invoke-SmsAws([string]$Service, [string]$Operation, [hashtable]$Request, [switch]$NoPaginate) {
    $env:AWS_CLI_FILE_ENCODING='UTF-8'
    $path = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($path, ($Request | ConvertTo-Json -Depth 100 -Compress), [Text.UTF8Encoding]::new($false))
        $pagination = @()
        if ($NoPaginate) { $pagination = @('--no-paginate') }
        $result = & aws $Service $Operation --cli-input-json "file://$path" --profile default --region us-east-1 --output json --no-cli-pager @pagination 2>&1
        if ($LASTEXITCODE -ne 0) { throw ($result -join [Environment]::NewLine) }
        if ($result) { return ($result -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable -DateKind String }
    } finally { Remove-Item -LiteralPath $path -Force }
}
