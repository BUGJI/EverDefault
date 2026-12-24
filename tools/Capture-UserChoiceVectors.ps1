[CmdletBinding()]
param(
    [string]$OutputPath = "UserChoiceVectors.json",
    [string]$PostUrl
)

$ErrorActionPreference = "Stop"

Add-Type @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

public static class EverDefaultRegInfo
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryInfoKey(
        IntPtr hKey,
        IntPtr lpClass,
        IntPtr lpcchClass,
        IntPtr lpReserved,
        IntPtr lpcSubKeys,
        IntPtr lpcbMaxSubKeyLen,
        IntPtr lpcbMaxClassLen,
        IntPtr lpcValues,
        IntPtr lpcbMaxValueNameLen,
        IntPtr lpcbMaxValueLen,
        IntPtr lpcbSecurityDescriptor,
        out long lpftLastWriteTime);

    public static long GetLastWriteTime(RegistryKey key)
    {
        long fileTime;
        int rc = RegQueryInfoKey(
            key.Handle.DangerousGetHandle(),
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            out fileTime);
        if (rc != 0)
            throw new Win32Exception(rc);
        return fileTime;
    }
}
"@

function Get-RegistryValueOrDefault {
    param($Object, [string]$Name, [string]$Default = "")
    if ($null -eq $Object) { return $Default }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return $Default }
    return [string]$property.Value
}

$currentVersion = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion"
$productName = Get-RegistryValueOrDefault $currentVersion "ProductName"
$displayVersion = Get-RegistryValueOrDefault $currentVersion "DisplayVersion"
if ([string]::IsNullOrEmpty($displayVersion)) {
    $displayVersion = Get-RegistryValueOrDefault $currentVersion "ReleaseId"
}
$currentBuild = Get-RegistryValueOrDefault $currentVersion "CurrentBuildNumber"
if ([string]::IsNullOrEmpty($currentBuild)) {
    $currentBuild = Get-RegistryValueOrDefault $currentVersion "CurrentBuild"
}
$ubr = Get-RegistryValueOrDefault $currentVersion "UBR"
$buildNumber = if ([string]::IsNullOrEmpty($ubr)) { $currentBuild } else { "$currentBuild.$ubr" }
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$timeZone = [TimeZoneInfo]::Local

$vectors = New-Object System.Collections.ArrayList

function Add-UserChoiceVector {
    param(
        [string]$RegistryPath,
        [string]$Kind,
        [string]$Target
    )

    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($RegistryPath, $false)
    if ($null -eq $key) { return }

    try {
        $progId = $key.GetValue("ProgId", $null) -as [string]
        $hash = $key.GetValue("Hash", $null) -as [string]
        if ([string]::IsNullOrEmpty($progId) -or [string]::IsNullOrEmpty($hash)) { return }

        $lastWriteTimeUtc = [EverDefaultRegInfo]::GetLastWriteTime($key)
        $localTime = [DateTime]::FromFileTime($lastWriteTimeUtc)
        $vector = [PSCustomObject][ordered]@{
            source = "HKCU\$RegistryPath"
            kind = $Kind
            target = $Target
            progId = $progId
            expectedHash = $hash
            lastWriteTimeUtc = $lastWriteTimeUtc
            lastWriteTimeLocal = $localTime.ToString("yyyy-MM-ddTHH:mm:ss.fffK")
        }
        [void]$vectors.Add($vector)
    }
    finally {
        $key.Close()
    }
}

$fileExtsRoot = "Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts"
$fileExtsKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($fileExtsRoot, $false)
if ($null -ne $fileExtsKey) {
    try {
        foreach ($name in $fileExtsKey.GetSubKeyNames()) {
            Add-UserChoiceVector -RegistryPath ($fileExtsRoot + "\" + $name + "\UserChoice") -Kind "FileExtension" -Target $name
        }
    }
    finally {
        $fileExtsKey.Close()
    }
}

$urlRoot = "Software\Microsoft\Windows\Shell\Associations\UrlAssociations"
$urlKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($urlRoot, $false)
if ($null -ne $urlKey) {
    try {
        foreach ($name in $urlKey.GetSubKeyNames()) {
            Add-UserChoiceVector -RegistryPath ($urlRoot + "\" + $name + "\UserChoice") -Kind "UrlProtocol" -Target $name
        }
    }
    finally {
        $urlKey.Close()
    }
}

$document = [PSCustomObject][ordered]@{
    schemaVersion = 1
    capturedAtUtc = [DateTime]::UtcNow.ToString("o")
    windows = [PSCustomObject][ordered]@{
        productName = $productName
        displayVersion = $displayVersion
        currentBuild = $currentBuild
        ubr = $ubr
        build = $buildNumber
        osVersion = [Environment]::OSVersion.Version.ToString()
        architecture = $env:PROCESSOR_ARCHITECTURE
    }
    timeZoneId = $timeZone.Id
    timeZoneOffset = $timeZone.BaseUtcOffset.ToString()
    sid = $sid
    vectors = @($vectors)
}

$json = $document | ConvertTo-Json -Depth 6
if (-not [string]::IsNullOrEmpty($OutputPath)) {
    $full = [System.IO.Path]::GetFullPath($OutputPath)
    $dir = [System.IO.Path]::GetDirectoryName($full)
    if ($dir -and -not [System.IO.Directory]::Exists($dir)) {
        [void][System.IO.Directory]::CreateDirectory($dir)
    }
    [System.IO.File]::WriteAllText($full, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Output ("Captured {0} vector(s) to {1}" -f $vectors.Count, $full)
}

if (-not [string]::IsNullOrEmpty($PostUrl)) {
    $client = New-Object System.Net.WebClient
    $client.Headers.Add("Content-Type", "application/json")
    try {
        $response = $client.UploadString($PostUrl, "POST", $json)
        Write-Output ("Posted {0} vector(s): {1}" -f $vectors.Count, $response)
    }
    finally {
        $client.Dispose()
    }
}
