namespace WakeGuard.Core.Interop;

public static class PowerBroadcastConstants
{
    public const int WmPowerBroadcast = 0x0218;
    public const int PbtApmSuspend = 0x0004;
    public const int PbtApmResumeSuspend = 0x0007;
    public const int PbtApmResumeAutomatic = 0x0012;
    public const int PbtPowerSettingChange = 0x8013;

    public static readonly Guid GuidConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    public static readonly Guid GuidActivePowerScheme = new("31f9f286-5084-42fe-b720-2b0264993763");
    public static readonly Guid GuidLidSwitchStateChange = new("ba3e0f4d-b817-4094-a2d1-d56379e6a0f3");

    public static readonly Guid GuidVideoSubgroup = new("7516b95f-f776-4464-8c53-06167f40cc99");
    public static readonly Guid GuidVideoIdle = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");

    public static readonly Guid GuidSleepSubgroup = new("238C9FA8-0AAD-41ED-83F4-97BE242C8F20");
    public static readonly Guid GuidStandbyIdle = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    public static readonly Guid GuidHibernateIdle = new("9d7815a6-7ee4-497e-8888-515a05f02364");

    public static readonly Guid GuidRtcWake = new("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");
    public static readonly Guid GuidAwayModePolicy = new("25dfa149-5dd1-4736-b5ab-e8a37b5b8187");

    // Standard built-in Windows power scheme GUIDs
    public static readonly Guid SchemeBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid SchemeHighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid SchemePowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid SchemeUltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    public static IReadOnlyList<(string Key, string Name, Guid Guid)> StandardWindowsPlans { get; } =
    [
        ("balanced", "Balanced", SchemeBalanced),
        ("high_perf", "High performance", SchemeHighPerformance),
        ("power_saver", "Power saver", SchemePowerSaver),
        ("ultimate_perf", "Ultimate Performance", SchemeUltimatePerformance)
    ];
}
