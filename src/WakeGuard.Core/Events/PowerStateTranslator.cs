using System.Globalization;
using System.Text.RegularExpressions;

namespace WakeGuard.Core.Events;

public sealed record TranslatedEventText(
    string Summary,
    string Details,
    string? NormalizedReasonName);

/// <summary>
/// Comprehensive, machine-agnostic plain-English translator for Windows ACPI power states,
/// Kernel-Power / User32 / Power-Troubleshooter reason tokens and numeric codes,
/// and ambiguous OS wording. Raw codes and messages remain untouched for Technical Details.
/// </summary>
public static partial class PowerStateTranslator
{
    public static string TranslatePowerState(string? rawState)
    {
        if (string.IsNullOrWhiteSpace(rawState))
        {
            return "Unknown power state";
        }

        var token = rawState.Trim();
        var upper = token.ToUpperInvariant();

        switch (upper)
        {
            case "S0":
                return "Active / awake (S0)";
            case "S1":
                return "Light standby (S1)";
            case "S2":
                return "Low-power standby (S2)";
            case "S3":
                return "Standard sleep — sleep to RAM (S3)";
            case "S4":
                return "Hibernate — saved to disk and powered off (S4)";
            case "S5":
                return "Powered off / shut down (S5)";
            case "S0IX":
            case "MODERN STANDBY":
            case "CONNECTED STANDBY":
                return "Modern Standby (low-power idle)";
            case "AWAY MODE":
            case "AWAYMODE":
                return "Away Mode (screen and audio off while PC stays running)";
            case "D0":
                return "Device fully powered on (D0)";
            case "D1":
            case "D2":
                return $"Device low-power standby ({upper})";
            case "D3":
            case "D3HOT":
            case "D3COLD":
                return $"Device powered off ({token})";
        }

        var sysMatch = SystemPowerStateRegex().Match(upper);
        if (sysMatch.Success)
        {
            return $"System power state S{sysMatch.Groups["n"].Value}";
        }

        var devMatch = DevicePowerStateRegex().Match(upper);
        if (devMatch.Success)
        {
            return $"Device power state D{devMatch.Groups["n"].Value}";
        }

        return token;
    }

    public static string TranslateTargetSleepState(int? targetState) =>
        targetState switch
        {
            4 => "standard sleep (sleep to RAM)",
            5 => "hibernate (saved to disk and powered off)",
            6 => "shut down",
            _ => "sleep"
        };

    public static string TranslateKernelPower42Reason(string? reasonRaw, int? reasonCode)
    {
        if (!string.IsNullOrWhiteSpace(reasonRaw) && reasonCode is null)
        {
            var tok = reasonRaw.Trim().ToLowerInvariant();
            if (tok.Contains("button") || tok.Contains("lid")) return "Power button or lid";
            if (tok.Contains("idle")) return "Idle timeout";
            if (tok.Contains("battery")) return "Low battery";
            if (tok.Contains("thermal")) return "Thermal protection";
            if (tok.Contains("app") || tok.Contains("api")) return "Requested by an app";
            return NormalizeAmbiguousPlainText(SplitPascalCase(reasonRaw));
        }

        return reasonCode switch
        {
            0 => "Power button or lid",
            2 => "Thermal protection",
            3 => "Power action",
            4 => "Requested by an app",
            6 => "Low battery",
            7 => "Idle timeout",
            _ => "Automatic system sleep"
        };
    }

    public static TranslatedEventText TranslateKernelPower566(string? xmlReason, string? description)
    {
        // Extract named Reason token from XML or Description ("with Reason <Token>") BEFORE falling back to numeric codes.
        string? namedToken = null;
        int? numericCode = null;

        if (!string.IsNullOrWhiteSpace(xmlReason))
        {
            var trimmed = xmlReason.Trim();
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                numericCode = parsed;
            }
            else if (TryParseHex(trimmed, out var hexVal))
            {
                numericCode = hexVal;
            }
            else
            {
                namedToken = trimmed;
            }
        }

        if (namedToken is null && !string.IsNullOrWhiteSpace(description))
        {
            var m = DescriptionReasonRegex().Match(description);
            if (m.Success)
            {
                var tok = m.Groups["tok"].Value.Trim();
                if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out var descNum))
                {
                    numericCode ??= descNum;
                }
                else if (TryParseHex(tok, out var descHex))
                {
                    numericCode ??= descHex;
                }
                else
                {
                    namedToken = tok;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(namedToken))
        {
            var summary = MapKernelPower566Token(namedToken);
            return new TranslatedEventText(summary, string.Empty, namedToken);
        }

        if (numericCode is { } code)
        {
            var (summary, mapped) = MapKernelPower566NumericCode(code);
            var details = mapped ? string.Empty : "Details in Technical Details";
            return new TranslatedEventText(summary, details, code.ToString(CultureInfo.InvariantCulture));
        }

