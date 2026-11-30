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
    Keep running in the background (0 = sync once and exit). Every 10 seconds
    the script asks the clock whether its time is set ("?"). It syncs as soon
    as the clock says it isn't (after power-up or the reset button), and
    re-syncs every this many minutes. Activity is logged to
    %LOCALAPPDATA%\AlchitryClockSync\sync.log.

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
$script:LogFile = $null

function Write-Log([string]$msg) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $msg"
    Write-Host $line
    if ($script:LogFile) {
        try { Add-Content -Path $script:LogFile -Value $line } catch { }
    }
}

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

function Open-Port([string]$portName) {
    $sp = New-Object System.IO.Ports.SerialPort($portName, 1000000, [System.IO.Ports.Parity]::None, 8, [System.IO.Ports.StopBits]::One)
    $sp.ReadTimeout = 500
    $sp.Open()
    return $sp
}

function Read-Reply([System.IO.Ports.SerialPort]$sp) {
    try { return [char]$sp.ReadChar() } catch [System.TimeoutException] { return $null }
}

function Get-ClockStatus([System.IO.Ports.SerialPort]$sp) {
    # "S" = set, "U" = not set since power-up/reset, anything else = no clock
    $sp.DiscardInBuffer()
    $sp.Write("?")
    return Read-Reply $sp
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
    $reply = Read-Reply $sp
    switch ($reply) {
        'K' {
            # read the time back to confirm the clock really took it
            $back = Read-ClockTime $sp
            $sent = $target.ToString('HHmmss')
            if ($back -and $back.Substring(0, 4) -eq $sent.Substring(0, 4) -and $back[6] -eq 'S') {
                Write-Log "Clock set to $($target.ToString('HH:mm:ss')) (confirmed)"
                return $true
            }
            Write-Log "Clock accepted $sent but reads back '$back'"
        }
        'E'     { Write-Log "The clock rejected the time message." }
        default { Write-Log "No reply from the clock on $($sp.PortName). Is the clock project loaded on the board?" }
    }
    return $false
}

function Read-ClockTime([System.IO.Ports.SerialPort]$sp) {
    # "R" returns HHMMSS plus "S"/"U" (set / not set), e.g. "143005S"
    $sp.DiscardInBuffer()
    $sp.Write("R")
    $s = ''
    for ($i = 0; $i -lt 7; $i++) {
        $c = Read-Reply $sp
        if ($null -eq $c) { return $null }
        $s += $c
    }
    return $s
}

if ($Every -le 0) {
    # one-shot sync
    if (-not $Port) { $Port = Find-ClockPort }
    if (-not $Port) { throw "No Alchitry board found. Is it plugged in? You can also pass -Port COMx." }
    $sp = Open-Port $Port
    try { $null = Send-Time $sp } finally { $sp.Close() }
    return
}

# ---------------- background mode ----------------
$logDir = Join-Path $env:LOCALAPPDATA 'AlchitryClockSync'
New-Item -ItemType Directory -Force $logDir | Out-Null
$script:LogFile = Join-Path $logDir 'sync.log'
if ((Test-Path $script:LogFile) -and (Get-Item $script:LogFile).Length -gt 1MB) {
    Move-Item -Force $script:LogFile "$($script:LogFile).old"
}
Write-Log "Started (pid $PID), checking every 10s, re-sync every $Every min"

$lastSync = [datetime]::MinValue
$lastState = ''
while ($true) {
    $state = ''
    try {
        $p = if ($Port) { $Port } else { Find-ClockPort }
        if (-not $p) {
            $state = 'no board'
        } else {
            $sp = Open-Port $p
            try {
                $status = Get-ClockStatus $sp
                if ($status -eq 'U' -or ($status -eq 'S' -and ((Get-Date) - $lastSync).TotalMinutes -ge $Every)) {
                    if ($status -eq 'U') { Write-Log "Clock on $p is not set, syncing" }
                    if (Send-Time $sp) { $lastSync = Get-Date }
                    $state = 'clock'
                } elseif ($status -eq 'S') {
                    $state = 'clock'
                } else {
                    $state = 'no clock project'
                }
            } finally {
                $sp.Close()
            }
        }
    } catch {
        $state = "error: $($_.Exception.Message)"
    }
    if ($state -ne $lastState) {
        if ($state -ne 'clock') { Write-Log "Board status: $state" }
        $lastState = $state
    }
    Start-Sleep -Seconds 10
}
