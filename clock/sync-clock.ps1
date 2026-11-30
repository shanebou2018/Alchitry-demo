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
    Keep running in the background (0 = sync once and exit). The script then
    checks for the board once a minute, syncs as soon as it is plugged in, and
    re-syncs every this many minutes while it stays plugged in.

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
    if (-not $ports) { return $null }
    $null = $ports[-1].Name -match '\((COM\d+)\)'
    return $Matches[1]
}

function Sync-Clock([string]$portName) {
    # Returns $true if the clock accepted the time.
    $sp = New-Object System.IO.Ports.SerialPort($portName, 1000000, [System.IO.Ports.Parity]::None, 8, [System.IO.Ports.StopBits]::One)
    $sp.ReadTimeout = 1000
    $sp.Open()
    try {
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
            'K'     { Write-Host "Clock set to $($target.ToString('HH:mm:ss'))"; return $true }
            'E'     { Write-Warning "The clock rejected the time message." }
            default { Write-Warning "No reply from the clock on $portName. Is the clock project loaded on the board?" }
        }
        return $false
    }
    finally {
        $sp.Close()
    }
}

if ($Every -le 0) {
    # one-shot sync
    if (-not $Port) { $Port = Find-ClockPort }
    if (-not $Port) { throw "No Alchitry board found. Is it plugged in? You can also pass -Port COMx." }
    $null = Sync-Clock $Port
    return
}

# background mode: wait for the board, sync when it appears, then every $Every minutes
$lastSync = [datetime]::MinValue
$wasPresent = $false
while ($true) {
    $p = if ($Port) { $Port } else { Find-ClockPort }
    $present = [bool]$p
    if ($present -and (-not $wasPresent -or ((Get-Date) - $lastSync).TotalMinutes -ge $Every)) {
        try {
            if (Sync-Clock $p) { $lastSync = Get-Date }
        } catch {
            Write-Warning "Sync failed: $($_.Exception.Message)"
        }
    }
    $wasPresent = $present
    Start-Sleep -Seconds 60
}
