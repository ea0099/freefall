<#
.SYNOPSIS
  Build Freefall.exe, the Windows app window, with the C# compiler that is
  part of Windows (.NET Framework 4.8). No download, no packages.

.EXAMPLE
  pwsh clients/windows/app/build-app.ps1 -OutDir clients/windows/app/out
#>
param([Parameter(Mandatory = $true)] [string] $OutDir)

$ErrorActionPreference = "Stop"
$Csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $Csc)) { throw "no C# compiler at $Csc (.NET Framework 4.8 is part of Windows 10 and 11)" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$Refs = "System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll", "System.Security.dll", "System.Web.Extensions.dll"
& $Csc /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ /codepage:65001 `
  "/out:$(Join-Path $OutDir 'Freefall.exe')" ($Refs | ForEach-Object { "/r:$_" }) (Join-Path $PSScriptRoot "Freefall.cs")
if ($LASTEXITCODE -ne 0) { throw "building Freefall.exe failed" }
