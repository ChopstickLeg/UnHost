[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$dataDirectory = Join-Path $PSScriptRoot '../.secrets/wsl-debug-data'

foreach ($file in 'unhost.db', 'unhost.db-wal', 'unhost.db-shm', 'unhost.db-journal') {
    $path = Join-Path $dataDirectory $file
    if ((Test-Path -LiteralPath $path -PathType Leaf) -and $PSCmdlet.ShouldProcess($path, 'Delete')) {
        Remove-Item -LiteralPath $path
    }
}
