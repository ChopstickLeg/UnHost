$ErrorActionPreference = 'Stop'
$keyPath = Join-Path $PSScriptRoot '../.secrets/bootstrap.txt'

if (-not (Test-Path -LiteralPath $keyPath -PathType Leaf)) {
    throw 'No local setup key found at .secrets/bootstrap.txt. Generate one using the PowerShell snippet in README.md under Run locally with Docker Compose.'
}

$key = [System.IO.File]::ReadAllText($keyPath).TrimEnd("`r", "`n")
if ($key.Length -eq 0) {
    throw 'The local setup key file .secrets/bootstrap.txt is empty.'
}

$key
