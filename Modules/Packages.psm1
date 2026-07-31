#Requires -Version 5.1

<#
.SYNOPSIS
    DISM wrapper module for adding WinPE packages and configuring locale
#>

function Add-PEPackages {
    <#
    .SYNOPSIS
        Add specified packages to a mounted WIM image.
        Also installs matching language packs if locale.language is specified.
    .PARAMETER MountDir
        WIM mount directory
    .PARAMETER Packages
        Array of package names (e.g. "WinPE-WMI", "WinPE-Scripting")
    .PARAMETER OCsPath
        WinPE OCs folder path
    .PARAMETER Language
        Optional language code (e.g. "ja-jp"). If set, installs language packs
        from $OCsPath\<language>\<pkg>_<language>.cab when available.
    #>
    param(
        [Parameter(Mandatory)][string]$MountDir,
        [Parameter(Mandatory)][string[]]$Packages,
        [Parameter(Mandatory)][string]$OCsPath,
        [string]$Language
    )

    $dism = "$env:SystemRoot\System32\dism.exe"
    $totalPackages = $Packages.Count
    $current = 0

    foreach ($pkg in $Packages) {
        $current++
        $cabPath = "$OCsPath\$pkg.cab"

        if (-not (Test-Path $cabPath)) {
            Write-Warning "Package not found (skipping): $cabPath"
            continue
        }

        # Build DISM arguments: base package + language pack if available
        $dismArgs = @("/Image:`"$MountDir`"", "/Add-Package", "/PackagePath:`"$cabPath`"")

        if ($Language) {
            $langCab = "$OCsPath\$Language\$($pkg)_$($Language).cab"
            if (Test-Path $langCab) {
                $dismArgs += "/PackagePath:`"$langCab`""
            }
        }

        Write-Verbose "[$current/$totalPackages] Adding package: $pkg"
        $dismCmd = "$dismArgs" -join " "
        cmd.exe /c "`"$dism`" $dismCmd" 2>&1 | Write-Verbose

        if ($LASTEXITCODE -ne 0) {
            throw "Failed to add package: $pkg (ExitCode: $LASTEXITCODE)"
        }

        Write-Verbose "[$current/$totalPackages] Package added: $pkg"
    }

    # Install base language pack (lp.cab) if language is specified
    if ($Language) {
        $lpCab = "$OCsPath\$Language\lp.cab"
        if (Test-Path $lpCab) {
            Write-Verbose "Adding language pack: $lpCab"
            & $dism /Image:"$MountDir" /Add-Package /PackagePath:"$lpCab"
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to add language pack: $lpCab (ExitCode: $LASTEXITCODE)"
            }
        }
    }
}

function Set-PELocale {
    <#
    .SYNOPSIS
        Apply locale, keyboard, and timezone settings to a mounted WIM image
    .PARAMETER MountDir
        WIM mount directory
    .PARAMETER Locale
        Locale settings object from JSON profile
    #>
    param(
        [Parameter(Mandatory)][string]$MountDir,
        [Parameter(Mandatory)]$Locale
    )

    $dism = "$env:SystemRoot\System32\dism.exe"

    if ($Locale.language) {
        Write-Verbose "Setting language: $($Locale.language)"
        & $dism /Image:"$MountDir" /Set-AllIntl:$($Locale.language)
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to set language (ExitCode: $LASTEXITCODE)"
        }
    }

    if ($Locale.inputLocale) {
        Write-Verbose "Setting input locale: $($Locale.inputLocale)"
        & $dism /Image:"$MountDir" /Set-InputLocale:$($Locale.inputLocale)
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to set input locale (ExitCode: $LASTEXITCODE)"
        }
    }

    if ($null -ne $Locale.layeredDriver) {
        Write-Verbose "Setting layered driver: $($Locale.layeredDriver)"
        & $dism /Image:"$MountDir" /Set-LayeredDriver:$($Locale.layeredDriver)
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to set layered driver (ExitCode: $LASTEXITCODE)"
        }
    }

    if ($Locale.timezone) {
        Write-Verbose "Setting timezone: $($Locale.timezone)"
        & $dism /Image:"$MountDir" /Set-TimeZone:"$($Locale.timezone)"
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to set timezone (ExitCode: $LASTEXITCODE)"
        }
    }
}

