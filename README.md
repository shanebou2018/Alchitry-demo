# Alchitry Cu V2 + Io V2 Demo

A Lucid HDL demo project for the [Alchitry Cu V2](https://alchitry.com/boards/cu/) FPGA
board with an [Alchitry Io V2](https://alchitry.com/boards/io/) element board plugged in.
Both projects here target the V2 boards (`Alchitry Cu V2` board setting and the
`io_v2` pin constraints); they will not work correctly on V1 hardware.

## What it does

A lit LED with a fading tail bounces back and forth across the Io board's
24 LEDs (Knight Rider style):

- **Up** speeds the chase up, **Center** slows it down (speed 0-99, from
  600ms down to 5ms per LED).
- **Left** grows the tail, **Right** shrinks it (0-23 LEDs). Tail LEDs get
  dimmer the farther they are from the head, and follow it around the bounce.
- Hold Up, Center, Left or Right to keep changing the value: it repeats after
  ~0.4s, and speeds up after ~2s.
- **Down** reverses the direction.
- The 7-segment display shows the tail length on the left two digits and the
  speed on the right two digits.
- The onboard Cu LEDs mirror the raw button states.

## Opening the project

1. Install [Alchitry Labs V2](https://alchitry.com/alchitry-labs/).
2. In Alchitry Labs, choose **File > Open Project** and select
   `Alchitry Cu IO Demo.alp` in this repository.
3. Plug the Alchitry Io V2 board into the Alchitry Cu V2 board, then connect the Cu
   to your computer over USB.
4. Click **Build & Load** (or **Build > Program**) to synthesize the design
   and load it onto the FPGA.

## Project layout

```
Alchitry Cu IO Demo.alp   - project file (board: Alchitry Cu V2)
source/alchitry_top.luc   - top-level module: chase logic, button handling, display
source/seven_seg.luc      - binary-to-7-segment decoder for the display digits
source/button_repeat.luc  - hold-to-repeat for the adjust buttons
```

The project also references a few standard components that ship with
Alchitry Labs itself (`reset_conditioner` and the `alchitry`/`io_v2` pin
constraint files), so no extra setup is required beyond having Alchitry Labs V2
installed.

Both projects debounce the buttons with a small shared ~10ms sampler instead of
the stock `button_conditioner`, whose long per-button counter fails 100MHz
timing on the Cu's iCE40.

## Io board test project

The `io_test/` folder holds a second, separate project that checks every part
of the Io board. Open `io_test/Alchitry Cu IO Test.alp` the same way as the
chase demo.

- Each of the 24 LEDs mirrors the DIP switch below it.
- **Up / Down** choose which DIP bank (0-2) is shown on the display.
- **Left / Right** move the decimal point across the 4 digits.
- Hold **Center** for a lamp test: every LED, segment and decimal point lights.
- The onboard Cu LEDs show the raw state of the 5 Io buttons.

The 7-segment display reads, left to right: selected bank, number of the
button being held (`-` if none), then that bank's switches in hex.

Its top module lives in `io_test/source/io_test.luc`.

## Clock project

The `clock/` folder holds a 12/24-hour clock. Open
`clock/Alchitry Cu IO Clock.alp` the same way as the chase demo.

- The display shows **HH.MM**; the decimal point after the hours blinks once
  a second.
- **Center** switches between 24-hour and 12-hour display. In 12-hour mode
  the decimal point on the rightmost digit lights for **PM**. The clock
  starts in 24-hour mode after power-up or reset.
- The 24 LEDs are a bar that fills up over each minute.
- The Cu's onboard LEDs show the seconds as two BCD digits.
- **Up / Down** change the minutes, **Left / Right** change the hours (hold
  to repeat).
- The Cu's reset button sets the time back to 12:00:00.

Time comes from the board's 100MHz oscillator, so expect a few seconds of
drift per day, and the time is lost when the board loses power.

### Setting the clock from your PC: tray app

`clock/tray/` holds **Alchitry Clock Tray**, a small Windows app that lives in
the notification area next to the Windows clock and keeps the board set to
your PC's time:

- Every 10 seconds it asks the clock whether its time is set, and syncs it as
  soon as the clock says it isn't (after being plugged in, or after the reset
  button). It also re-syncs every 30 minutes.
- Each sync waits for the start of a second, so the clock lines up to within
  a few milliseconds, and the time is read back to confirm it.
- The icon is **green** when synced, **grey** when no board is connected and
  **orange** if something needs attention (for example a different project is
  loaded on the board).
- Right-click it for the current status and board time, **Sync now** (or
  double-click the icon), **Open log**, **Start with Windows** and **Exit**.
- It logs to `%LOCALAPPDATA%\AlchitryClockSync\sync.log`.

Build it with `clock\tray\build.cmd`. It uses the C# compiler that ships with
Windows, so nothing needs installing, and puts `AlchitryClockTray.exe` in
`%LOCALAPPDATA%\AlchitryClockSync`. Run that once and tick **Start with
Windows** in its menu.

**Start with Windows** creates a Task Scheduler task, "Alchitry Clock Tray",
for your user (no admin needed). It starts the app 30 seconds after you sign
in and whenever you unlock the PC (if it isn't already running), and retries
if it fails to start. Earlier versions used the registry Run list, which only
tries once at sign-in and was missed after a Windows Update restart; the app
moves an old Run entry over to the task automatically.

Alchitry Labs can still program the board while the tray app is running,
since programming uses the board's other USB port.

`clock/sync-clock.ps1` does the same from the command line if you prefer a
script (`-Every 30` keeps it running in the background).
The serial commands are simple if you want to use them from another program
(1,000,000 baud, 8N1):

| Send | Clock replies | Meaning |
|---|---|---|
| `T` + `HHMMSS` + newline, e.g. `T143005` | `K` or `E` | Set the time (`E` = bad message, e.g. 25:00:00) |
| `?` | `S` or `U` | Is the time set? `U` = not since power-up or reset |
| `R` | e.g. `143005S` | Read back the current time plus the S/U flag |

Note: one Synplify quirk turned up while building this. Writing the "time is
set" flag as `is_set.d = 1` inside an `if` produced a flip-flop that didn't
hold its value, so the flag is written as `is_set.d = is_set.q | set_go.q`.

Note: Alchitry Labs reports "failed to meet timing" for this project. That
comes from Synplify's early estimate of Alchitry's own `uart_rx`/`uart_tx`
components (their Hello World template gets the same message); the final
post-route timing is about 170MHz, well above the 100MHz needed.

## Customizing

- Change the `period_row.d[...]` values in the speed table in
  `source/alchitry_top.luc` to make any speed level faster or slower
  (units are ~0.16ms; the row is the tens digit, the index is the ones digit).
- Change the `pwm.q < N` numbers in the `lit.d[...]` lines to make the tail
  brighter or fade faster (N is brightness out of 64).
- Change the constants at the top of `source/button_repeat.luc` to adjust the
  hold-to-repeat delay and rates.
