# SPDX-License-Identifier: GPL-2.0-only
# Run by the Virtual G29 installer before it replaces files: stop the g25vg29
# service and its worker so their files are free. Exit 10 = it was running
# (the installer starts it again afterwards), 0 = it was not.
param([string]$AppDir = '')
$ErrorActionPreference = 'Continue'
$result = 0
$service = Get-Service g25vg29 -ErrorAction SilentlyContinue
if ($service -and $service.Status -ne 'Stopped') {
    $result = 10
    # A normal stop: the service tells the worker to quit, which reverts
    # HidHide and stops the wheel's forces on its way out.
    Stop-Service g25vg29 -Force -NoWait -ErrorAction SilentlyContinue
    try { $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) } catch { }
}
$killed = $false
# The worker should be gone with the service. If not, it is hung: kill it.
foreach ($p in Get-Process g25-virtual-g29 -ErrorAction SilentlyContinue) {
    if (-not $p.WaitForExit(5000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $killed = $true }
}
$hung = Get-Process g25vg29 -ErrorAction SilentlyContinue
if ($hung) {
    # Killing the service process makes SCM run its failure actions (restart
    # in 5 s), which would start the old files again mid-install. Clear them
    # first; "g25vg29.exe install" sets them again later in setup.
    & sc.exe failure g25vg29 reset= 0 actions= '""/0' | Out-Null
    $hung | Stop-Process -Force -ErrorAction SilentlyContinue
    $killed = $true
}
# Nothing reverted the cloak or stopped the forces of a killed worker.
if ($killed -and $AppDir) {
    $exe = Join-Path $AppDir 'g25-virtual-g29.exe'
    if (Test-Path -LiteralPath $exe) {
        foreach ($command in 'hidhide-revert', 'stop-wheel') {
            $p = Start-Process -FilePath $exe -ArgumentList $command -WindowStyle Hidden -PassThru
            if ($p -and -not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        }
    }
}
exit $result
