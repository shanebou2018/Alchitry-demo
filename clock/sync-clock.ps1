<#
.SYNOPSIS
    Sets the Alchitry Cu clock to this PC's time over the USB serial link.

.DESCRIPTION
    Waits for the start of the next second, then sends "T" + HHMMSS + newline
    at 1,000,000 baud. The clock replies "K" when it accepts the time.
    The clock project (clock/Alchitry Cu IO Clock.alp) must be loaded on the board.

.PARAMETER Port
    Serial port to use, e.g. COM4. By default the script finds the Alchitry
    board's FPGA serial port (the second of its two USB serial ports).

.PARAMETER Every
    Keep running and re-sync every this many minutes (0 = sync once and exit).

.EXAMPLE
    .\sync-clock.ps1
.EXAMPLE
    .\sync-clock.ps1 -Every 30
#>
param(
    [string]$Port,
    [double]$Every = 0
)

$ErrorActionPreference = 'Stop'

function Find-ClockPort {
    # Alchitry boards use an FTDI FT2232 (USB ID 0403:6010) with two ports:
    # channel A programs the FPGA, channel B is the FPGA's serial link.
    $ports = Get-CimInstance Win32_PnPEntity |
        Where-Object { $_.PNPDeviceID -like 'FTDIBUS\VID_0403+PID_6010*' -and $_.Name -match '\(COM\d+\)' } |
        Sort-Object PNPDeviceID
    if (-not $ports) {
        throw "No Alchitry board found. Is it plugged in? You can also pass -Port COMx."
    }
    $null = $ports[-1].Name -match '\((COM\d+)\)'
    return $Matches[1]
}

function Send-Time([System.IO.Ports.SerialPort]$sp) {
    # Send the time of the next whole second, exactly when that second starts.
    $now = Get-Date
    $target = $now.Date.AddSeconds([math]::Floor($now.TimeOfDay.TotalSeconds) + 1)
    $wait = ($target - (Get-Date)).TotalMilliseconds - 30
    if ($wait -gt 0) { Start-Sleep -Milliseconds ([int]$wait) }
    while ((Get-Date) -lt $target) { }      # spin for the last few milliseconds

    $sp.DiscardInBuffer()
    $sp.Write("T" + $target.ToString('HHmmss') + "`n")

    try { $reply = [char]$sp.ReadChar() } catch [System.TimeoutException] { $reply = $null }
    switch ($reply) {
        'K'     { Write-Host "Clock set to $($target.ToString('HH:mm:ss'))" }
        'E'     { Write-Warning "The clock rejected the time message." }
        default { Write-Warning "No reply from the clock on $($sp.PortName). Is the clock project loaded on the board?" }
    }
}

if (-not $Port) { $Port = Find-ClockPort }

$sp = New-Object System.IO.Ports.SerialPort($Port, 1000000, [System.IO.Ports.Parity]::None, 8, [System.IO.Ports.StopBits]::One)
$sp.ReadTimeout = 1000
$sp.Open()
try {
    Send-Time $sp
    while ($Every -gt 0) {
        Start-Sleep -Seconds ([int]($Every * 60))
        Send-Time $sp
    }
}
finally {
    $sp.Close()
}
