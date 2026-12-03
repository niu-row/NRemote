[CmdletBinding(SupportsShouldProcess, ConfirmImpact='High')]
param(
    [Parameter(Mandatory)][ValidateSet('Stage','Install','Enroll','Park','Remove')][string]$Action
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'virtual-display-package.ps1')
$package=$VddPackage; $prepared=$VddConfig
$systemConfig = 'C:\VirtualDisplayDriver\vdd_settings.xml'
$registry = 'HKLM:\SOFTWARE\NRemote\DisplayProvider'
$hardwareId = $VddManifest.hardwareId
$journal = Join-Path $env:LOCALAPPDATA 'NRemote/display-lease.json'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run in an elevated PowerShell window on the physical console.'
}
if (Test-Path -LiteralPath $journal) { throw 'Recover the current NRemote display lease before changing the driver.' }
if (Get-Process NRemote.App,NRemote.DisplayGuard -ErrorAction SilentlyContinue) { throw 'Close NRemote before changing the driver.' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;

public static class NRemoteDisplaySetup
{
    [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo { public uint Size; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr parent);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiCreateDeviceInfo(IntPtr set, string name, ref Guid guid, string description,
        IntPtr parent, uint flags, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref DeviceInfo info, uint property, byte[] value, uint bytes);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DeviceInfo info, StringBuilder id, uint capacity, out uint needed);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwnd, string hardwareId, string inf, uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    public static string Create(string hardwareId, string inf, out bool reboot)
    {
        var guid = new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");
        var set = SetupDiCreateDeviceInfoList(ref guid, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new DeviceInfo { Size = (uint)Marshal.SizeOf(typeof(DeviceInfo)) };
        bool registered = false;
        try
        {
            if (!SetupDiCreateDeviceInfo(set, "Display", ref guid, "NRemote dedicated virtual display",
                IntPtr.Zero, 1, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] ids = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryProperty(set, ref info, 1, ids, (uint)ids.Length) ||
                !SetupDiCallClassInstaller(0x19, set, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            registered = true;
            var id = new StringBuilder(512);
            uint needed;
            if (!SetupDiGetDeviceInstanceId(set, ref info, id, (uint)id.Capacity, out needed))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            // No force-install flag, no test-signing or trust-store modifications.
            if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, hardwareId, inf, 0, out reboot))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return id.ToString();
        }
        catch (Exception ex)
        {
            if (registered && !SetupDiCallClassInstaller(5, set, ref info))
                throw new InvalidOperationException("Device install failed and automatic removal failed. Inspect Device Manager before retrying.", ex);
            throw;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
'@
if ([uint32](Get-Process -Id $PID).SessionId -ne [NRemoteDisplaySetup]::WTSGetActiveConsoleSessionId()) {
    throw 'Display driver management is limited to the active console session.'
}
function Get-ProviderDevices {
    foreach ($device in @(Get-PnpDevice -Class Display -PresentOnly -ErrorAction Stop)) {
        $ids = Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName DEVPKEY_Device_HardwareIds -ErrorAction SilentlyContinue
        if ($ids.Data -contains $hardwareId) { $device }
    }
}
function Assert-InstalledProvider([string]$instanceId) {
    $version=(Get-PnpDeviceProperty -InstanceId $instanceId -KeyName DEVPKEY_Device_DriverVersion -ErrorAction Stop).Data
    if ($version -ne $VddManifest.driverVersion) { throw "Unqualified installed driver version: $version" }
    $ids=(Get-PnpDeviceProperty -InstanceId $instanceId -KeyName DEVPKEY_Device_HardwareIds -ErrorAction Stop).Data
    $problem=(Get-PnpDeviceProperty -InstanceId $instanceId -KeyName DEVPKEY_Device_ProblemCode -ErrorAction Stop).Data
    $inf=(Get-PnpDeviceProperty -InstanceId $instanceId -KeyName DEVPKEY_Device_DriverInfPath -ErrorAction Stop).Data
    if ($ids -notcontains $hardwareId -or $problem -ne 0 -or $inf -notmatch '^oem[0-9]+\.inf$') {
        throw 'Device is not the expected running provider.'
    }
    # Some Authenticode-signed UMDF packages are not reported as signed by
    # Win32_PnPSignedDriver (which also differs by Windows build). Verify
    # the actual PnP binding against the pinned catalog and every member
    # in the selected driver store package, not a WMI Boolean.
    $paths=@(Get-WindowsDriver -Online -Driver $inf -ErrorAction Stop |
        Where-Object {$_.Driver -ieq $inf} | Select-Object -ExpandProperty OriginalFileName -Unique)
    if ($paths.Count -ne 1 -or [IO.Path]::GetFileName($paths[0]) -ine 'MttVDD.inf') {
        throw 'Cannot establish the bound provider package.'
    }
    Assert-VddPackage ([IO.Path]::GetDirectoryName($paths[0]))
    $installed=Join-Path $env:WINDIR 'System32/drivers/UMDF/MttVDD.dll'
    if ((Get-FileHash -LiteralPath $installed -Algorithm SHA256).Hash -ne $VddManifest.members.'MttVDD.dll') {
        throw 'Loaded driver location differs from the pinned package.'
    }
}
function Register-Provider([string]$instanceId, [string]$configHash = '') {
    New-Item -Path $registry -Force | Out-Null
    New-ItemProperty -Path $registry -Name DriverVersion -PropertyType String -Value $VddManifest.driverVersion -Force | Out-Null
    New-ItemProperty -Path $registry -Name ConfigHash -PropertyType String -Value $configHash -Force | Out-Null
    New-ItemProperty -Path $registry -Name InstanceId -PropertyType String -Value $instanceId -Force | Out-Null
}
function Invoke-ProviderGuard([string]$command) {
    $guard=Join-Path (Split-Path -Parent $PSScriptRoot) 'src/NRemote.DisplayGuard/bin/Release/net10.0-windows10.0.19041.0/NRemote.DisplayGuard.exe'
    if (!(Test-Path -LiteralPath $guard)) { throw 'Build the Release display recovery helper first.' }
    $raw=(& $guard $command) -join ""
    $code=$LASTEXITCODE
    $reply=$raw | ConvertFrom-Json
    if ($code -ne 0 -or !$reply.Ok) { throw "Provider verification: $($reply.Message)" }
    return $reply
}
$devices = @(Get-ProviderDevices | Where-Object Present)
$registered = if (Test-Path -LiteralPath $registry) { (Get-ItemProperty -LiteralPath $registry -Name InstanceId -ErrorAction SilentlyContinue).InstanceId }
switch ($Action) {
    'Stage' {
        Assert-VddPackage $package
        $existing = @(Get-WindowsDriver -Online | Where-Object {
            [IO.Path]::GetFileName($_.OriginalFileName) -ieq 'MttVDD.inf'
        })
        $verified = @()
        foreach ($driver in $existing) {
            try {
                Assert-VddPackage ([IO.Path]::GetDirectoryName($driver.OriginalFileName))
                $verified += $driver
            } catch {
                throw "An unqualified MttVDD package is already staged: $($driver.Driver). Inspect locally before proceeding."
            }
        }
        if ($verified.Count -eq 0) {
            if (!$PSCmdlet.ShouldProcess('Pinned MttVDD package', 'Stage signed driver without installing a device or restarting Windows')) { return }
            $inf = [IO.Path]::GetFullPath((Join-Path $package 'MttVDD.inf'))
            # No /install, /reboot, force, or device enumeration. This only
            # publishes a signed package to the driver store.
            pnputil.exe /add-driver $inf
            if ($LASTEXITCODE -ne 0) { throw "Driver staging failed: $LASTEXITCODE" }
            $verified = @(Get-WindowsDriver -Online | Where-Object {
                [IO.Path]::GetFileName($_.OriginalFileName) -ieq 'MttVDD.inf'
            })
        }
        if ($verified.Count -ne 1) { throw 'Cannot establish exactly one staged provider package.' }
        Assert-VddPackage ([IO.Path]::GetDirectoryName($verified[0].OriginalFileName))
        Write-Host "Pinned driver staged: $($verified[0].Driver). No device or desktop configuration was changed."
    }
    'Install' {
        if ($registered -or $devices.Count -ne 0 -or (Test-Path -LiteralPath $systemConfig)) {
            throw 'An existing virtual provider or configuration is present. Do not overwrite it; use Enroll only for a dedicated compatible device.'
        }
        if (!(Test-Path -LiteralPath $prepared)) { throw 'Run scripts/prepare-virtual-display.ps1 first.' }
        $guard=Join-Path (Split-Path -Parent $PSScriptRoot) 'src/NRemote.DisplayGuard/bin/Release/net10.0-windows10.0.19041.0/NRemote.DisplayGuard.exe'
        if (!(Test-Path -LiteralPath $guard)) { throw 'Build the Release display recovery helper first.' }
        Assert-VddPackage $package
        [xml]$settings=Get-Content -LiteralPath $prepared -Raw
        if ($settings.vdd_settings.monitors.count -ne '1' -or
            @($settings.vdd_settings.resolutions.resolution).Count * (1 + @($settings.vdd_settings.global.g_refresh_rate).Count) -gt 80) {
            throw 'Prepare a bounded single-monitor configuration first.'
        }
        if (!$PSCmdlet.ShouldProcess('Dedicated ROOT\MTTVDD display device', 'Install signed driver (can reconfigure the desktop; perform with local access)')) { return }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($systemConfig)) | Out-Null
        $instanceId=$null
        try {
            [IO.File]::Copy($prepared,$systemConfig,$false)
            $inf=[IO.Path]::GetFullPath((Join-Path $package 'MttVDD.inf'))
            $reboot=$false
            $instanceId=[NRemoteDisplaySetup]::Create($hardwareId,$inf,[ref]$reboot)
            Assert-InstalledProvider $instanceId
            Register-Provider $instanceId (Get-FileHash -LiteralPath $systemConfig -Algorithm SHA256).Hash
            $ready=$null
            $deadline=(Get-Date).AddSeconds(15)
            do {
                try { $ready=Invoke-ProviderGuard '--provider-status'; break } catch {
                    $reason=$_.Exception.Message
                    Start-Sleep -Milliseconds 500
                }
            } while ((Get-Date) -lt $deadline)
            if (!$ready) {
                throw "The device installed but no actual qualified monitor appeared. $reason Restart requested: $reboot"
            }
            if ($ready.State.Active -ne 0) { $ready=Invoke-ProviderGuard '--park-virtual' }
            Write-Host "Dedicated virtual provider installed, enrolled and parked: $instanceId"
            if ($reboot) { Write-Warning 'Windows requested a restart. No automatic restart will be performed.' }
        } catch {
            # Roll back only this install's exact, newly created device.
            # Leave the driver store and every pre-existing adapter untouched.
            if ($instanceId) {
                $owned=@(Get-ProviderDevices | Where-Object {$_.InstanceId -eq $instanceId})
                if ($owned.Count -eq 1) {
                    pnputil.exe /remove-device $instanceId | Out-Host
                    if ($LASTEXITCODE -ne 0) {
                        Write-Warning "Failed to remove $instanceId. Inspect locally."
                        throw
                    }
                }
                if ((Get-ItemProperty -LiteralPath $registry -Name InstanceId -ErrorAction SilentlyContinue).InstanceId -eq $instanceId) {
                    Remove-ItemProperty -LiteralPath $registry -Name InstanceId,DriverVersion,ConfigHash -ErrorAction SilentlyContinue
                }
            }
            if (@(Get-ProviderDevices).Count -eq 0 -and (Test-Path -LiteralPath $systemConfig) -and
                (Get-FileHash $systemConfig -Algorithm SHA256).Hash -eq (Get-FileHash $prepared -Algorithm SHA256).Hash) {
                Remove-Item -LiteralPath $systemConfig -Force
                $directory=[IO.Path]::GetDirectoryName($systemConfig)
                if (@(Get-ChildItem -LiteralPath $directory -Force).Count -eq 0) { Remove-Item -LiteralPath $directory }
            }
            throw
        }
    }
    'Enroll' {
        if ($devices.Count -ne 1) { throw 'Enrollment requires exactly one dedicated MttVDD adapter.' }
        $device=$devices[0]
        Assert-InstalledProvider $device.InstanceId
        if ($registered -and $registered -ne $device.InstanceId) { throw 'A different device is already enrolled.' }
        if ($PSCmdlet.ShouldProcess($device.InstanceId, 'Enroll the adapter for exclusive NRemote use')) {
            Register-Provider $device.InstanceId
        }
    }
    'Park' {
        if (!$registered) { throw 'No NRemote-enrolled provider.' }
        Assert-InstalledProvider $registered
        if ($PSCmdlet.ShouldProcess($registered,'Disconnect only the enrolled virtual monitor')) {
            (Invoke-ProviderGuard '--park-virtual').Message | Write-Host
        }
    }
    'Remove' {
        if (!$registered) { throw 'No NRemote-enrolled virtual adapter.' }
        $device=@($devices | Where-Object {$_.InstanceId -eq $registered})
        if ($device.Count -ne 1) { throw 'Enrolled adapter is absent or does not match the expected hardware ID; inspect Device Manager.' }
        if (!$PSCmdlet.ShouldProcess($registered,'Remove only the enrolled adapter (can change display topology)')) { return }
        pnputil.exe /remove-device $registered
        if ($LASTEXITCODE -ne 0) { throw 'Windows did not remove the enrolled device.' }
        $configHash=(Get-ItemProperty -LiteralPath $registry -Name ConfigHash -ErrorAction SilentlyContinue).ConfigHash
        Remove-ItemProperty -LiteralPath $registry -Name InstanceId,DriverVersion,ConfigHash -ErrorAction SilentlyContinue
        if ($configHash -and (Test-Path -LiteralPath $systemConfig) -and
            (Get-FileHash -LiteralPath $systemConfig -Algorithm SHA256).Hash -eq $configHash) {
            Remove-Item -LiteralPath $systemConfig -Force
        }
        Write-Host 'Enrolled adapter removed. Driver store and locally edited configuration retained.'
    }
}
