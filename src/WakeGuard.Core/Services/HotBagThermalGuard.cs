using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record HotBagAssessment(
    bool IsTriggered,
    string? Reason,
    int BatteryDrainPercent = 0,
    double? ThermalRiseCelsius = null,
    double? CurrentThermalCelsius = null);

/// <summary>
/// Monitors battery-powered laptops while the lid is closed and user input is idle, triggering an immediate
/// emergency hibernate if charge drains abnormally fast or thermal telemetry rises sharply ("hot-bag").
/// </summary>
public sealed class HotBagThermalGuard
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan IdleGate = TimeSpan.FromSeconds(30);
    public const int RapidDrainPercentThreshold = 3;
    public const int CombinedDrainPercentThreshold = 2;
    public const double CombinedThermalRiseCelsiusThreshold = 3.0;
    public const double ThermalRiseCelsiusThreshold = 6.0;
    public const double MinWarmTemperatureCelsius = 55.0;
    public const double CriticalTemperatureCelsius = 75.0;
    public const double CriticalMinRiseCelsius = 2.0;
    public const double SustainedAbsoluteCeilingCelsius = 80.0;
    public static readonly TimeSpan SustainedCeilingDuration = TimeSpan.FromSeconds(60);

    private readonly Queue<(DateTimeOffset AtUtc, int BatteryPercent)> _batterySamples = new();
    private readonly Queue<(DateTimeOffset AtUtc, double ThermalCelsius)> _thermalSamples = new();
    private DateTimeOffset _lastSampleUtc = DateTimeOffset.MinValue;

    public void Reset()
    {
        _batterySamples.Clear();
        _thermalSamples.Clear();
        _lastSampleUtc = DateTimeOffset.MinValue;
    }

    public HotBagAssessment Evaluate(
        SystemTelemetrySnapshot telemetry,
        TimeSpan combinedInputIdle,
        DateTimeOffset nowUtc,
        bool enabled)
    {
        if (!enabled || !telemetry.HasBattery || !telemetry.IsOnBattery || telemetry.IsLidClosed != true)
        {
            Reset();
            return new HotBagAssessment(false, null);
        }

        if (_lastSampleUtc != default && nowUtc < _lastSampleUtc)
        {
            Reset();
        }
        _lastSampleUtc = nowUtc;

        var cutoff = nowUtc - Window;
        while (_batterySamples.Count > 0 && _batterySamples.Peek().AtUtc < cutoff)
        {
            _batterySamples.Dequeue();
        }
        while (_thermalSamples.Count > 0 && _thermalSamples.Peek().AtUtc < cutoff)
        {
            _thermalSamples.Dequeue();
        }

        if (telemetry.BatteryPercent is int pct and >= 1 and <= 100)
        {
            _batterySamples.Enqueue((nowUtc, pct));
        }

        double? currentThermal = null;
        if (telemetry.ThermalCelsius is { } temp && double.IsFinite(temp) && temp is >= 10.0 and <= 125.0)
        {
            currentThermal = temp;
            _thermalSamples.Enqueue((nowUtc, temp));
        }

        // Clamshell mode with active input: do not force emergency hibernate while the user is actively typing/moving
        if (combinedInputIdle < IdleGate)
        {
            return new HotBagAssessment(false, null);
        }

        var drain = 0;
        if (_batterySamples.Count >= 2 && telemetry.BatteryPercent is int curPct and >= 1 and <= 100)
        {
            var maxPct = 0;
            foreach (var (_, samplePct) in _batterySamples)
            {
                if (samplePct > maxPct) maxPct = samplePct;
            }
            drain = Math.Max(0, maxPct - curPct);
        }

        double? thermalRise = null;
        if (_thermalSamples.Count >= 2 && currentThermal is { } curT)
        {
            var minT = double.MaxValue;
            foreach (var (_, sampleT) in _thermalSamples)
            {
                if (sampleT < minT) minT = sampleT;
            }
            thermalRise = Math.Max(0.0, curT - minT);
        }

        if (drain >= RapidDrainPercentThreshold)
        {
            return new HotBagAssessment(
                true,
                $"Lid-closed hot-bag emergency: battery dropped {drain}% within 5m while idle on battery",
                drain,
                thermalRise,
                currentThermal);
        }

        if (drain >= CombinedDrainPercentThreshold && thermalRise is >= CombinedThermalRiseCelsiusThreshold)
        {
            return new HotBagAssessment(
                true,
                $"Lid-closed hot-bag emergency: battery dropped {drain}% and temperature rose +{thermalRise.Value:0.#}°C ({currentThermal:0.#}°C) while idle",
                drain,
                thermalRise,
                currentThermal);
        }

        if (currentThermal is { } t && thermalRise is { } rise)
        {
            if ((t >= MinWarmTemperatureCelsius && rise >= ThermalRiseCelsiusThreshold)
                || (t >= CriticalTemperatureCelsius && rise >= CriticalMinRiseCelsius))
            {
                return new HotBagAssessment(
                    true,
                    $"Lid-closed thermal emergency: temperature rose +{rise:0.#}°C to {t:0.#}°C while idle on battery",
                    drain,
                    rise,
                    t);
            }
        }

        if (currentThermal is >= SustainedAbsoluteCeilingCelsius && combinedInputIdle >= SustainedCeilingDuration)
        {
            var hasSpan = false;
            var allAboveCeiling = true;
            var ceilingStart = nowUtc - SustainedCeilingDuration;
            foreach (var (atUtc, sampleT) in _thermalSamples)
            {
                if (nowUtc - atUtc >= SustainedCeilingDuration)
                {
                    hasSpan = true;
                }
                if (atUtc >= ceilingStart && sampleT < SustainedAbsoluteCeilingCelsius)
                {
                    allAboveCeiling = false;
                    break;
                }
            }

            if (hasSpan && allAboveCeiling)
            {
                return new HotBagAssessment(
                    true,
                    $"Lid-closed thermal emergency: temperature sustained at {currentThermal.Value:0.#}°C while idle on battery",
                    drain,
                    thermalRise ?? 0.0,
                    currentThermal);
            }
        }

        return new HotBagAssessment(false, null, drain, thermalRise, currentThermal);
    }
}
