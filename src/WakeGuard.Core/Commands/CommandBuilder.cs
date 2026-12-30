using WakeGuard.Core.Models;

namespace WakeGuard.Core.Commands;

/// <summary>
/// Builds <see cref="ProcessCommand"/> instances using discrete <c>ArgumentList</c> tokens
/// so special characters (<c>&amp;</c>, spaces, parentheses) are passed safely without shell quoting.
/// </summary>
public static class CommandBuilder
{
    public static ProcessCommand BuildQueryRequests() =>
        new("powercfg", ["/requests"]);

    public static ProcessCommand BuildQueryOverrides() =>
        new("powercfg", ["/requestsoverride"]);

    public static ProcessCommand BuildListPowerPlans() =>
        new("powercfg", ["/l"]);

    public static ProcessCommand BuildActivateCurrentScheme() =>
        new("powercfg", ["/setactive", "SCHEME_CURRENT"]);

    public static ProcessCommand BuildQueryWakeArmedDevices() =>
        new("powercfg", ["/devicequery", "wake_armed"]);

    public static ProcessCommand BuildQueryWakeDeviceHardwareNames(IReadOnlyCollection<string> powerCfgDeviceNames)
    {
        var baseNames = powerCfgDeviceNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n =>
            {
                var trimmed = n.Trim();
                var suffixIdx = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
                return suffixIdx > 0 && trimmed.EndsWith(')') && trimmed.Length - suffixIdx == 6
                    ? trimmed[..suffixIdx].Trim()
                    : trimmed;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var targetsLiteral = string.Join(",", powerCfgDeviceNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => $"'{EscapePowerShellSingleQuoted(n.Trim())}'"));

        var basesLiteral = string.Join(",", baseNames
            .Select(b => $"'{EscapePowerShellSingleQuoted(b)}'"));

        var psScript =
            "$ErrorActionPreference='SilentlyContinue'; " +
            $"$targets=@({targetsLiteral}); " +
            $"$bases=@({basesLiteral}); " +
            "$allPnp=@(Get-PnpDevice | Where-Object { $bases -contains $_.FriendlyName }); " +
            "$grouped=$allPnp | Group-Object FriendlyName; " +
            "$rows=foreach($g in $grouped){ " +
            "$idx=0; " +
            "foreach($d in $g.Group){ " +
            "$pcfgName=if($idx -eq 0){ $g.Name } else { \"{0} ({1:000})\" -f $g.Name,$idx }; " +
            "$idx++; " +
            "if($targets -notcontains $pcfgName){ continue }; " +
            "$cur=$d.InstanceId; $names=@(); $ids=@(); " +
            "for($hop=0; $hop -lt 5 -and $cur; $hop++){ " +
            "$ids+=$cur; " +
            "foreach($kn in @('DEVPKEY_Device_FriendlyName','DEVPKEY_Device_BusReportedDeviceDesc','DEVPKEY_Device_DeviceDesc')){ " +
            "$v=(Get-PnpDeviceProperty -InstanceId $cur -KeyName $kn).Data; if($v){ $names+=[string]$v } }; " +
            "$cur=(Get-PnpDeviceProperty -InstanceId $cur -KeyName 'DEVPKEY_Device_Parent').Data }; " +
            "$mfg=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName 'DEVPKEY_Device_Manufacturer').Data; " +
            "$cls=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName 'DEVPKEY_Device_Class').Data; " +
            "$cguid=(Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName 'DEVPKEY_Device_ClassGuid').Data; " +
            "[pscustomobject]@{ PowerCfgName=$pcfgName; InstanceId=$d.InstanceId; Manufacturer=[string]$mfg; DeviceClass=[string]$cls; ClassGuid=[string]$cguid; AncestorIds=$ids; AncestorNames=$names } } }; " +
            "@($rows) | ConvertTo-Json -Depth 4 -Compress";

        return new ProcessCommand("powershell.exe", [
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            psScript
        ]);
    }

    public static ProcessCommand BuildQueryNicWakeProperties()
    {
        const string psScript =
            "$ErrorActionPreference='Stop'; " +
            "$keywords=@('*WakeOnPattern','*WakeOnMagicPacket','S5WakeOnLan'); " +
            "$adapters=Get-NetAdapter | Where-Object { $_.Status -ne 'Not Present' }; " +
            "$result=foreach($a in $adapters){ " +
            "$props=@(Get-NetAdapterAdvancedProperty -Name $a.Name -ErrorAction SilentlyContinue | " +
            "Where-Object { $keywords -contains $_.RegistryKeyword } | " +
            "ForEach-Object { [pscustomobject]@{ RegistryKeyword=$_.RegistryKeyword; DisplayName=$_.DisplayName; RegistryValue=([string]($_.RegistryValue -join ',')); DisplayValue=$_.DisplayValue } }); " +
            "if($props.Count -gt 0){ [pscustomobject]@{ Name=$a.Name; InterfaceDescription=$a.InterfaceDescription; MediaType=[string]$a.MediaType; Status=[string]$a.Status; Properties=$props } } }; " +
            "@($result) | ConvertTo-Json -Depth 4 -Compress";

        return new ProcessCommand("powershell.exe", [
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            psScript
        ]);
    }

