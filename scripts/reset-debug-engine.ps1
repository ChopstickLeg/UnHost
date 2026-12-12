param(
    [string]$Distribution = 'Ubuntu'
)

& "$PSScriptRoot/debug-engine.ps1" -Action reset -Distribution $Distribution
exit $LASTEXITCODE
