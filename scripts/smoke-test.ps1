#Requires -Version 7.2
<#
.SYNOPSIS
    Uploads the sample documents, waits until they're Ready, asks the evaluation
    questions and checks the answers and citations. Cleans up after itself.

.DESCRIPTION
    Works against an API running on your machine: the Docker demo, or 'dotnet run'
    connected to Azure, which makes it a live evaluation of retrieval and the model.
    It can't sign in, so it doesn't work against the deployed site.

.EXAMPLE
    ./scripts/smoke-test.ps1
    ./scripts/smoke-test.ps1 -BaseUrl http://localhost:5080
#>
param(
    [string]$BaseUrl = 'http://localhost:8080',
    [int]$TimeoutSeconds = 180
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
# A separate test user keeps your own documents out of it.
$headers = @{ 'X-DocQa-Request' = '1'; 'X-Dev-User' = "smoke-$(Get-Random)" }
$failures = [System.Collections.Generic.List[string]]::new()

function Invoke-Question([string]$Question, [string[]]$DocumentIds) {
    $body = @{ question = $Question; documentIds = $DocumentIds } | ConvertTo-Json
    $raw = (Invoke-WebRequest "$BaseUrl/api/chat" -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 120).Content
    if ($raw -is [byte[]]) { $raw = [Text.Encoding]::UTF8.GetString($raw) }
    $result = @{}
    foreach ($block in $raw -split "`n`n") {
        if ($block -match '(?m)^event: (citations|done|error)\s*$') {
            $name = $Matches[1]
            if ($block -match '(?m)^data: (.*)$') { $result[$name] = $Matches[1] | ConvertFrom-Json -NoEnumerate }
        }
    }
    if ($result.ContainsKey('error')) { throw $result.error.message }
    return $result
}

$ids = @()
try {
    Write-Host "Uploading sample documents to $BaseUrl"
    foreach ($file in Get-ChildItem (Join-Path $root 'docs/fixtures') -File) {
        # Built by hand because -Form can't set the content type, and the API checks it.
        $part = [Net.Http.ByteArrayContent]::new([IO.File]::ReadAllBytes($file.FullName))
        $part.Headers.ContentType = $file.Extension -eq '.md' ? 'text/markdown' : 'text/plain'
        $form = [Net.Http.MultipartFormDataContent]::new()
        $form.Add($part, 'file', $file.Name)
        $form.Add([Net.Http.StringContent]::new('smoke-test'), 'tags')
        $doc = Invoke-RestMethod "$BaseUrl/api/documents" -Method Post -Headers $headers -Body $form
        $ids += $doc.id
        Write-Host "  $($doc.fileName): $($doc.status)"
    }

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    foreach ($id in $ids) {
        do {
            Start-Sleep -Milliseconds 500
            $doc = Invoke-RestMethod "$BaseUrl/api/documents/$id" -Headers $headers
            if ($doc.status -eq 'Failed') { throw "$($doc.fileName) failed: $($doc.error)" }
            if ((Get-Date) -gt $deadline) { throw "$($doc.fileName) is still $($doc.status) after $TimeoutSeconds seconds." }
        } until ($doc.status -eq 'Ready')
        Write-Host "  $($doc.fileName): Ready, $($doc.chunkCount) chunks" -ForegroundColor Green
    }

    Write-Host 'Asking questions'
    foreach ($case in Get-Content (Join-Path $root 'docs/eval/questions.json') -Raw | ConvertFrom-Json -AsHashtable) {
        $result = Invoke-Question $case.question $ids
        $done = $result.done
        if ($case['refuse']) {
            $ok = $done.refused
        }
        else {
            $cited = @($result.citations | Where-Object { $done.cited -contains $_.number })
            $facts = @($case.mustContain | Where-Object { $done.answer -notlike "*$_*" })
            $ok = $done.grounded -and $facts.Count -eq 0 -and ($cited.fileName -contains $case.file)
        }
        Write-Host "  $($ok ? 'PASS' : 'FAIL')  $($case.question)" -ForegroundColor ($ok ? 'Green' : 'Red')
        if (-not $ok) { $failures.Add($case.question); Write-Host "        $($done.answer)" }
    }
}
finally {
    foreach ($id in $ids) { Invoke-RestMethod "$BaseUrl/api/documents/$id" -Method Delete -Headers $headers | Out-Null }
}

$left = @(Invoke-RestMethod "$BaseUrl/api/documents" -Headers $headers | ForEach-Object { $_ })
if ($left.Count) { $failures.Add('Delete left documents behind') }
if ($failures.Count) { Write-Host "`n$($failures.Count) check(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll checks passed." -ForegroundColor Green