    public static ProcessCommand BuildCreateScheduledTaskFromXml(string taskName, string xmlFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(xmlFilePath);
        return new ProcessCommand("schtasks", ["/create", "/tn", taskName.Trim(), "/xml", xmlFilePath.Trim(), "/f"]);
    }

    public static ProcessCommand BuildQueryScheduledTaskXml(string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        return new ProcessCommand("schtasks", ["/query", "/tn", taskName.Trim(), "/xml"]);
    }

    public static ProcessCommand BuildRunScheduledTask(string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        return new ProcessCommand("schtasks", ["/run", "/tn", taskName.Trim()]);
    }

    public static ProcessCommand BuildDeleteScheduledTask(string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        return new ProcessCommand("schtasks", ["/delete", "/tn", taskName.Trim(), "/f"]);
    }

    public static ProcessCommand BuildSetOverride(
        CallerType callerType,
        string exactCallerName,
        PowerRequestTypeFlags requestTypes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exactCallerName);

        if (PowerRequestTypeHelper.ContainsNonOverridable(requestTypes))
        {
            throw new ArgumentException(
                "PERFBOOST and ACTIVELOCKSCREEN are not accepted by powercfg /requestsoverride.",
                nameof(requestTypes));
        }

        var tokens = PowerRequestTypeHelper.ToPowerCfgTokens(requestTypes);
        if (tokens.Count == 0)
        {
            throw new ArgumentException("At least one overridable request type (DISPLAY, SYSTEM, AWAYMODE, EXECUTION) must be specified.", nameof(requestTypes));
        }

        var args = new List<string>(2 + tokens.Count + 1)
        {
            "/requestsoverride",
            callerType.ToPowerCfgToken(),
            exactCallerName.Trim()
        };
        args.AddRange(tokens);

        return new ProcessCommand("powercfg", args);
    }

    public static ProcessCommand BuildRemoveOverride(CallerType callerType, string exactCallerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exactCallerName);

        return new ProcessCommand("powercfg", [
            "/requestsoverride",
            callerType.ToPowerCfgToken(),
            exactCallerName.Trim()
        ]);
    }

    public static ProcessCommand BuildSetPowerSettingValue(
        Guid planGuid,
        Guid subgroupGuid,
        Guid settingGuid,
        uint value,
        bool isAc)
    {
        return new ProcessCommand("powercfg", [
            isAc ? "/setacvalueindex" : "/setdcvalueindex",
            planGuid.ToString("D"),
            subgroupGuid.ToString("D"),
            settingGuid.ToString("D"),
            value.ToString()
        ]);
    }

    public static ProcessCommand BuildSetDeviceWake(string deviceName, bool enable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);

        return new ProcessCommand("powercfg", [
            enable ? "/deviceenablewake" : "/devicedisablewake",
            deviceName.Trim()
        ]);
    }

    public static ProcessCommand BuildSetNicAdvancedProperty(
        string adapterName,
        string registryKeyword,
        string registryValue,
        string? interfaceDescription = null,
        string? mediaType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterName);
        ArgumentException.ThrowIfNullOrWhiteSpace(registryKeyword);
        ArgumentException.ThrowIfNullOrWhiteSpace(registryValue);

        WolLockGuard.EnsureNotLocked(adapterName, registryKeyword, interfaceDescription, mediaType);

        var psScript =
            $"Set-NetAdapterAdvancedProperty -Name '{EscapePowerShellSingleQuoted(adapterName.Trim())}' " +
            $"-RegistryKeyword '{EscapePowerShellSingleQuoted(registryKeyword.Trim())}' " +
            $"-RegistryValue '{EscapePowerShellSingleQuoted(registryValue.Trim())}'";

        return new ProcessCommand("powershell.exe", [
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            psScript
        ]);
    }

    public static string FormatForLog(ProcessCommand command)
    {
        var formattedArgs = command.Arguments.Select(a =>
            a.Contains(' ') || a.Contains('&') || a.Contains('(') || a.Contains(')')
                ? $"\"{a}\""
                : a);
        return $"{command.FileName} {string.Join(' ', formattedArgs)}";
    }

    private static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''");
}
