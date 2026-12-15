using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Probes CPU, GPU architecture (DXGI + WDDM + D3D12), ACPI platform role, SMBIOS chassis/OS role,
/// standby capabilities, display topology, and dedicated media-server activity silently at startup
/// without blocking external processes or UI prompts.
/// </summary>
public sealed partial class WindowsHardwareProfileProvider : IHardwareProfileProvider
{
    private const uint PowerPlatformRoleV2 = 2u;
    private const int WbemFlagReturnImmediately = 0x10;
    private const int WbemFlagForwardOnly = 0x20;

    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint KmtQueryAdapterType = 15u;
    private const uint D3dFeatureLevel11_0 = 0xB000u;
    private const uint D3d12FeatureArchitecture = 0u;
    private const uint D3d12FeatureArchitecture1 = 16u;

    private static readonly TimeSpan WmiQueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GpuQueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly Guid IidIdxgifactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidId3d12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");

    private readonly ISystemPowerController _powerController;

    public WindowsHardwareProfileProvider(ISystemPowerController powerController)
    {
        _powerController = powerController;
    }

    public HardwareProfileSnapshot Probe()
    {
        var caps = _powerController.GetPowerCapabilities();
        var cpuName = ReadCpuName();
        var (gpuName, hasDiscreteGpu) = ReadGpuInfo();
        var (displayCount, hasExternal, hasInternal, hasTvOrAvr) = WindowsSystemTelemetryProvider.SampleDisplayTopology();
        var platformRole = ReadAcpiPlatformRole();
        var (chassisTypes, pcSystemType, osProductType) = ReadWmiPlatformFacts();
        var hasDedicatedMediaServer = DetectInboundServerOrMediaHost();

        return new HardwareProfileSnapshot(
            CpuName: cpuName,
            PrimaryGpuName: gpuName,
            HasDiscreteGpu: hasDiscreteGpu,
            HasBattery: caps.HasBattery,
            IsModernStandbyS0ix: caps.IsModernStandbyS0ix,
            SupportsS3: caps.SupportsS3,
            IsHibernateAvailable: caps.IsHibernateAvailable,
            HasLid: caps.HasLid,
            ActiveDisplayCount: displayCount,
            HasExternalMonitor: hasExternal,
            HasInternalPanel: hasInternal,
            HasInboundServerActivityOrShares: hasDedicatedMediaServer,
            HasTvOrAvrDisplay: hasTvOrAvr,
            PlatformRole: platformRole,
            ChassisTypes: chassisTypes,
            PcSystemType: pcSystemType,
            OsProductType: osProductType,
            HasActiveDisplayOverride: displayCount > 0);
    }

    internal static AcpiPlatformRole ReadAcpiPlatformRole()
    {
        try
        {
            var raw = PowerDeterminePlatformRoleEx(PowerPlatformRoleV2);
            return raw <= (uint)AcpiPlatformRole.Slate
                ? (AcpiPlatformRole)raw
                : AcpiPlatformRole.Unspecified;
        }
        catch
        {
            return AcpiPlatformRole.Unspecified;
        }
    }

    internal static (IReadOnlyList<int>? ChassisTypes, int? PcSystemType, int? OsProductType) ReadWmiPlatformFacts()
    {
        IReadOnlyList<int>? chassisTypes = null;
        int? pcSystemType = null;
        int? osProductType = null;
        var completed = false;

        try
        {
            // WbemScripting.SWbemLocator is ThreadingModel=Apartment (STA); isolating it on its own STA thread
            // prevents COM from deadlocking against an unpumped STA UI/test thread when called from an MTA thread.
            var worker = new Thread(() =>
            {
                (chassisTypes, pcSystemType, osProductType) = ReadWmiPlatformFactsCore();
                Volatile.Write(ref completed, true);
            })
            {
                IsBackground = true,
                Name = "WakeGuard-WmiProbe"
            };
            if (OperatingSystem.IsWindows())
            {
                worker.SetApartmentState(ApartmentState.STA);
            }
            worker.Start();

            if (!worker.Join(WmiQueryTimeout) || !Volatile.Read(ref completed))
            {
                chassisTypes = null;
                pcSystemType = null;
                osProductType = null;
            }
        }
        catch
        {
            chassisTypes = null;
            pcSystemType = null;
            osProductType = null;
        }

        osProductType ??= ReadOsProductTypeFromRegistry();
        return (chassisTypes, pcSystemType, osProductType);
    }