function Set-PEExecutionPolicy {
    <#
    .SYNOPSIS
        Set PowerShell ExecutionPolicy in the mounted WIM registry.
        This allows PS1 scripts to run without -ExecutionPolicy Bypass at launch.
    .PARAMETER MountDir
        WIM mount directory
    .PARAMETER Policy
        ExecutionPolicy value (default: Bypass)
    #>
    param(
        [Parameter(Mandatory)][string]$MountDir,
        [ValidateSet("Bypass","Unrestricted","RemoteSigned")]
        [string]$Policy = "Bypass"
    )

    $hivePath = "$MountDir\Windows\System32\config\SOFTWARE"
    if (-not (Test-Path $hivePath)) {
        throw "SOFTWARE registry hive not found: $hivePath"
    }

    $tempKey = "HKLM\PE_SOFTWARE"

    try {
        # Load the offline registry hive
        Write-Verbose "Loading registry hive: $hivePath"
        & reg load $tempKey "$hivePath" 2>&1 | Write-Verbose
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to load registry hive (ExitCode: $LASTEXITCODE)"
        }

        # Set ExecutionPolicy
        $regPath = "$tempKey\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell"
        & reg add "$regPath" /v ExecutionPolicy /t REG_SZ /d $Policy /f 2>&1 | Write-Verbose
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to set ExecutionPolicy in registry (ExitCode: $LASTEXITCODE)"
        }

        Write-Verbose "ExecutionPolicy set to '$Policy' in WIM registry"
    } finally {
        # Unload the hive
        [gc]::Collect()
        Start-Sleep -Milliseconds 500
        & reg unload $tempKey 2>&1 | Write-Verbose
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Failed to unload registry hive. A reboot may be required to release the lock."
        }
    }
}

# WinPE-relevant device setup classes, keyed by ClassGuid (lowercase).
# Drivers outside these classes do not function in WinPE and only bloat boot.wim.
# System (chipset/ACPI) is included: it can be required for storage controller
# enumeration on some machines.
$script:PEDriverClasses = @{
    '{4d36e97b-e325-11ce-bfc1-08002be10318}' = 'SCSIAdapter'  # RAID/NVMe/VMD
    '{4d36e96a-e325-11ce-bfc1-08002be10318}' = 'HDC'          # IDE/AHCI
    '{4d36e972-e325-11ce-bfc1-08002be10318}' = 'Net'          # NIC
    '{36fc9e60-c465-11cf-8056-444553540000}' = 'USB'          # USB controller
    '{88bae032-5a81-49f0-bc3d-a4ff138216d6}' = 'USBDevice'
    '{745a17a0-74d3-11d0-b6fe-00a0c90f57da}' = 'HIDClass'
    '{4d36e96b-e325-11ce-bfc1-08002be10318}' = 'Keyboard'
    '{4d36e96f-e325-11ce-bfc1-08002be10318}' = 'Mouse'
    '{71a27cdd-812a-11d0-bec7-08002be2092f}' = 'Volume'
    '{a0a588a4-c46f-4b37-b7ea-c82fe89870c6}' = 'SDHost'       # SD card reader
    '{4d36e97d-e325-11ce-bfc1-08002be10318}' = 'System'       # chipset/ACPI
}

function Get-PEDriverExclusionReason {
    <#
    .SYNOPSIS
        Return $null if the INF is relevant to WinPE, otherwise a short reason string.
        The decision uses ClassGuid from the [Version] section — Class= may be a
        %Token% requiring string resolution, so it is not used.
        Extension INFs (ExtensionId=) only add settings on top of a base driver
        and are excluded.
    #>
    param(
        [Parameter(Mandatory)][string]$InfPath
    )

    try {
        $text = Get-Content -LiteralPath $InfPath -Raw -ErrorAction Stop
    } catch {
        return "unreadable"
    }

    if ($text -match '(?im)^[ \t]*ExtensionId[ \t]*=') {
        return "extension INF"
    }
    if ($text -notmatch '(?im)^[ \t]*ClassGuid[ \t]*=[ \t]*(\{[0-9A-Fa-f-]{36}\})') {
        return "no ClassGuid"
    }
    $guid = $Matches[1].ToLowerInvariant()
    if (-not $script:PEDriverClasses.ContainsKey($guid)) {
        return "class not needed in WinPE"
    }
    return $null
}

