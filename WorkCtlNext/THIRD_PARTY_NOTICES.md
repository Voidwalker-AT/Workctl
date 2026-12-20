# Third-Party Notices for WorkCtl

WorkCtl is licensed under the MIT License (see `LICENSE` in this distribution).

## Runtime & Build Dependencies

- **.NET 10 / Microsoft.WindowsDesktop.App (10.0.x)** — Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License. WorkCtl is distributed as a framework-dependent Windows x64 application and requires the user's installed .NET 10 Windows Desktop Runtime (not bundled).
- **PowerShell 7+ (`System.Management.Automation.dll`)** — Copyright (c) Microsoft Corporation. Licensed under the MIT License. `WorkCtl.Predictor.dll` references `System.Management.Automation.dll` at compile time with `Private=false`; **zero** PowerShell host assemblies are bundled in this portable distribution.
- **Standard .NET / WPF / Windows SDK libraries** — Provided by the installed .NET 10 Desktop Runtime and Windows OS.
