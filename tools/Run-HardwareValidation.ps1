#Requires -Version 5.1
<#
.SYNOPSIS
    Runs read-only hardware validation for Cadence across DX11, DX12, OpenGL, and Vulkan sandboxes
    and captures WPF Control Center screenshots.

.DESCRIPTION
    Safety guardrails:
    - NEVER changes live monitor refresh rates.
    - NEVER injects into system or user processes.
    - Only loads Cadence.Hook.x64.dll into the 4 self-authored sandbox EXEs inside -KitDir.
    - Compatible with both Windows PowerShell 5.1 and PowerShell 7+.
#>
[CmdletBinding()]
param(
    [string]$KitDir = $PSScriptRoot,
    [string]$OutputDir = (Join-Path $PSScriptRoot ("validation-results-" + (Get-Date -Format "yyyyMMdd-HHmmss"))),
    [int]$Frames = 240,
    [switch]$SkipUiScreenshots,
    [switch]$SkipSandboxes,
    [switch]$EnableDebugLayer,
    [string[]]$Apis = @("DX11", "DX12", "OpenGL", "Vulkan"),
    [int[]]$Targets = @(60, 40, 30)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Frames -lt 1) {
    throw "Parameter -Frames must be at least 1 (got $Frames)."
}

if ([string]::IsNullOrWhiteSpace($KitDir)) {
    $KitDir = (Get-Location).Path
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $KitDir ("validation-results-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
}

$KitDir = [System.IO.Path]::GetFullPath($KitDir.TrimEnd('\', '/'))
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir.TrimEnd('\', '/'))
$ScreenshotsDir = Join-Path $OutputDir "screenshots"
$RunsDir = Join-Path $OutputDir "runs"
$ZipPath = $OutputDir + ".zip"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
New-Item -ItemType Directory -Path $ScreenshotsDir -Force | Out-Null
New-Item -ItemType Directory -Path $RunsDir -Force | Out-Null

# Protocol constants matching native/Cadence.Hook/include/cadence/ipc_protocol.h
$FlagEnableOverlay = [uint32]4            # 1 << 2
$FlagEnableResourceInspector = [uint32]512 # 1 << 9
$FlagEnableGpuTimestamps = [uint32]1024    # 1 << 10

$ApiIdDx11 = [uint32]1
$ApiIdDx12 = [uint32]2
$ApiIdVulkan = [uint32]3
$ApiIdOpenGL = [uint32]4

$PerRunTimeoutMs = 45000

function Write-Utf8File {
    param(
        [string]$Path,
        [string]$Content
    )
    [System.IO.File]::WriteAllText($Path, $Content, $Utf8NoBom)
}

function Format-ProcessArgument {
    param([string]$Arg)
    if ([string]::IsNullOrEmpty($Arg)) {
        return '""'
    }
    if ($Arg -notmatch '[\s"]') {
        return $Arg
    }
    $escaped = $Arg -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Get-ApiName {
    param([uint32]$ApiId)
    switch ($ApiId) {
        1 { return "DX11" }
        2 { return "DX12" }
        3 { return "Vulkan" }
        4 { return "OpenGL" }
        default { return "Unknown($ApiId)" }
    }
}

function Get-GpuExecStatusName {
    param([uint32]$Status)
    switch ($Status) {
        0 { return "NotInstrumented" }
        1 { return "Available" }
        2 { return "Unsupported" }
        3 { return "Unavailable" }
        4 { return "InvalidSample" }
        5 { return "Disjoint" }
        6 { return "DeviceRemoved" }
        default { return "Unknown($Status)" }
    }
}

function Format-PresentDiagFlags {
    param([uint32]$Flags)
    if ($Flags -eq 0) {
        return "0x00 (None)"
    }
    $names = New-Object System.Collections.Generic.List[string]
    if (($Flags -band 1) -ne 0) { $names.Add("HasSample") }
    if (($Flags -band 2) -ne 0) { $names.Add("SwapChainIntercepted") }
    if (($Flags -band 4) -ne 0) { $names.Add("SwapChainAllowTearing") }
    if (($Flags -band 8) -ne 0) { $names.Add("PresentAllowTearing") }
    if (($Flags -band 16) -ne 0) { $names.Add("ExclusiveFullscreen") }
    if (($Flags -band 32) -ne 0) { $names.Add("WaitableSwapChainActive") }
    if (($Flags -band 64) -ne 0) { $names.Add("ScanoutHardwareStats") }
    if (($Flags -band 128) -ne 0) { $names.Add("FlipUpgraded") }
    $hex = "0x{0:X2}" -f $Flags
    if ($names.Count -eq 0) {
        return $hex
    }
    return "$hex (" + ($names -join "|") + ")"
}

function Test-ApiSelected {
    param(
        [string[]]$SelectedApis,
        [string]$ApiName
    )
    foreach ($entry in @($SelectedApis)) {
        if ($null -ne $entry -and $entry.Trim().Equals($ApiName, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Get-ScopedTargets {
    param(
        [int[]]$DefaultTargets,
        [int[]]$RequestedTargets
    )
    $filtered = @($RequestedTargets | Where-Object { $DefaultTargets -contains $_ })
    if ($filtered.Count -gt 0) {
        return $filtered
    }
    return @($RequestedTargets)
}

function Get-SafePropertyValue {
    param(
        [object]$Obj,
        [string]$Name,
        [object]$Default = $null
    )
    if ($null -eq $Obj) {
        return $Default
    }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop) {
        return $Default
    }
    return $prop.Value
}

Write-Host "=== Cadence Hardware Validation Runner ===" -ForegroundColor Cyan
Write-Host "KitDir    : $KitDir"
Write-Host "OutputDir : $OutputDir"
Write-Host "Frames    : $Frames"
Write-Host "APIs      : $($Apis -join ', ')"
Write-Host "Targets   : $($Targets -join ', ')"
Write-Host "Safety    : Read-only display inventory; no refresh-rate changes; self-authored sandboxes only."
Write-Host ""

# ==============================================================================
# Part 1 - Read-only System & Display Inventory
# ==============================================================================
Write-Host "[Part 1] Collecting read-only system & display inventory..." -ForegroundColor Yellow

$osInfo = [ordered]@{ caption = ""; version = ""; build = ""; architecture = "" }
try {
    $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop | Select-Object -First 1
    if ($null -ne $os) {
        $osInfo.caption = [string]$os.Caption
        $osInfo.version = [string]$os.Version
        $osInfo.build = [string]$os.BuildNumber
        $osInfo.architecture = [string]$os.OSArchitecture
    }
} catch {
    Write-Warning ("Could not query Win32_OperatingSystem: " + $_.Exception.Message)
}

$cpuInfo = New-Object System.Collections.Generic.List[object]
try {
    foreach ($cpu in @(Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop)) {
        $cpuInfo.Add([ordered]@{
            name = [string]$cpu.Name
            cores = [int]$cpu.NumberOfCores
            logicalProcessors = [int]$cpu.NumberOfLogicalProcessors
        })
    }
} catch {
    Write-Warning ("Could not query Win32_Processor: " + $_.Exception.Message)
}

$gpuInfo = New-Object System.Collections.Generic.List[object]
try {
    foreach ($gpu in @(Get-CimInstance -ClassName Win32_VideoController -ErrorAction Stop)) {
        $driverDateStr = ""
        if ($null -ne $gpu.DriverDate) {
            try { $driverDateStr = ([datetime]$gpu.DriverDate).ToString("yyyy-MM-dd") } catch { $driverDateStr = [string]$gpu.DriverDate }
        }
        $gpuInfo.Add([ordered]@{
            name = [string]$gpu.Name
            driverVersion = [string]$gpu.DriverVersion
            driverDate = $driverDateStr
            adapterCompatibility = [string]$gpu.AdapterCompatibility
            currentRefreshRate = $gpu.CurrentRefreshRate
            videoModeDescription = [string]$gpu.VideoModeDescription
            adapterRamBytes = $gpu.AdapterRAM
        })
    }
} catch {
    Write-Warning ("Could not query Win32_VideoController: " + $_.Exception.Message)
}

$screensInfo = New-Object System.Collections.Generic.List[object]
$systemDpiX = $null
$systemDpiY = $null
try {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop

    $gfx = $null
    try {
        $gfx = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
        $systemDpiX = [int]$gfx.DpiX
        $systemDpiY = [int]$gfx.DpiY
    } catch {
        $systemDpiX = $null
        $systemDpiY = $null
    } finally {
        if ($null -ne $gfx) {
            $gfx.Dispose()
        }
    }

    foreach ($scr in @([System.Windows.Forms.Screen]::AllScreens)) {
        $scalePct = $null
        if ($null -ne $systemDpiX) {
            $scalePct = [int][Math]::Round(($systemDpiX / 96.0) * 100.0)
        }
        $screensInfo.Add([ordered]@{
            deviceName = [string]$scr.DeviceName
            primary = [bool]$scr.Primary
            bitsPerPixel = [int]$scr.BitsPerPixel
            bounds = [ordered]@{
                x = [int]$scr.Bounds.X
                y = [int]$scr.Bounds.Y
                width = [int]$scr.Bounds.Width
                height = [int]$scr.Bounds.Height
            }
            workingArea = [ordered]@{
                x = [int]$scr.WorkingArea.X
                y = [int]$scr.WorkingArea.Y
                width = [int]$scr.WorkingArea.Width
                height = [int]$scr.WorkingArea.Height
            }
            dpiX = $systemDpiX
            dpiY = $systemDpiY
            scalePercent = $scalePct
        })
    }
} catch {
    Write-Warning ("Could not query System.Windows.Forms.Screen / DPI: " + $_.Exception.Message)
}

$kitFiles = [ordered]@{
    cadenceExe = (Test-Path -LiteralPath (Join-Path $KitDir "Cadence.exe"))
    hookDll = (Test-Path -LiteralPath (Join-Path $KitDir "Cadence.Hook.x64.dll"))
    rriSandboxD3D11 = (Test-Path -LiteralPath (Join-Path $KitDir "RriSandboxD3D11.exe"))
    sandboxD3D12 = (Test-Path -LiteralPath (Join-Path $KitDir "SandboxD3D12.exe"))
    sandboxOpenGL = (Test-Path -LiteralPath (Join-Path $KitDir "SandboxOpenGL.exe"))
    sandboxVulkan = (Test-Path -LiteralPath (Join-Path $KitDir "SandboxVulkan.exe"))
}

$systemInfo = [ordered]@{
    collectedUtc = (Get-Date).ToUniversalTime().ToString("o")
    computerName = [string]$env:COMPUTERNAME
    powerShellVersion = $PSVersionTable.PSVersion.ToString()
    powerShellEdition = [string](Get-SafePropertyValue -Obj $PSVersionTable -Name "PSEdition" -Default "Desktop")
    os = $osInfo
    cpus = $cpuInfo
    gpus = $gpuInfo
    dpi = [ordered]@{ x = $systemDpiX; y = $systemDpiY }
    screens = $screensInfo
    kitFiles = $kitFiles
}

$systemInfoPath = Join-Path $OutputDir "system-info.json"
Write-Utf8File -Path $systemInfoPath -Content ($systemInfo | ConvertTo-Json -Depth 8)
Write-Host "  Saved $systemInfoPath" -ForegroundColor Green

# ==============================================================================
# Part 2 - Real WPF Control Center Screenshots
# ==============================================================================
$screenshots = New-Object System.Collections.Generic.List[object]

if ($SkipUiScreenshots) {
    Write-Host "[Part 2] Skipping UI screenshots (-SkipUiScreenshots)." -ForegroundColor DarkGray
} else {
    Write-Host "[Part 2] Capturing WPF Control Center screenshots..." -ForegroundColor Yellow

    $existingCadence = @(Get-Process -Name "Cadence" -ErrorAction SilentlyContinue)
    $cadenceExePath = Join-Path $KitDir "Cadence.exe"

    if ($existingCadence.Count -gt 0) {
        Write-Warning "Cadence.exe is already running (PID(s): $(($existingCadence | ForEach-Object { $_.Id }) -join ', ')). Skipping UI capture to avoid interfering with the active session."
        $screenshots.Add([ordered]@{
            file = ""
            size = ""
            status = "SKIPPED"
            method = "None"
            note = "Cadence.exe was already running"
        })
    } elseif (-not (Test-Path -LiteralPath $cadenceExePath)) {
        Write-Warning "Cadence.exe not found at '$cadenceExePath'. Skipping UI screenshots."
        $screenshots.Add([ordered]@{
            file = ""
            size = ""
            status = "SKIPPED"
            method = "None"
            note = "Cadence.exe not found in KitDir"
        })
    } else {
        if (-not ("CadenceUiCapture" -as [type])) {
            $uiCaptureSource = @"
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

public static class CadenceUiCapture
{
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    private static bool LooksUniformOrBlank(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
        {
            return true;
        }
        int stepX = Math.Max(1, w / 16);
        int stepY = Math.Max(1, h / 16);
        Color first = bmp.GetPixel(0, 0);
        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                Color c = bmp.GetPixel(x, y);
                if (c.A != first.A || c.R != first.R || c.G != first.G || c.B != first.B)
                {
                    return false;
                }
            }
        }
        return true;
    }

    public static string CaptureWindow(IntPtr hwnd, int width, int height, string outputPath, int settleMs)
    {
        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("Window handle is zero.");
        }

        ShowWindow(hwnd, SW_RESTORE);
        SetWindowPos(hwnd, IntPtr.Zero, 20, 20, width, height, SWP_NOZORDER | SWP_SHOWWINDOW);
        SetForegroundWindow(hwnd);
        if (settleMs > 0)
        {
            Thread.Sleep(settleMs);
        }

        RECT rect;
        if (!GetWindowRect(hwnd, out rect))
        {
            throw new InvalidOperationException("GetWindowRect failed.");
        }

        int captureW = rect.Right - rect.Left;
        int captureH = rect.Bottom - rect.Top;
        if (captureW <= 0) { captureW = width; }
        if (captureH <= 0) { captureH = height; }

        string method = "PrintWindow";
        using (Bitmap bmp = new Bitmap(captureW, captureH, PixelFormat.Format32bppArgb))
        {
            bool printed = false;
            using (Graphics g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                try
                {
                    printed = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            if (!printed || LooksUniformOrBlank(bmp))
            {
                method = "CopyFromScreen";
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(captureW, captureH), CopyPixelOperation.SourceCopy);
                }
            }

            bmp.Save(outputPath, ImageFormat.Png);
        }

        return method;
    }
}
"@
            Add-Type -TypeDefinition $uiCaptureSource -ReferencedAssemblies @("System.Drawing", "System.Windows.Forms")
        }

        $uiProc = $null
        try {
            $uiProc = Start-Process -FilePath $cadenceExePath -WorkingDirectory $KitDir -PassThru
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $hwnd = [IntPtr]::Zero
            while ($sw.ElapsedMilliseconds -lt 15000) {
                if ($uiProc.HasExited) {
                    throw "Cadence.exe exited prematurely with code $($uiProc.ExitCode)."
                }
                $uiProc.Refresh()
                $hwnd = $uiProc.MainWindowHandle
                if ($hwnd -ne [IntPtr]::Zero) {
                    break
                }
                Start-Sleep -Milliseconds 250
            }

            if ($hwnd -eq [IntPtr]::Zero) {
                throw "Timed out waiting 15s for Cadence.exe main window handle."
            }

            Start-Sleep -Milliseconds 1000

            $captureSizes = @(
                @{ Width = 980; Height = 780; Name = "cadence-ui-980x780.png" },
                @{ Width = 880; Height = 640; Name = "cadence-ui-880x640.png" },
                @{ Width = 1280; Height = 860; Name = "cadence-ui-1280x860.png" }
            )

            foreach ($sz in $captureSizes) {
                $targetPng = Join-Path $ScreenshotsDir $sz.Name
                $sizeLabel = "$($sz.Width)x$($sz.Height)"
                try {
                    $methodUsed = [CadenceUiCapture]::CaptureWindow($hwnd, [int]$sz.Width, [int]$sz.Height, $targetPng, 800)
                    Write-Host "  Captured $sizeLabel -> $($sz.Name) ($methodUsed)" -ForegroundColor Green
                    $screenshots.Add([ordered]@{
                        file = "screenshots/$($sz.Name)"
                        size = $sizeLabel
                        status = "PASS"
                        method = $methodUsed
                        note = ""
                    })
                } catch {
                    Write-Warning ("Failed to capture " + $sizeLabel + ": " + $_.Exception.Message)
                    $screenshots.Add([ordered]@{
                        file = "screenshots/$($sz.Name)"
                        size = $sizeLabel
                        status = "FAIL"
                        method = "None"
                        note = $_.Exception.Message
                    })
                }
            }
        } catch {
            Write-Warning ("UI screenshot capture encountered an error: " + $_.Exception.Message)
            $screenshots.Add([ordered]@{
                file = ""
                size = "all"
                status = "FAIL"
                method = "None"
                note = $_.Exception.Message
            })
        } finally {
            if ($null -ne $uiProc) {
                try {
                    $uiProc.Refresh()
                    if (-not $uiProc.HasExited) {
                        $null = $uiProc.CloseMainWindow()
                        if (-not $uiProc.WaitForExit(5000)) {
                            Stop-Process -Id $uiProc.Id -Force -ErrorAction SilentlyContinue
                        }
                    }
                } catch {
                    Write-Warning ("Cleanup warning while closing Cadence.exe: " + $_.Exception.Message)
                }
                Start-Sleep -Milliseconds 500
            }
        }
    }
}

# ==============================================================================
# Part 3 - Embedded C# IPC Host + Multi-API Matrix
# ==============================================================================
$results = New-Object System.Collections.Generic.List[object]

if ($SkipSandboxes) {
    Write-Host "[Part 3] Skipping sandbox runs (-SkipSandboxes)." -ForegroundColor DarkGray
} else {
    Write-Host "[Part 3] Running multi-API sandbox validation matrix..." -ForegroundColor Yellow

    if (-not ("CadenceValidationIpcHost" -as [type])) {
        $ipcHostSource = @"
using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

public sealed class CadenceIpcTelemetry
{
    public uint HookedPid { get; set; }
    public uint GraphicsApi { get; set; }
    public ulong FrameCount { get; set; }
    public ulong LastFrameTimeUs { get; set; }
    public uint AvgFpsX100 { get; set; }
    public uint ActiveFlags { get; set; }
    public ulong HeartbeatMs { get; set; }
    public ulong LastWorkTimeUs { get; set; }
    public ulong AvgWorkTimeUs { get; set; }
    public ulong P99FrameTimeUs { get; set; }
    public uint OnePercentLowX100 { get; set; }
    public uint HitchCount { get; set; }
    public uint BudgetOverrunCount { get; set; }
    public uint HeadroomPercentX10 { get; set; }
    public uint FrametimeJitterUs { get; set; }
    public uint ScanoutJudderCount { get; set; }
    public uint ScanoutJitterUs { get; set; }
    public uint GpuWaitTimeUs { get; set; }
    public uint ActiveSyncInterval { get; set; }
    public uint GpuExecTimeUs { get; set; }
    public uint GpuExecStatus { get; set; }
    public uint PresentDiagFlags { get; set; }
    public uint RawSyncInterval { get; set; }
    public uint AvgScanoutIntervalUs { get; set; }
}

public sealed class CadenceValidationIpcHost : IDisposable
{
    public const uint IpcMagic = 0x434D5031u;
    public const uint IpcVersion = 1u;
    public const string SharedMemoryName = "Local\\Cadence_IPC_v1";
    public const int BlockSize = 256;

    private MemoryMappedFile _mmf;
    private MemoryMappedViewAccessor _accessor;
    private bool _disposed;

    public CadenceValidationIpcHost()
    {
        _mmf = MemoryMappedFile.CreateOrOpen(SharedMemoryName, BlockSize, MemoryMappedFileAccess.ReadWrite);
        _accessor = _mmf.CreateViewAccessor(0, BlockSize, MemoryMappedFileAccess.ReadWrite);
        _accessor.Write(0, IpcMagic);
        _accessor.Write(4, IpcVersion);
        Thread.MemoryBarrier();
    }

    public void ResetTelemetry()
    {
        ThrowIfDisposed();
        byte[] zeros40 = new byte[40]; // bytes 32..71
        byte[] zeros44 = new byte[44]; // bytes 96..139
        byte[] zeros16 = new byte[16]; // bytes 188..203
        byte[] zeros20 = new byte[20]; // bytes 216..235
        _accessor.WriteArray(32, zeros40, 0, zeros40.Length);
        _accessor.WriteArray(96, zeros44, 0, zeros44.Length);
        _accessor.WriteArray(188, zeros16, 0, zeros16.Length);
        _accessor.WriteArray(216, zeros20, 0, zeros20.Length);
        Thread.MemoryBarrier();
    }

    public void WriteConfig(uint targetPid, uint targetFpsNum, uint targetFpsDen, uint pacingMode, uint flags, uint targetSyncInterval)
    {
        ThrowIfDisposed();
        uint seq = _accessor.ReadUInt32(8);
        if ((seq & 1u) != 0u)
        {
            seq = seq + 1u;
        }
        // Odd sequence signals write in progress
        _accessor.Write(8, seq + 1u);
        Thread.MemoryBarrier();

        _accessor.Write(0, IpcMagic);
        _accessor.Write(4, IpcVersion);
        _accessor.Write(12, targetPid);
        _accessor.Write(16, targetFpsNum);
        _accessor.Write(20, targetFpsDen);
        _accessor.Write(24, pacingMode);
        _accessor.Write(28, flags);
        _accessor.Write(184, targetSyncInterval);

        Thread.MemoryBarrier();
        // Even sequence publishes completed config
        _accessor.Write(8, seq + 2u);
        Thread.MemoryBarrier();
    }

    public CadenceIpcTelemetry ReadTelemetry()
    {
        ThrowIfDisposed();
        Thread.MemoryBarrier();
        CadenceIpcTelemetry t = new CadenceIpcTelemetry();
        t.HookedPid = _accessor.ReadUInt32(32);
        t.GraphicsApi = _accessor.ReadUInt32(36);
        t.FrameCount = _accessor.ReadUInt64(40);
        t.LastFrameTimeUs = _accessor.ReadUInt64(48);
        t.AvgFpsX100 = _accessor.ReadUInt32(56);
        t.ActiveFlags = _accessor.ReadUInt32(60);
        t.HeartbeatMs = _accessor.ReadUInt64(64);
        t.LastWorkTimeUs = _accessor.ReadUInt64(96);
        t.AvgWorkTimeUs = _accessor.ReadUInt64(104);
        t.P99FrameTimeUs = _accessor.ReadUInt64(112);
        t.OnePercentLowX100 = _accessor.ReadUInt32(120);
        t.HitchCount = _accessor.ReadUInt32(124);
        t.BudgetOverrunCount = _accessor.ReadUInt32(128);
        t.HeadroomPercentX10 = _accessor.ReadUInt32(132);
        t.FrametimeJitterUs = _accessor.ReadUInt32(136);
        t.ScanoutJudderCount = _accessor.ReadUInt32(188);
        t.ScanoutJitterUs = _accessor.ReadUInt32(192);
        t.GpuWaitTimeUs = _accessor.ReadUInt32(196);
        t.ActiveSyncInterval = _accessor.ReadUInt32(200);
        t.GpuExecTimeUs = _accessor.ReadUInt32(216);
        t.GpuExecStatus = _accessor.ReadUInt32(220);
        t.PresentDiagFlags = _accessor.ReadUInt32(224);
        t.RawSyncInterval = _accessor.ReadUInt32(228);
        t.AvgScanoutIntervalUs = _accessor.ReadUInt32(232);
        return t;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException("CadenceValidationIpcHost");
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_accessor != null)
            {
                _accessor.Dispose();
                _accessor = null;
            }
            if (_mmf != null)
            {
                _mmf.Dispose();
                _mmf = null;
            }
        }
    }
}
"@
        Add-Type -TypeDefinition $ipcHostSource
    }

    $hookDllPath = Join-Path $KitDir "Cadence.Hook.x64.dll"
    $hookDllExists = Test-Path -LiteralPath $hookDllPath
    if (-not $hookDllExists) {
        Write-Warning "Cadence.Hook.x64.dll not found at '$hookDllPath'. Sandbox scenarios will be recorded as SKIPPED."
    }

    $scenarios = New-Object System.Collections.Generic.List[object]

    if (Test-ApiSelected -SelectedApis $Apis -ApiName "DX11") {
        foreach ($fps in @($Targets)) {
            $scenarios.Add([ordered]@{
                Name = "DX11_${fps}fps"
                ApiLabel = "DX11"
                ExpectedApi = $ApiIdDx11
                ExeName = "RriSandboxD3D11.exe"
                TargetFps = [int]$fps
                Frames = [int]$Frames
                ResizeAt = 90
                Flags = ($FlagEnableOverlay -bor $FlagEnableGpuTimestamps)
                ExportRri = $false
                AllowDebugFlag = $true
                ForbidAvailableGpuExec = $false
            })
        }
    }

    if ((Test-ApiSelected -SelectedApis $Apis -ApiName "DX11") -or (Test-ApiSelected -SelectedApis $Apis -ApiName "DX11-RRI")) {
        $scenarios.Add([ordered]@{
            Name = "DX11-RRI_60fps"
            ApiLabel = "DX11-RRI"
            ExpectedApi = $ApiIdDx11
            ExeName = "RriSandboxD3D11.exe"
            TargetFps = 60
            Frames = [Math]::Max($Frames, 240)
            ResizeAt = 120
            Flags = ($FlagEnableOverlay -bor $FlagEnableResourceInspector -bor $FlagEnableGpuTimestamps)
            ExportRri = $true
            AllowDebugFlag = $true
            ForbidAvailableGpuExec = $false
        })
    }

    if (Test-ApiSelected -SelectedApis $Apis -ApiName "DX12") {
        foreach ($fps in @($Targets)) {
            $scenarios.Add([ordered]@{
                Name = "DX12_${fps}fps"
                ApiLabel = "DX12"
                ExpectedApi = $ApiIdDx12
                ExeName = "SandboxD3D12.exe"
                TargetFps = [int]$fps
                Frames = [int]$Frames
                ResizeAt = 90
                Flags = ($FlagEnableOverlay -bor $FlagEnableGpuTimestamps)
                ExportRri = $false
                AllowDebugFlag = $true
                ForbidAvailableGpuExec = $false
            })
        }
    }

    if (Test-ApiSelected -SelectedApis $Apis -ApiName "OpenGL") {
        $glTargets = Get-ScopedTargets -DefaultTargets @(60, 40) -RequestedTargets $Targets
        foreach ($fps in @($glTargets)) {
            $scenarios.Add([ordered]@{
                Name = "OpenGL_${fps}fps"
                ApiLabel = "OpenGL"
                ExpectedApi = $ApiIdOpenGL
                ExeName = "SandboxOpenGL.exe"
                TargetFps = [int]$fps
                Frames = [int]$Frames
                ResizeAt = 90
                Flags = ($FlagEnableOverlay -bor $FlagEnableGpuTimestamps)
                ExportRri = $false
                AllowDebugFlag = $false
                ForbidAvailableGpuExec = $true
            })
        }
    }

    if (Test-ApiSelected -SelectedApis $Apis -ApiName "Vulkan") {
        $vkTargets = Get-ScopedTargets -DefaultTargets @(60, 40) -RequestedTargets $Targets
        foreach ($fps in @($vkTargets)) {
            $scenarios.Add([ordered]@{
                Name = "Vulkan_${fps}fps"
                ApiLabel = "Vulkan"
                ExpectedApi = $ApiIdVulkan
                ExeName = "SandboxVulkan.exe"
                TargetFps = [int]$fps
                Frames = [int]$Frames
                ResizeAt = 90
                Flags = ($FlagEnableOverlay -bor $FlagEnableGpuTimestamps)
                ExportRri = $false
                AllowDebugFlag = $false
                ForbidAvailableGpuExec = $true
            })
        }
    }

    $ipc = New-Object CadenceValidationIpcHost
    try {
        foreach ($sc in $scenarios) {
            $exePath = Join-Path $KitDir $sc.ExeName
            $logPath = Join-Path $RunsDir ($sc.Name + ".log")
            $metricsPath = Join-Path $RunsDir ($sc.Name + ".metrics.json")
            $rriPath = Join-Path $RunsDir ($sc.Name + ".rri.json")

            $notes = New-Object System.Collections.Generic.List[string]

            if (-not $hookDllExists) {
                Write-Host "  [$($sc.Name)] SKIPPED (missing Cadence.Hook.x64.dll)" -ForegroundColor DarkYellow
                $results.Add([ordered]@{
                    scenario = $sc.Name
                    api = $sc.ApiLabel
                    targetFps = $sc.TargetFps
                    actualFps = 0.0
                    onePercentLowFps = 0.0
                    medianMs = 0.0
                    p99Ms = 0.0
                    jitterUs = 0
                    gpuExecUs = 0
                    gpuExecStatus = "NotRun"
                    gpuExecStatusCode = -1
                    presentDiag = "0x00 (None)"
                    presentDiagFlags = 0
                    rawSyncInterval = 0
                    activeSyncInterval = 0
                    avgScanoutIntervalUs = 0
                    frameCount = 0
                    hookedPid = 0
                    observedApi = "None"
                    exitCode = $null
                    resized = $false
                    rriValid = $null
                    status = "SKIPPED"
                    notes = "Missing Cadence.Hook.x64.dll"
                    logFile = ""
                    metricsFile = ""
                })
                continue
            }

            if (-not (Test-Path -LiteralPath $exePath)) {
                Write-Host "  [$($sc.Name)] SKIPPED (missing $($sc.ExeName))" -ForegroundColor DarkYellow
                $results.Add([ordered]@{
                    scenario = $sc.Name
                    api = $sc.ApiLabel
                    targetFps = $sc.TargetFps
                    actualFps = 0.0
                    onePercentLowFps = 0.0
                    medianMs = 0.0
                    p99Ms = 0.0
                    jitterUs = 0
                    gpuExecUs = 0
                    gpuExecStatus = "NotRun"
                    gpuExecStatusCode = -1
                    presentDiag = "0x00 (None)"
                    presentDiagFlags = 0
                    rawSyncInterval = 0
                    activeSyncInterval = 0
                    avgScanoutIntervalUs = 0
                    frameCount = 0
                    hookedPid = 0
                    observedApi = "None"
                    exitCode = $null
                    resized = $false
                    rriValid = $null
                    status = "SKIPPED"
                    notes = "Missing $($sc.ExeName)"
                    logFile = ""
                    metricsFile = ""
                })
                continue
            }

            # Reset telemetry and publish wildcard config (target_pid = 0, HybridWait = 0, sync_interval = 0)
            $ipc.ResetTelemetry()
            $ipc.WriteConfig([uint32]0, [uint32]$sc.TargetFps, [uint32]1, [uint32]0, [uint32]$sc.Flags, [uint32]0)

            $argList = New-Object System.Collections.Generic.List[string]
            $argList.Add("--frames")
            $argList.Add([string]$sc.Frames)
            $argList.Add("--resize-at")
            $argList.Add([string]$sc.ResizeAt)
            $argList.Add("--sync-interval")
            $argList.Add("0")
            $argList.Add("--load-hook")
            $argList.Add($hookDllPath)
            $argList.Add("--metrics-json")
            $argList.Add($metricsPath)
            if ($sc.ExportRri) {
                $argList.Add("--export-rri")
                $argList.Add($rriPath)
            }
            if ($EnableDebugLayer -and $sc.AllowDebugFlag) {
                $argList.Add("--debug")
            }

            $argString = ($argList | ForEach-Object { Format-ProcessArgument $_ }) -join " "
            Write-Host "  [$($sc.Name)] Running $($sc.ExeName) ($($sc.TargetFps) FPS, $($sc.Frames) frames)..." -ForegroundColor Cyan

            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $exePath
            $psi.Arguments = $argString
            $psi.WorkingDirectory = $KitDir
            $psi.UseShellExecute = $false
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.CreateNoWindow = $false

            $proc = New-Object System.Diagnostics.Process
            $proc.StartInfo = $psi

            $timedOut = $false
            $exitCode = $null
            $stdoutText = ""
            $stderrText = ""
            $bestTelemetry = $null
            $bestFrameCount = [uint64]0
            $bestHeartbeat = [uint64]0
            $procPid = 0

            try {
                $started = $proc.Start()
                if (-not $started) {
                    throw "Process.Start() returned false."
                }
                $procPid = $proc.Id

                $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
                $stderrTask = $proc.StandardError.ReadToEndAsync()

                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                while (-not $proc.HasExited) {
                    $snap = $ipc.ReadTelemetry()
                    if ($snap.HookedPid -eq [uint32]$procPid -and $snap.HeartbeatMs -gt 0) {
                        if ($null -eq $bestTelemetry -or $snap.FrameCount -gt $bestFrameCount -or ($snap.FrameCount -eq $bestFrameCount -and $snap.HeartbeatMs -ge $bestHeartbeat)) {
                            $bestTelemetry = $snap
                            $bestFrameCount = $snap.FrameCount
                            $bestHeartbeat = $snap.HeartbeatMs
                        }
                    }

                    if ($sw.ElapsedMilliseconds -ge $PerRunTimeoutMs) {
                        $timedOut = $true
                        try { $proc.Kill() } catch { }
                        break
                    }
                    Start-Sleep -Milliseconds 50
                }

                # One final telemetry read after exit
                $finalSnap = $ipc.ReadTelemetry()
                if ($finalSnap.HookedPid -eq [uint32]$procPid -and $finalSnap.HeartbeatMs -gt 0) {
                    if ($null -eq $bestTelemetry -or $finalSnap.FrameCount -gt $bestFrameCount -or ($finalSnap.FrameCount -eq $bestFrameCount -and $finalSnap.HeartbeatMs -ge $bestHeartbeat)) {
                        $bestTelemetry = $finalSnap
                        $bestFrameCount = $finalSnap.FrameCount
                        $bestHeartbeat = $finalSnap.HeartbeatMs
                    }
                }

                $null = $proc.WaitForExit(5000)
                if (-not $timedOut) {
                    $exitCode = [int]$proc.ExitCode
                }
                try {
                    if ($stdoutTask.Wait(2000)) {
                        $stdoutText = $stdoutTask.Result
                    }
                } catch {
                    $stdoutText = ""
                }
                try {
                    if ($stderrTask.Wait(2000)) {
                        $stderrText = $stderrTask.Result
                    }
                } catch {
                    $stderrText = ""
                }
            } catch {
                $notes.Add("Launch error: " + $_.Exception.Message)
            } finally {
                if ($null -ne $proc) {
                    $proc.Dispose()
                }
            }

            $combinedLog = "=== COMMAND ===`r`n$exePath $argString`r`n`r`n=== STDOUT ===`r`n$stdoutText`r`n`r`n=== STDERR ===`r`n$stderrText`r`n"
            Write-Utf8File -Path $logPath -Content $combinedLog

            $metrics = $null
            if (Test-Path -LiteralPath $metricsPath) {
                try {
                    $metricsRaw = [System.IO.File]::ReadAllText($metricsPath, $Utf8NoBom)
                    $metrics = $metricsRaw | ConvertFrom-Json
                } catch {
                    $notes.Add("Failed to parse metrics JSON: " + $_.Exception.Message)
                }
            }

            $medianMs = 0.0
            $p99Ms = 0.0
            $sandboxAvgFps = 0.0
            $resized = $false
            if ($null -ne $metrics) {
                $medianMs = [double](Get-SafePropertyValue -Obj $metrics -Name "medianFrameMs" -Default 0.0)
                $p99Ms = [double](Get-SafePropertyValue -Obj $metrics -Name "p99FrameMs" -Default 0.0)
                $sandboxAvgFps = [double](Get-SafePropertyValue -Obj $metrics -Name "avgFps" -Default 0.0)
                $resized = [bool](Get-SafePropertyValue -Obj $metrics -Name "resized" -Default $false)
                $mNote = [string](Get-SafePropertyValue -Obj $metrics -Name "note" -Default "")
                if (-not [string]::IsNullOrWhiteSpace($mNote)) {
                    $notes.Add("sandbox: $mNote")
                }
            }

            $avgFps = $sandboxAvgFps
            $onePctLow = 0.0
            $jitterUs = 0
            $gpuExecUs = 0
            $gpuExecStatusCode = -1
            $gpuExecStatusName = "None"
            $presentDiagFlags = [uint32]0
            $rawSyncInterval = [uint32]0
            $activeSyncInterval = [uint32]0
            $avgScanoutIntervalUs = [uint32]0
            $frameCount = [uint64]0
            $hookedPid = [uint32]0
            $observedApi = "None"
            $rriValid = $null

            if ($null -ne $bestTelemetry) {
                $hookedPid = $bestTelemetry.HookedPid
                $observedApi = Get-ApiName -ApiId $bestTelemetry.GraphicsApi
                $frameCount = $bestTelemetry.FrameCount
                if ($bestTelemetry.AvgFpsX100 -gt 0) {
                    $avgFps = [Math]::Round($bestTelemetry.AvgFpsX100 / 100.0, 2)
                }
                if ($bestTelemetry.OnePercentLowX100 -gt 0) {
                    $onePctLow = [Math]::Round($bestTelemetry.OnePercentLowX100 / 100.0, 2)
                }
                if ($p99Ms -le 0.0 -and $bestTelemetry.P99FrameTimeUs -gt 0) {
                    $p99Ms = [Math]::Round($bestTelemetry.P99FrameTimeUs / 1000.0, 3)
                }
                $jitterUs = [int]$bestTelemetry.FrametimeJitterUs
                $gpuExecUs = [int]$bestTelemetry.GpuExecTimeUs
                $gpuExecStatusCode = [int]$bestTelemetry.GpuExecStatus
                $gpuExecStatusName = Get-GpuExecStatusName -Status $bestTelemetry.GpuExecStatus
                $presentDiagFlags = $bestTelemetry.PresentDiagFlags
                $rawSyncInterval = $bestTelemetry.RawSyncInterval
                $activeSyncInterval = $bestTelemetry.ActiveSyncInterval
                $avgScanoutIntervalUs = $bestTelemetry.AvgScanoutIntervalUs
            }

            # Evaluate run status
            $status = "PASS"
            if ($sc.ApiLabel -eq "Vulkan" -and $exitCode -eq 77) {
                $status = "SKIPPED"
                $notes.Add("No Vulkan runtime/ICD (exit 77)")
            } elseif ($timedOut) {
                $status = "FAIL"
                $notes.Add("Timed out after $($PerRunTimeoutMs / 1000)s")
            } elseif ($null -eq $exitCode -or $exitCode -ne 0) {
                $status = "FAIL"
                $notes.Add("Non-zero exit code: $exitCode")
            } else {
                if ($null -eq $bestTelemetry) {
                    $status = "FAIL"
                    $notes.Add("No IPC telemetry captured for PID $procPid")
                } else {
                    if ($bestTelemetry.HookedPid -ne [uint32]$procPid) {
                        $status = "FAIL"
                        $notes.Add("hooked_pid=$($bestTelemetry.HookedPid) != PID=$procPid")
                    }
                    if ($bestTelemetry.GraphicsApi -ne $sc.ExpectedApi) {
                        $status = "FAIL"
                        $notes.Add("graphics_api=$($bestTelemetry.GraphicsApi) != expected=$($sc.ExpectedApi)")
                    }
                    if ($bestTelemetry.FrameCount -eq 0) {
                        $status = "FAIL"
                        $notes.Add("frame_count == 0")
                    }
                    if ($sc.ForbidAvailableGpuExec -and $bestTelemetry.GpuExecStatus -eq 1) {
                        $status = "FAIL"
                        $notes.Add("Unexpected gpu_exec_status=Available on $($sc.ApiLabel)")
                    }
                }

                if ($sc.ExportRri) {
                    if (-not (Test-Path -LiteralPath $rriPath)) {
                        $rriValid = $false
                        if ($status -eq "PASS") { $status = "WARN" }
                        $notes.Add("RRI JSON file not exported")
                    } else {
                        try {
                            $rriContent = [System.IO.File]::ReadAllText($rriPath, $Utf8NoBom)
                            $null = $rriContent | ConvertFrom-Json
                            $rriValid = $true
                        } catch {
                            $rriValid = $false
                            if ($status -eq "PASS") { $status = "WARN" }
                            $notes.Add("RRI JSON parse error: " + $_.Exception.Message)
                        }
                    }
                }

                if ($status -eq "PASS") {
                    $fpsDiff = [Math]::Abs($avgFps - [double]$sc.TargetFps)
                    if ($fpsDiff -gt 3.0) {
                        $status = "WARN"
                        $notes.Add(("FPS delta {0:F2} > 3.0 (target={1}, actual={2:F2})" -f $fpsDiff, $sc.TargetFps, $avgFps))
                    }
                }
            }

            $color = "Green"
            if ($status -eq "WARN") { $color = "Yellow" }
            elseif ($status -eq "FAIL") { $color = "Red" }
            elseif ($status -eq "SKIPPED") { $color = "DarkYellow" }

            Write-Host ("    -> {0} | Actual={1:F2} FPS | 1%Low={2:F2} | Med={3:F3} ms | P99={4:F3} ms | GPU={5}" -f $status, $avgFps, $onePctLow, $medianMs, $p99Ms, $gpuExecStatusName) -ForegroundColor $color

            $results.Add([ordered]@{
                scenario = $sc.Name
                api = $sc.ApiLabel
                targetFps = $sc.TargetFps
                actualFps = [Math]::Round($avgFps, 2)
                onePercentLowFps = [Math]::Round($onePctLow, 2)
                medianMs = [Math]::Round($medianMs, 3)
                p99Ms = [Math]::Round($p99Ms, 3)
                jitterUs = $jitterUs
                gpuExecUs = $gpuExecUs
                gpuExecStatus = $gpuExecStatusName
                gpuExecStatusCode = $gpuExecStatusCode
                presentDiag = (Format-PresentDiagFlags -Flags $presentDiagFlags)
                presentDiagFlags = [uint32]$presentDiagFlags
                rawSyncInterval = [uint32]$rawSyncInterval
                activeSyncInterval = [uint32]$activeSyncInterval
                avgScanoutIntervalUs = [uint32]$avgScanoutIntervalUs
                frameCount = [uint64]$frameCount
                hookedPid = [uint32]$hookedPid
                observedApi = $observedApi
                exitCode = $exitCode
                resized = $resized
                rriValid = $rriValid
                status = $status
                notes = ($notes -join "; ")
                logFile = "runs/$($sc.Name).log"
                metricsFile = "runs/$($sc.Name).metrics.json"
            })
        }
    } finally {
        if ($null -ne $ipc) {
            $ipc.Dispose()
        }
    }
}

# ==============================================================================
# Part 4 - Report & Archive
# ==============================================================================
Write-Host ""
Write-Host "[Part 4] Generating summary.json, VALIDATION_REPORT.md, and zip archive..." -ForegroundColor Yellow

$passCount = @($results | Where-Object { $_.status -eq "PASS" }).Count
$warnCount = @($results | Where-Object { $_.status -eq "WARN" }).Count
$failCount = @($results | Where-Object { $_.status -eq "FAIL" }).Count
$skipCount = @($results | Where-Object { $_.status -eq "SKIPPED" }).Count

$summary = [ordered]@{
    generatedUtc = (Get-Date).ToUniversalTime().ToString("o")
    kitDir = $KitDir
    outputDir = $OutputDir
    zipPath = $ZipPath
    parameters = [ordered]@{
        frames = $Frames
        apis = @($Apis)
        targets = @($Targets)
        enableDebugLayer = [bool]$EnableDebugLayer
        skipUiScreenshots = [bool]$SkipUiScreenshots
        skipSandboxes = [bool]$SkipSandboxes
    }
    counts = [ordered]@{
        pass = $passCount
        warn = $warnCount
        fail = $failCount
        skipped = $skipCount
        total = $results.Count
    }
    systemInfo = $systemInfo
    screenshots = $screenshots
    results = $results
}

$summaryPath = Join-Path $OutputDir "summary.json"
Write-Utf8File -Path $summaryPath -Content ($summary | ConvertTo-Json -Depth 10)

$md = New-Object System.Text.StringBuilder
$null = $md.AppendLine("# Cadence Hardware Validation Report")
$null = $md.AppendLine("")
$null = $md.AppendLine("- **Generated (UTC):** $($summary.generatedUtc)")
$null = $md.AppendLine("- **Kit Directory:** ``$KitDir``")
$null = $md.AppendLine("- **PowerShell:** $($systemInfo.powerShellVersion) ($($systemInfo.powerShellEdition))")
$null = $md.AppendLine("- **Results:** PASS=$passCount | WARN=$warnCount | FAIL=$failCount | SKIPPED=$skipCount")
$null = $md.AppendLine("- **Safety:** Read-only display inventory; no refresh-rate changes; only self-authored sandboxes loaded ``Cadence.Hook.x64.dll``.")
$null = $md.AppendLine("")

$null = $md.AppendLine("## System Information")
$null = $md.AppendLine("")
$null = $md.AppendLine("- **OS:** $($osInfo.caption) ($($osInfo.version), Build $($osInfo.build), $($osInfo.architecture))")
foreach ($cpu in $cpuInfo) {
    $null = $md.AppendLine("- **CPU:** $($cpu.name) ($($cpu.cores)C / $($cpu.logicalProcessors)T)")
}
foreach ($gpu in $gpuInfo) {
    $null = $md.AppendLine("- **GPU:** $($gpu.name) — Driver $($gpu.driverVersion) ($($gpu.driverDate))")
}
if ($screensInfo.Count -gt 0) {
    foreach ($scr in $screensInfo) {
        $null = $md.AppendLine("- **Display:** $($scr.deviceName) (Primary=$($scr.primary), $($scr.bounds.width)x$($scr.bounds.height), DPI=$($scr.dpiX)x$($scr.dpiY))")
    }
}
$null = $md.AppendLine("")

$null = $md.AppendLine("## UI Screenshots")
$null = $md.AppendLine("")
if ($screenshots.Count -eq 0) {
    $null = $md.AppendLine("_No screenshots captured._")
} else {
    $null = $md.AppendLine("| File | Size | Method | Status | Notes |")
    $null = $md.AppendLine("| --- | --- | --- | --- | --- |")
    foreach ($shot in $screenshots) {
        $null = $md.AppendLine("| ``$($shot.file)`` | $($shot.size) | $($shot.method) | $($shot.status) | $($shot.note) |")
    }
}
$null = $md.AppendLine("")

$null = $md.AppendLine("## Multi-API Sandbox Validation Matrix")
$null = $md.AppendLine("")
if ($results.Count -eq 0) {
    $null = $md.AppendLine("_No sandbox scenarios executed._")
} else {
    $null = $md.AppendLine("| Scenario | Target FPS | Actual FPS | 1% Low | Median ms | P99 ms | Jitter us | GPU Exec Status | PresentDiag | Status | Notes |")
    $null = $md.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- | --- | --- |")
    foreach ($r in $results) {
        $safeNotes = ([string]$r.notes).Replace("|", "/")
        $rowLine = "| {0} | {1} | {2:F2} | {3:F2} | {4:F3} | {5:F3} | {6} | {7} | {8} | **{9}** | {10} |" -f `
            $r.scenario, $r.targetFps, $r.actualFps, $r.onePercentLowFps, $r.medianMs, $r.p99Ms, $r.jitterUs, $r.gpuExecStatus, $r.presentDiag, $r.status, $safeNotes
        $null = $md.AppendLine($rowLine)
    }
}
$null = $md.AppendLine("")

$reportPath = Join-Path $OutputDir "VALIDATION_REPORT.md"
Write-Utf8File -Path $reportPath -Content $md.ToString()

Compress-Archive -Path $OutputDir -DestinationPath $ZipPath -Force

Write-Host ""
Write-Host "=== Validation Summary ===" -ForegroundColor Cyan
if ($results.Count -gt 0) {
    $results | ForEach-Object {
        New-Object PSObject -Property ([ordered]@{
            Scenario = $_.scenario
            Target = $_.targetFps
            Actual = $_.actualFps
            Low1Pct = $_.onePercentLowFps
            MedianMs = $_.medianMs
            P99Ms = $_.p99Ms
            JitterUs = $_.jitterUs
            GpuExec = $_.gpuExecStatus
            Status = $_.status
        })
    } | Format-Table -AutoSize
}

Write-Host ("Totals : PASS={0}  WARN={1}  FAIL={2}  SKIPPED={3}" -f $passCount, $warnCount, $failCount, $skipCount) -ForegroundColor Cyan
Write-Host "Report : $reportPath" -ForegroundColor Green
Write-Host "Archive: $ZipPath" -ForegroundColor Green
Write-Host ""
Write-Host "Next step: Upload the following archive back into chat for review:" -ForegroundColor Yellow
Write-Host "  $ZipPath" -ForegroundColor White