        return new TranslatedEventText("Display or session state changed", string.Empty, null);
    }

    public static string TranslateWakeSource(string? rawWakeSource, string? wakeTypeCode = null)
    {
        if (!string.IsNullOrWhiteSpace(rawWakeSource)
            && !string.Equals(rawWakeSource.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            var cleaned = rawWakeSource.Trim();
            if (cleaned.StartsWith("Device -", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned["Device -".Length..].Trim();
            }
            else if (cleaned.StartsWith("Device:", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned["Device:".Length..].Trim();
            }

            if (cleaned.Equals("Power Button", StringComparison.OrdinalIgnoreCase))
            {
                return "Power button";
            }

            if (cleaned.Contains("Timer", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("RTC", StringComparison.OrdinalIgnoreCase))
            {
                return "Scheduled wake timer";
            }

            if (cleaned.Contains("Ethernet", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("GbE", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("Wake-on-LAN", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("Network", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("Wireless", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("LAN", StringComparison.OrdinalIgnoreCase))
            {
                return "Network / Wake-on-LAN";
            }

            if (cleaned.Contains("Mouse", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("Keyboard", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("HID", StringComparison.OrdinalIgnoreCase))
            {
                return "Mouse or keyboard";
            }

            if (cleaned.Contains("USB", StringComparison.OrdinalIgnoreCase)
                || cleaned.Contains("xHCI", StringComparison.OrdinalIgnoreCase))
            {
                var shortUsb = UsbExtensibleRegex().Replace(cleaned, " ");
                shortUsb = UsbMicrosoftSuffixRegex().Replace(shortUsb, "").Trim();
                return $"USB device ({shortUsb})";
            }

            return NormalizeAmbiguousPlainText(cleaned);
        }

        return wakeTypeCode?.Trim() switch
        {
            "1" => "Power button",
            "4" => "Scheduled wake timer",
            "5" => "Hardware device",
            "6" => "Network / Wake-on-LAN",
            _ => "Unknown wake source"
        };
    }

    public static TranslatedEventText TranslateShutdownEvent(
        string? actorFriendlyName,
        string? rawProcessPath,
        string? reasonRaw,
        string? actionRaw)
    {
        var isRestart = !string.IsNullOrWhiteSpace(actionRaw)
                        && (actionRaw.Contains("restart", StringComparison.OrdinalIgnoreCase)
                            || actionRaw.Contains("reboot", StringComparison.OrdinalIgnoreCase));

        var isWindowsUpdate = (!string.IsNullOrWhiteSpace(rawProcessPath)
                               && (rawProcessPath.Contains("TrustedInstaller", StringComparison.OrdinalIgnoreCase)
                                   || rawProcessPath.Contains("TiWorker", StringComparison.OrdinalIgnoreCase)
                                   || rawProcessPath.Contains("UsoClient", StringComparison.OrdinalIgnoreCase)
                                   || rawProcessPath.Contains("MoUsoCoreWorker", StringComparison.OrdinalIgnoreCase)))
                              || (!string.IsNullOrWhiteSpace(reasonRaw)
                                  && reasonRaw.Contains("Service Pack", StringComparison.OrdinalIgnoreCase));

        string summary;
        if (string.Equals(actorFriendlyName, "Start Menu", StringComparison.Ordinal))
        {
            summary = isRestart ? "Restarted from Start Menu" : "Shut down from Start Menu";
        }
        else if (isWindowsUpdate)
        {
            summary = isRestart ? "Restarted for Windows Update" : "Shut down for Windows Update";
        }
        else if (!string.IsNullOrWhiteSpace(rawProcessPath) && !string.IsNullOrWhiteSpace(actorFriendlyName))
        {
            summary = isRestart ? $"PC restarted (by {actorFriendlyName})" : $"PC shut down (by {actorFriendlyName})";
        }
        else
        {
            summary = isRestart ? "PC restarted" : "PC shut down";
        }

        var cleanReason = CleanShutdownReason(reasonRaw);
        return new TranslatedEventText(summary, cleanReason, reasonRaw);
    }

    public static string NormalizeAmbiguousPlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var result = text.Trim();
        result = ReasonCodeHexRegex().Replace(result, string.Empty);
        result = NumericTransitionRegex().Replace(result, "changed");
        result = RawCodeSuffixRegex().Replace(result, string.Empty);
        return MultiSpaceRegex().Replace(result, " ").Trim(' ', '-', '·', ':');
    }

    private static string MapKernelPower566Token(string token)
    {
        var t = token.Trim();
        if (t.Equals("SessionUnlock", StringComparison.OrdinalIgnoreCase)) return "Screen unlocked";
        if (t.Equals("SessionLock", StringComparison.OrdinalIgnoreCase)) return "Screen locked";
        if (t.Equals("SessionConnect", StringComparison.OrdinalIgnoreCase)
            || t.Equals("SessionRemoteConnect", StringComparison.OrdinalIgnoreCase))
            return "User session connected";
        if (t.Equals("SessionDisconnect", StringComparison.OrdinalIgnoreCase)
            || t.Equals("SessionRemoteDisconnect", StringComparison.OrdinalIgnoreCase))
            return "User session disconnected";
        if (t.Equals("ConsoleSwitch", StringComparison.OrdinalIgnoreCase)
            || t.Equals("FastUserSwitching", StringComparison.OrdinalIgnoreCase))
            return "Switched user session";

        if (t.Equals("InputHid", StringComparison.OrdinalIgnoreCase)
            || t.Equals("InputMouse", StringComparison.OrdinalIgnoreCase)
            || t.Equals("InputKeyboard", StringComparison.OrdinalIgnoreCase)
            || t.Equals("InputTouch", StringComparison.OrdinalIgnoreCase)
            || t.Equals("InputPen", StringComparison.OrdinalIgnoreCase)
            || t.Equals("InputAccelerometer", StringComparison.OrdinalIgnoreCase))
        {
            return "Display woke from mouse, keyboard, or input";
        }

        if (t.Equals("PowerButton", StringComparison.OrdinalIgnoreCase)) return "Display toggled by power button";
        if (t.Equals("IdleTimeout", StringComparison.OrdinalIgnoreCase)
            || t.Equals("ScreenOffIdle", StringComparison.OrdinalIgnoreCase))
            return "Display turned off (idle)";
        if (t.Equals("ScreenOffRequest", StringComparison.OrdinalIgnoreCase)
            || t.Equals("MonitorOff", StringComparison.OrdinalIgnoreCase))
            return "Display turned off";
        if (t.Equals("ScreenOnRequest", StringComparison.OrdinalIgnoreCase)
            || t.Equals("MonitorOn", StringComparison.OrdinalIgnoreCase))
            return "Display turned on";
        if (t.Equals("Lid", StringComparison.OrdinalIgnoreCase)
            || t.Equals("LidOpen", StringComparison.OrdinalIgnoreCase)
            || t.Equals("LidClose", StringComparison.OrdinalIgnoreCase))
            return "Display changed (lid)";
        if (t.Equals("DisplayRequest", StringComparison.OrdinalIgnoreCase)
            || t.Equals("PowerRequest", StringComparison.OrdinalIgnoreCase))
            return "Display state changed by an app or driver";
        if (t.Equals("AcDcDisplayBurst", StringComparison.OrdinalIgnoreCase)
            || t.Equals("PowerSourceChange", StringComparison.OrdinalIgnoreCase)
            || t.Equals("AcDcChange", StringComparison.OrdinalIgnoreCase))
            return "Display state changed (power source)";
        if (t.Equals("ConnectivityStateInStandby", StringComparison.OrdinalIgnoreCase))
            return "Standby network state changed";

        return $"Display or session changed ({SplitPascalCase(t)})";
    }

    private static (string Summary, bool IsMapped) MapKernelPower566NumericCode(int code) =>
        code switch
        {
            0 => ("Display toggled by power button", true),
            1 => ("Display turned off (idle)", true),
            4 => ("Display state changed by an app or driver", true),
            5 => ("Display turned off (idle)", true),
            15 or 16 or 17 => ("Display woke from mouse, keyboard, or input", true),
            28 => ("Display state changed (power source)", true),
            32 => ("Display state changed by an app or driver", true),
            35 => ("Screen locked", true),
            36 => ("Screen unlocked", true),
            50 => ("Display turned off (idle)", true),
            _ => ("Display or session state changed", false)
        };

    private static string CleanShutdownReason(string? reasonRaw)
    {
        if (string.IsNullOrWhiteSpace(reasonRaw))
        {
            return string.Empty;
        }

        var trimmed = reasonRaw.Trim();
        if (trimmed.Contains("Other (Unplanned)", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("No title for this reason", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unplanned", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return NormalizeAmbiguousPlainText(trimmed);
    }

    private static bool TryParseHex(string text, out int value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static string SplitPascalCase(string input) =>
        PascalCaseRegex().Replace(input.Trim(), " $1").Trim();

    [GeneratedRegex(@"^S(?<n>\d+)$")]
    private static partial Regex SystemPowerStateRegex();

    [GeneratedRegex(@"^D(?<n>\d+)$")]
    private static partial Regex DevicePowerStateRegex();

    [GeneratedRegex(@"with\s+Reason\s+(?<tok>[A-Za-z0-9_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DescriptionReasonRegex();

    [GeneratedRegex(@"\s*eXtensible\s*", RegexOptions.IgnoreCase)]
    private static partial Regex UsbExtensibleRegex();

    [GeneratedRegex(@"\s*-\s*[\d\.]+\s*\(Microsoft\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UsbMicrosoftSuffixRegex();

    [GeneratedRegex(@"(?:Reason\s*Code:\s*0x[0-9a-fA-F]+|\(\s*0x[0-9a-fA-F]+\s*\)|\b0x[0-9a-fA-F]{4,}\b)", RegexOptions.IgnoreCase)]
    private static partial Regex ReasonCodeHexRegex();

    [GeneratedRegex(@"transitioned\s+from\s+\d+\s+to\s+\d+", RegexOptions.IgnoreCase)]
    private static partial Regex NumericTransitionRegex();

    [GeneratedRegex(@"\(\s*Code\s+\d+\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex RawCodeSuffixRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"(?<!^)([A-Z])")]
    private static partial Regex PascalCaseRegex();
}
