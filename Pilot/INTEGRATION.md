# ROGX Pilot integration contract

## Build and launch

`Pilot.csproj` targets `net7.0-windows`, x64, WinForms and framework-dependent output. The executable is `bin/Release/net7.0-windows/win-x64/Pilot.exe`. Normal launch creates a tray icon and does not show the desktop widget. `--selftest [output-directory]` writes `center.png` and `widget.png` without presenting a visible window. `--benchmark widget|center|hidden 60` reports elapsed seconds, render count, and process CPU time.

## Read-only state input

The UI reads `C:/ProgramData/RogxPowerDaemon/state.json` as UTF-8 JSON and tolerates missing fields. It reads PascalCase names: `Version`, `Decision`, `Sensors.CoreWatts`, `Sensors.PackageWatts`, `Sensors.Cc6`, `Sensors.CoreCc6`, `Sensors.CorePower`, `Sensors.GfxMHz`, `Sensors.Temp`, `Energy.Watts`, `Energy.RemainingWh`, `Energy.FullWh`, `Energy.ChargeWatts`, `MinutesLeft`, `Category`, `AppId`, `Diagnostics`, `Options`, and optional `History`. Existing daemon output remains the source of all telemetry.

## Write-only control input

Each action sends one JSON object as one line to the `RogxPilot.v3` named pipe, then reads one JSON response line with `Ok` and `Error`. The UI never writes state.json and does not perform hardware access. Control actions submit partial patches, including `Enabled`, `Mode`, `Bias`, `ManualTier`, `TargetMinutes`, `ChargeLimit`, `RefreshHz`, `TargetFps`, `BoostMinutes`, `Learn`, `Feedback` with `AppId`, `Scene`, `SceneBias`, `SoftPlacement`, `AdaptiveFrames`, `EcoBackground`, and confirmed `ResetPerCore`. The daemon owns validation, persistence, authorization and hardware changes.