    private static (IReadOnlyList<int>? ChassisTypes, int? PcSystemType, int? OsProductType) ReadWmiPlatformFactsCore()
    {
        List<int>? chassisTypes = null;
        int? pcSystemType = null;
        int? osProductType = null;

        object? locator = null;
        object? services = null;
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is not null)
            {
                locator = Activator.CreateInstance(locatorType);
                if (locator is not null)
                {
                    services = locatorType.InvokeMember(
                        "ConnectServer",
                        BindingFlags.InvokeMethod,
                        binder: null,
                        target: locator,
                        args: [".", @"root\cimv2"]);

                    if (services is not null)
                    {
                        chassisTypes = QueryChassisTypes(services);
                        pcSystemType = QueryPcSystemType(services);
                        osProductType = QueryOsProductType(services);
                    }
                }
            }
        }
        catch
        {
            // Fall through to registry fallback for OS product type
        }
        finally
        {
            ReleaseCom(services);
            ReleaseCom(locator);
        }

        return (chassisTypes, pcSystemType, osProductType);
    }

    private static List<int>? QueryChassisTypes(object services)
    {
        var collected = new List<int>();
        ForEachWmiObject(services, "SELECT ChassisTypes FROM Win32_SystemEnclosure", item =>
        {
            var raw = TryGetWmiProperty(item, "ChassisTypes");
            if (raw is Array array)
            {
                foreach (var element in array)
                {
                    if (TryConvertToInt32(element, out var code) && code > 0 && !collected.Contains(code))
                    {
                        collected.Add(code);
                    }
                }
            }
            else if (TryConvertToInt32(raw, out var single) && single > 0 && !collected.Contains(single))
            {
                collected.Add(single);
            }
        });

        return collected.Count > 0 ? collected : null;
    }

    private static int? QueryPcSystemType(object services)
    {
        int? result = null;
        var queriedEx = ForEachWmiObject(services, "SELECT PCSystemTypeEx, PCSystemType FROM Win32_ComputerSystem", item =>
        {
            if (result is not null)
            {
                return;
            }

            if (TryConvertToInt32(TryGetWmiProperty(item, "PCSystemTypeEx"), out var exVal) && exVal > 0)
            {
                result = exVal;
                return;
            }

            if (TryConvertToInt32(TryGetWmiProperty(item, "PCSystemType"), out var stdVal) && stdVal > 0)
            {
                result = stdVal;
            }
        });

        if (!queriedEx && result is null)
        {
            ForEachWmiObject(services, "SELECT PCSystemType FROM Win32_ComputerSystem", item =>
            {
                if (result is null
                    && TryConvertToInt32(TryGetWmiProperty(item, "PCSystemType"), out var stdVal)
                    && stdVal > 0)
                {
                    result = stdVal;
                }
            });
        }

        return result;
    }

    private static int? QueryOsProductType(object services)
    {
        int? result = null;
        ForEachWmiObject(services, "SELECT ProductType FROM Win32_OperatingSystem", item =>
        {
            if (result is null
                && TryConvertToInt32(TryGetWmiProperty(item, "ProductType"), out var productType)
                && productType > 0)
            {
                result = productType;
            }
        });

        return result;
    }

    private static bool ForEachWmiObject(object services, string wql, Action<object> visitor)
    {
        object? results = null;
        try
        {
            results = services.GetType().InvokeMember(
                "ExecQuery",
                BindingFlags.InvokeMethod,
                binder: null,
                target: services,
                args: [wql, "WQL", WbemFlagReturnImmediately | WbemFlagForwardOnly]);

            if (results is not IEnumerable enumerable)
            {
                return false;
            }

            var enumerator = enumerable.GetEnumerator();
            try
            {
                while (enumerator.MoveNext())
                {
                    var item = enumerator.Current;
                    if (item is null)
                    {
                        continue;
                    }

                    try
                    {
                        visitor(item);
                    }
                    finally
                    {
                        ReleaseCom(item);
                    }
                }
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
                ReleaseCom(enumerator);
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(results);
        }
    }

    private static object? TryGetWmiProperty(object item, string propertyName)
    {
        object? properties = null;
        object? property = null;
        try
        {
            properties = item.GetType().InvokeMember(
                "Properties_",
                BindingFlags.GetProperty,
                binder: null,
                target: item,
                args: null);
            if (properties is null)
            {
                return null;
            }

            property = properties.GetType().InvokeMember(
                "Item",
                BindingFlags.InvokeMethod,
                binder: null,
                target: properties,
                args: [propertyName]);
            if (property is null)
            {
                return null;
            }

            return property.GetType().InvokeMember(
                "Value",
                BindingFlags.GetProperty,
                binder: null,
                target: property,
                args: null);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(property);
            ReleaseCom(properties);
        }
    }

    private static bool TryConvertToInt32(object? value, out int result)
    {
        result = 0;
        if (value is null || value is DBNull)
        {
            return false;
        }

        try
        {
            result = Convert.ToInt32(value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int? ReadOsProductTypeFromRegistry()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
            var raw = key?.GetValue("ProductType") as string;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return raw.Trim().ToUpperInvariant() switch
            {
                "WINNT" => 1,
                "LANMANNT" => 2,
                "SERVERNT" => 3,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
                // Ignore teardown errors
            }
        }
    }

    internal static (string PrimaryGpuName, bool HasDiscreteGpu) ReadGpuInfo()
    {
        var adapters = EnumerateDxgiAdaptersWithTimeout();
        var hasDiscrete = GpuArchitectureClassifier.HasDiscreteGpu(adapters);
        var primaryName = GpuArchitectureClassifier.SelectPrimaryGpuName(adapters, ReadFallbackGpuNameFromRegistry());
        return (primaryName, hasDiscrete);
    }

    private static List<GpuAdapterFacts> EnumerateDxgiAdaptersWithTimeout()
    {
        List<GpuAdapterFacts>? result = null;
        var completed = false;
        try
        {
            var worker = new Thread(() =>
            {
                result = EnumerateDxgiAdapters();
                Volatile.Write(ref completed, true);
            })
            {
                IsBackground = true,
                Name = "WakeGuard-GpuProbe"
            };
            if (OperatingSystem.IsWindows())
            {
                worker.SetApartmentState(ApartmentState.MTA);
            }
            worker.Start();

            if (worker.Join(GpuQueryTimeout) && Volatile.Read(ref completed) && result is not null)
            {
                return result;
            }
        }
        catch
        {
            // Fail closed on restricted/headless environments
        }

        return [];
    }

    private static unsafe List<GpuAdapterFacts> EnumerateDxgiAdapters()
    {
        var adapters = new List<GpuAdapterFacts>();
        var pFactory = IntPtr.Zero;
        try
        {
            var hr = CreateDXGIFactory1(in IidIdxgifactory1, out pFactory);
            if (hr < 0 || pFactory == IntPtr.Zero)
            {
                return adapters;
            }

            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtableSlot(pFactory, 12);
            for (uint index = 0; index < 32; index++)
            {
                var pAdapter = IntPtr.Zero;
                try
                {
                    var enumHr = enumAdapters1(pFactory, index, out pAdapter);
                    if (enumHr == DxgiErrorNotFound || enumHr < 0 || pAdapter == IntPtr.Zero)
                    {
                        break;
                    }

                    var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, DxgiAdapterDesc1*, int>)GetVtableSlot(pAdapter, 10);
                    DxgiAdapterDesc1 desc;
                    if (getDesc1(pAdapter, &desc) < 0)
                    {
                        continue;
                    }

                    var description = ReadFixedDescription(&desc);
                    var isSoftwareOrWarp = (desc.Flags & GpuArchitectureClassifier.DxgiAdapterFlagSoftware) != 0
                        || desc.VendorId == GpuArchitectureClassifier.MicrosoftSoftwareVendorId;

                    bool? wddmSoftware = null;
                    bool? wddmIndirect = null;
                    bool? wddmHybridDiscrete = null;
                    bool? wddmHybridIntegrated = null;
                    bool? d3d12Uma = null;

                    if (!isSoftwareOrWarp)
                    {
                        (wddmSoftware, wddmIndirect, wddmHybridDiscrete, wddmHybridIntegrated) = QueryWddmAdapterType(desc.AdapterLuid);

                        if (wddmSoftware != true
                            && wddmIndirect != true
                            && wddmHybridDiscrete != true
                            && wddmHybridIntegrated != true)
                        {
                            d3d12Uma = QueryD3d12Uma(pAdapter);
                        }
                    }

                    adapters.Add(new GpuAdapterFacts(
                        VendorId: desc.VendorId,
                        Flags: desc.Flags,
                        DedicatedVideoMemoryBytes: desc.DedicatedVideoMemory,
                        WddmSoftwareDevice: wddmSoftware,
                        WddmIndirectDisplayDevice: wddmIndirect,
                        WddmHybridDiscrete: wddmHybridDiscrete,
                        WddmHybridIntegrated: wddmHybridIntegrated,
                        D3d12Uma: d3d12Uma,
                        Description: description));
                }
                finally
                {
                    if (pAdapter != IntPtr.Zero)
                    {
                        Marshal.Release(pAdapter);
                    }
                }
            }
        }
        catch
        {
            // Fail closed without throwing on headless/restricted environments
        }
        finally
        {
            if (pFactory != IntPtr.Zero)
            {
                Marshal.Release(pFactory);
            }
        }

        return adapters;
    }

    private static unsafe (bool? SoftwareDevice, bool? IndirectDisplayDevice, bool? HybridDiscrete, bool? HybridIntegrated) QueryWddmAdapterType(Luid adapterLuid)
    {
        var openArgs = new D3dkmtOpenAdapterFromLuid { AdapterLuid = adapterLuid };
        var openStatus = -1;
        try
        {
            openStatus = D3DKMTOpenAdapterFromLuid(ref openArgs);
            if (openStatus != 0 || openArgs.hAdapter == 0)
            {
                return (null, null, null, null);
            }

            uint adapterTypeFlags = 0;
            var queryArgs = new D3dkmtQueryAdapterInfo
            {
                hAdapter = openArgs.hAdapter,
                Type = KmtQueryAdapterType,
                pPrivateDriverData = (IntPtr)(&adapterTypeFlags),
                PrivateDriverDataSize = sizeof(uint)
            };

            if (D3DKMTQueryAdapterInfo(ref queryArgs) != 0)
            {
                return (null, null, null, null);
            }

            var softwareDevice = (adapterTypeFlags & (1u << 2)) != 0;
            var hybridDiscrete = (adapterTypeFlags & (1u << 4)) != 0;
            var hybridIntegrated = (adapterTypeFlags & (1u << 5)) != 0;
            var indirectDisplay = (adapterTypeFlags & (1u << 6)) != 0;
            return (softwareDevice, indirectDisplay, hybridDiscrete, hybridIntegrated);
        }
        catch
        {
            return (null, null, null, null);
        }
        finally
        {
            if (openStatus == 0 && openArgs.hAdapter != 0)
            {
                try
                {
                    var closeArgs = new D3dkmtCloseAdapter { hAdapter = openArgs.hAdapter };
                    _ = D3DKMTCloseAdapter(ref closeArgs);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }
    }

    private static unsafe bool? QueryD3d12Uma(IntPtr pAdapter)
    {
        var pDevice = IntPtr.Zero;
        try
        {
            var hr = D3D12CreateDevice(pAdapter, D3dFeatureLevel11_0, in IidId3d12Device, out pDevice);
            if (hr < 0 || pDevice == IntPtr.Zero)
            {
                return null;
            }

            var checkFeatureSupport = (delegate* unmanaged[Stdcall]<IntPtr, uint, void*, uint, int>)GetVtableSlot(pDevice, 13);

            var arch1 = new D3d12FeatureDataArchitecture1();
            if (checkFeatureSupport(pDevice, D3d12FeatureArchitecture1, &arch1, (uint)sizeof(D3d12FeatureDataArchitecture1)) >= 0)
            {
                return arch1.UMA != 0;
            }

            var arch0 = new D3d12FeatureDataArchitecture();
            if (checkFeatureSupport(pDevice, D3d12FeatureArchitecture, &arch0, (uint)sizeof(D3d12FeatureDataArchitecture)) >= 0)
            {
                return arch0.UMA != 0;
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pDevice != IntPtr.Zero)
            {
                Marshal.Release(pDevice);
            }
        }
    }

    private static unsafe string ReadFixedDescription(DxgiAdapterDesc1* desc)
    {
        var span = new ReadOnlySpan<char>(desc->Description, 128);
        var nul = span.IndexOf('\0');
        if (nul >= 0)
        {
            span = span[..nul];
        }

        return span.Trim().ToString();
    }

    private static unsafe IntPtr GetVtableSlot(IntPtr comObject, int slotIndex)
    {
        var vtable = *(IntPtr**)comObject;
        return vtable[slotIndex];
    }

    private static string? ReadFallbackGpuNameFromRegistry()
    {
        try
        {
            const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var classKey = Registry.LocalMachine.OpenSubKey(classPath);
            if (classKey is null)
            {
                return null;
            }

            string? fallbackGpu = null;
            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !char.IsDigit(subName[0]))
                {
                    continue;
                }

                using var subKey = classKey.OpenSubKey(subName);
                var desc = subKey?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                if (desc.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackGpu ??= desc.Trim();
                    continue;
                }

                return desc.Trim();
            }

            return fallbackGpu;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("ProcessorNameString") as string;
            return string.IsNullOrWhiteSpace(raw) ? "Unknown CPU" : raw.Trim();
        }
        catch
        {
            return "Unknown CPU";
        }
    }

    private static bool DetectInboundServerOrMediaHost()
    {
        try
        {
            if (NetworkConnectionOwners.GetDedicatedMediaServerSession(DateTimeOffset.UtcNow).Active)
            {
                return true;
            }
        }
        catch
        {
            // Ignore transient TCP table read issues
        }

        try
        {
            if (ProcessSnapshot.TryReadCached(DateTimeOffset.UtcNow, out var procs, out _))
            {
                foreach (var p in procs.Values)
                {
                    if (MachineArchetypeDetector.IsDedicatedMediaServerProcess(p.Name))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore snapshot failures
        }

        return false;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerDeterminePlatformRoleEx(uint version);

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [LibraryImport("d3d12.dll")]
    private static partial int D3D12CreateDevice(IntPtr pAdapter, uint minimumFeatureLevel, in Guid riid, out IntPtr ppDevice);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTOpenAdapterFromLuid(ref D3dkmtOpenAdapterFromLuid pData);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryAdapterInfo(ref D3dkmtQueryAdapterInfo pData);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTCloseAdapter(ref D3dkmtCloseAdapter pData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtOpenAdapterFromLuid
    {
        public Luid AdapterLuid;
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtCloseAdapter
    {
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtQueryAdapterInfo
    {
        public uint hAdapter;
        public uint Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3d12FeatureDataArchitecture
    {
        public uint NodeIndex;
        public int TileBasedRenderer;
        public int UMA;
        public int CacheCoherentUMA;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3d12FeatureDataArchitecture1
    {
        public uint NodeIndex;
        public int TileBasedRenderer;
        public int UMA;
        public int CacheCoherentUMA;
        public int IsolatedMMU;
    }
}