function Add-PEDrivers {
    <#
    .SYNOPSIS
        Add OEM drivers to a mounted WIM image, one INF at a time.
        Individual INF failures are recorded and do NOT abort the run — WinPE's
        reduced inbox INF set makes partial failures expected (e.g. an INF whose
        Include=/Needs= references are absent from boot.wim).
    .PARAMETER MountDir
        WIM mount directory (parent of "mount" subdirectory)
    .PARAMETER DriverPath
        Path to directory containing .inf driver files (searched recursively)
    .PARAMETER FilterForPE
        Keep only WinPE-relevant device classes (storage/network/USB/input/chipset)
        and skip extension INFs, judged by each INF's ClassGuid.
    .PARAMETER LogDir
        Directory that receives setupapi.offline.log / dism.log copies when any
        INF fails (setupapi.offline.log is lost on unmount otherwise).
    .OUTPUTS
        Summary object: Total, FilteredOut, Attempted, Injected, Failed, FailedInfs, LogDir
    #>
    param(
        [Parameter(Mandatory)][string]$MountDir,
        [Parameter(Mandatory)][string]$DriverPath,
        [switch]$FilterForPE,
        [string]$LogDir = ""
    )

    if (-not (Test-Path $DriverPath)) {
        throw "Driver directory not found: $DriverPath"
    }

    $mountPath = Join-Path $MountDir "mount"
    $dism = "$env:SystemRoot\System32\dism.exe"

    $allInfs = @(Get-ChildItem -LiteralPath $DriverPath -Filter '*.inf' -Recurse -File)
    if ($allInfs.Count -eq 0) {
        throw "No .inf files found under: $DriverPath"
    }

    # --- Classify ---
    $targets = $allInfs
    $filteredOut = 0
    if ($FilterForPE) {
        $targets = @()
        foreach ($inf in $allInfs) {
            $reason = Get-PEDriverExclusionReason -InfPath $inf.FullName
            if ($null -eq $reason) {
                $targets += $inf
            } else {
                $filteredOut++
                Write-Verbose "Filtered out: $($inf.Name) ($reason)"
            }
        }
        Write-Verbose "Driver filter: $($targets.Count)/$($allInfs.Count) INFs kept for WinPE."
        if ($targets.Count -eq 0) {
            Write-Warning "No WinPE-relevant drivers found under: $DriverPath"
        }
    }

    # --- Inject per INF (continue on failure) ---
    $failedInfs = @()
    $injected = 0
    $current = 0
    foreach ($inf in $targets) {
        $current++
        Write-Verbose "[$current/$($targets.Count)] Adding driver: $($inf.Name)"
        cmd.exe /c "`"$dism`" /Image:`"$mountPath`" /Add-Driver /Driver:`"$($inf.FullName)`"" 2>&1 | Write-Verbose
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Driver failed (ExitCode $LASTEXITCODE): $($inf.Name)"
            $failedInfs += $inf.Name
        } else {
            $injected++
        }
    }

    # --- Salvage DISM logs before unmount deletes setupapi.offline.log ---
    $salvagedLogDir = $null
    if ($failedInfs.Count -gt 0 -and $LogDir) {
        try {
            if (-not (Test-Path $LogDir)) {
                New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
            }
            $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
            $setupApiLog = Join-Path $mountPath 'Windows\inf\setupapi.offline.log'
            if (Test-Path $setupApiLog) {
                Copy-Item $setupApiLog (Join-Path $LogDir "setupapi.offline_$stamp.log") -Force
            }
            $dismLog = "$env:SystemRoot\Logs\DISM\dism.log"
            if (Test-Path $dismLog) {
                Copy-Item $dismLog (Join-Path $LogDir "dism_$stamp.log") -Force
            }
            $salvagedLogDir = $LogDir
            Write-Verbose "DISM logs salvaged to: $LogDir"
        } catch {
            Write-Warning "Failed to salvage DISM logs: $_"
        }
    }

    if ($targets.Count -gt 0 -and $injected -eq 0) {
        throw "All driver INFs failed to inject ($($failedInfs.Count) failures). Logs: $LogDir"
    }

    [pscustomobject]@{
        Total       = $allInfs.Count
        FilteredOut = $filteredOut
        Attempted   = $targets.Count
        Injected    = $injected
        Failed      = $failedInfs.Count
        FailedInfs  = $failedInfs
        LogDir      = $salvagedLogDir
    }
}

Export-ModuleMember -Function Add-PEPackages, Set-PELocale, Set-PEExecutionPolicy, Add-PEDrivers
