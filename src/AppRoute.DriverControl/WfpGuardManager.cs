using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AppRoute.DriverControl;

public static class WfpGuardManager
{
    public static readonly Guid ProviderKey = new("c36d96a3-c9a9-4c32-9d90-a298f02361d4");
    public static readonly Guid SublayerKey = new("2207d920-4a13-4b9e-9b28-2d5820c4737a");
    public static readonly Guid DnsSublayerKey = new("5b9c3e10-8a41-4d27-9f12-7c84e2a19b03");
    public static readonly Guid BootSublayerKey = new("6c4a8d21-9b52-4e38-a104-8d95f3b20c14");
    public static readonly Guid LayerAleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    public static readonly Guid LayerAleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    public static readonly Guid ConditionAleAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    public static readonly Guid ConditionIpRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    public static readonly Guid ConditionFlags = new("632ce23b-5167-435c-86d7-e903684aa80c");
    public static readonly Guid ConditionIpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    public static readonly Guid ConditionIpLocalInterface = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4");

    private const string PerAppGuardPrefix = "AppRoute persistent";
    private const string DnsGuardPrefix = "AppRoute DNS guard";
    private const string BootGuardPrefix = "AppRoute boot guard";
    private const string TunnelPermitPrefix = "AppRoute Wintun permit";

    private const uint RpcCAuthnWinnt = 10;
    private const uint FwpmSessionFlagDynamic = 0x00000001;
    private const uint FwpmProviderFlagPersistent = 0x00000001;
    private const uint FwpmSublayerFlagPersistent = 0x00000001;
    private const uint FwpmFilterFlagPersistent = 0x00000001;
    private const uint FwpmFilterFlagBoottime = 0x00000002;
    private const uint FwpDataTypeUint8 = 1;
    private const uint FwpDataTypeUint16 = 2;
    private const uint FwpDataTypeUint32 = 3;
    private const uint FwpDataTypeUint64 = 4;
    private const uint FwpDataTypeByteBlob = 12;
    private const uint FwpMatchEqual = 0;
    private const uint FwpMatchFlagsAllSet = 7;
    private const uint FwpMatchFlagsNoneSet = 8;
    private const uint FwpConditionFlagIsLoopback = 0x00000001;
    private const uint FwpActionBlock = 0x00001001;
    private const uint FwpActionPermit = 0x00001002;

    private const uint FwpErrFilterNotFound = 0x80320003;
    private const uint FwpErrProviderNotFound = 0x80320005;
    private const uint FwpErrSublayerNotFound = 0x80320007;
    private const uint FwpErrAlreadyExists = 0x80320009;
    private const uint FwpErrInUse = 0x8032000A;

    public static int SyncPersistentGuards(IReadOnlyList<string> executablePaths)
    {
        ArgumentNullException.ThrowIfNull(executablePaths);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        var normalized = executablePaths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var engine = OpenEngine();
        try
        {
            Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
            var committed = false;
            try
            {
                EnsureProviderAndSublayer(engine);
                DeletePersistentFilters(engine, PerAppGuardPrefix, FwpmFilterFlagPersistent);

                var installed = 0;
                var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
                try
                {
                    Marshal.StructureToPtr(ProviderKey, providerPtr, false);
                    foreach (var exePath in normalized)
                    {
                        var appIdBlob = IntPtr.Zero;
                        var conditionPtr = IntPtr.Zero;
                        try
                        {
                            Check(FwpmGetAppIdFromFileName0(exePath, out appIdBlob),
                                $"FwpmGetAppIdFromFileName0({exePath})");

                            var condition = new FwpmFilterCondition0
                            {
                                fieldKey = ConditionAleAppId,
                                matchType = FwpMatchEqual,
                                conditionValue = new FwpConditionValue0
                                {
                                    type = FwpDataTypeByteBlob,
                                    value = appIdBlob
                                }
                            };
                            conditionPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FwpmFilterCondition0>());
                            Marshal.StructureToPtr(condition, conditionPtr, false);

                            installed += AddFilter(engine, providerPtr, SublayerKey, conditionPtr, 1,
                                LayerAleAuthConnectV4, "AppRoute persistent IPv4 guard",
                                weight: 5, FwpActionBlock, FwpmFilterFlagPersistent);
                            installed += AddFilter(engine, providerPtr, SublayerKey, conditionPtr, 1,
                                LayerAleAuthConnectV6, "AppRoute persistent IPv6 guard",
                                weight: 5, FwpActionBlock, FwpmFilterFlagPersistent);
                        }
                        finally
                        {
                            if (conditionPtr != IntPtr.Zero) Marshal.FreeHGlobal(conditionPtr);
                            if (appIdBlob != IntPtr.Zero) FwpmFreeMemory0(ref appIdBlob);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(providerPtr);
                }

                Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
                committed = true;
                return installed;
            }
            finally
            {
                if (!committed) FwpmTransactionAbort0(engine);
            }
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int RemoveAllPersistentGuards(bool removeProviderAndSublayer = true)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        var engine = OpenEngine();
        try
        {
            Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
            var committed = false;
            try
            {
                var removed = DeletePersistentFilters(engine, null, FwpmFilterFlagPersistent | FwpmFilterFlagBoottime);
                if (removeProviderAndSublayer)
                {
                    var bootSublayerKey = BootSublayerKey;
                    var bootSlErr = FwpmSubLayerDeleteByKey0(engine, ref bootSublayerKey);
                    if (bootSlErr is not (0 or FwpErrSublayerNotFound or FwpErrInUse))
                        ThrowWfpError("FwpmSubLayerDeleteByKey0(BootSublayerKey)", bootSlErr);

                    var dnsSublayerKey = DnsSublayerKey;
                    var dnsSlErr = FwpmSubLayerDeleteByKey0(engine, ref dnsSublayerKey);
                    if (dnsSlErr is not (0 or FwpErrSublayerNotFound or FwpErrInUse))
                        ThrowWfpError("FwpmSubLayerDeleteByKey0(DnsSublayerKey)", dnsSlErr);

                    var sublayerKey = SublayerKey;
                    var slErr = FwpmSubLayerDeleteByKey0(engine, ref sublayerKey);
                    if (slErr is not (0 or FwpErrSublayerNotFound or FwpErrInUse))
                        ThrowWfpError("FwpmSubLayerDeleteByKey0", slErr);

                    var providerKey = ProviderKey;
                    var provErr = FwpmProviderDeleteByKey0(engine, ref providerKey);
                    if (provErr is not (0 or FwpErrProviderNotFound or FwpErrInUse))
                        ThrowWfpError("FwpmProviderDeleteByKey0", provErr);
                }

                Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
                committed = true;
                return removed;
            }
            finally
            {
                if (!committed) FwpmTransactionAbort0(engine);
            }
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int SyncDnsLeakGuards(bool enabled, string? serviceExecutablePath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (enabled && string.IsNullOrWhiteSpace(serviceExecutablePath))
            throw new ArgumentException("Service executable path is required when enabling DNS guards.", nameof(serviceExecutablePath));

        var engine = OpenEngine();
        try
        {
            Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
            var committed = false;
            try
            {
                EnsureProviderAndSublayer(engine);
                EnsureDnsSublayer(engine);
                DeletePersistentFilters(engine, DnsGuardPrefix, FwpmFilterFlagPersistent);

                var installed = 0;
                if (enabled)
                {
                    var fullExePath = Path.GetFullPath(serviceExecutablePath!);
                    var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
                    var appIdBlob = IntPtr.Zero;
                    var condSize = Marshal.SizeOf<FwpmFilterCondition0>();
                    var twoCondsPtr = Marshal.AllocHGlobal(condSize * 2);
                    var oneCondPtr = Marshal.AllocHGlobal(condSize);
                    try
                    {
                        Marshal.StructureToPtr(ProviderKey, providerPtr, false);
                        Check(FwpmGetAppIdFromFileName0(fullExePath, out appIdBlob),
                            $"FwpmGetAppIdFromFileName0({fullExePath})");

                        var appCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionAleAppId,
                            matchType = FwpMatchEqual,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeByteBlob,
                                value = appIdBlob
                            }
                        };
                        var nonLoopbackCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionFlags,
                            matchType = FwpMatchFlagsNoneSet,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint32,
                                value = new IntPtr(FwpConditionFlagIsLoopback)
                            }
                        };

                        foreach (var port in new ushort[] { 53, 853 })
                        {
                            var portCond = new FwpmFilterCondition0
                            {
                                fieldKey = ConditionIpRemotePort,
                                matchType = FwpMatchEqual,
                                conditionValue = new FwpConditionValue0
                                {
                                    type = FwpDataTypeUint16,
                                    value = new IntPtr(port)
                                }
                            };

                            // Permit service executable (weight 12).
                            Marshal.StructureToPtr(appCond, twoCondsPtr, false);
                            Marshal.StructureToPtr(portCond, IntPtr.Add(twoCondsPtr, condSize), false);
                            installed += AddFilter(engine, providerPtr, DnsSublayerKey, twoCondsPtr, 2,
                                LayerAleAuthConnectV4, $"{DnsGuardPrefix} permit service {port} V4",
                                weight: 12, FwpActionPermit, FwpmFilterFlagPersistent);
                            installed += AddFilter(engine, providerPtr, DnsSublayerKey, twoCondsPtr, 2,
                                LayerAleAuthConnectV6, $"{DnsGuardPrefix} permit service {port} V6",
                                weight: 12, FwpActionPermit, FwpmFilterFlagPersistent);

                            // Block external DNS (weight 10). Port 53 excludes loopback so 127.0.0.1/[::1] remain allowed.
                            if (port == 53)
                            {
                                Marshal.StructureToPtr(portCond, twoCondsPtr, false);
                                Marshal.StructureToPtr(nonLoopbackCond, IntPtr.Add(twoCondsPtr, condSize), false);
                                installed += AddFilter(engine, providerPtr, DnsSublayerKey, twoCondsPtr, 2,
                                    LayerAleAuthConnectV4, $"{DnsGuardPrefix} block external 53 V4",
                                    weight: 10, FwpActionBlock, FwpmFilterFlagPersistent);
                                installed += AddFilter(engine, providerPtr, DnsSublayerKey, twoCondsPtr, 2,
                                    LayerAleAuthConnectV6, $"{DnsGuardPrefix} block external 53 V6",
                                    weight: 10, FwpActionBlock, FwpmFilterFlagPersistent);
                            }
                            else
                            {
                                Marshal.StructureToPtr(portCond, oneCondPtr, false);
                                installed += AddFilter(engine, providerPtr, DnsSublayerKey, oneCondPtr, 1,
                                    LayerAleAuthConnectV4, $"{DnsGuardPrefix} block external 853 V4",
                                    weight: 10, FwpActionBlock, FwpmFilterFlagPersistent);
                                installed += AddFilter(engine, providerPtr, DnsSublayerKey, oneCondPtr, 1,
                                    LayerAleAuthConnectV6, $"{DnsGuardPrefix} block external 853 V6",
                                    weight: 10, FwpActionBlock, FwpmFilterFlagPersistent);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(oneCondPtr);
                        Marshal.FreeHGlobal(twoCondsPtr);
                        if (appIdBlob != IntPtr.Zero) FwpmFreeMemory0(ref appIdBlob);
                        Marshal.FreeHGlobal(providerPtr);
                    }
                }

                Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
                committed = true;
                return installed;
            }
            finally
            {
                if (!committed) FwpmTransactionAbort0(engine);
            }
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int SyncBootGuard(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        var engine = OpenEngine();
        try
        {
            Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
            var committed = false;
            try
            {
                EnsureProviderAndSublayer(engine);
                EnsureBootSublayer(engine);
                DeletePersistentFilters(engine, BootGuardPrefix, FwpmFilterFlagBoottime);

                var installed = 0;
                if (enabled)
                {
                    var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
                    var condSize = Marshal.SizeOf<FwpmFilterCondition0>();
                    var oneCondPtr = Marshal.AllocHGlobal(condSize);
                    var twoCondsPtr = Marshal.AllocHGlobal(condSize * 2);
                    try
                    {
                        Marshal.StructureToPtr(ProviderKey, providerPtr, false);

                        var loopbackCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionFlags,
                            matchType = FwpMatchFlagsAllSet,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint32,
                                value = new IntPtr(FwpConditionFlagIsLoopback)
                            }
                        };
                        Marshal.StructureToPtr(loopbackCond, oneCondPtr, false);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, oneCondPtr, 1,
                            LayerAleAuthConnectV4, $"{BootGuardPrefix} permit loopback V4",
                            weight: 12, FwpActionPermit, FwpmFilterFlagBoottime);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, oneCondPtr, 1,
                            LayerAleAuthConnectV6, $"{BootGuardPrefix} permit loopback V6",
                            weight: 12, FwpActionPermit, FwpmFilterFlagBoottime);

                        var udpCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionIpProtocol,
                            matchType = FwpMatchEqual,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint8,
                                value = new IntPtr(17)
                            }
                        };
                        var dhcpV4PortCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionIpRemotePort,
                            matchType = FwpMatchEqual,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint16,
                                value = new IntPtr(67)
                            }
                        };
                        Marshal.StructureToPtr(udpCond, twoCondsPtr, false);
                        Marshal.StructureToPtr(dhcpV4PortCond, IntPtr.Add(twoCondsPtr, condSize), false);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, twoCondsPtr, 2,
                            LayerAleAuthConnectV4, $"{BootGuardPrefix} permit DHCPv4",
                            weight: 12, FwpActionPermit, FwpmFilterFlagBoottime);

                        var dhcpV6PortCond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionIpRemotePort,
                            matchType = FwpMatchEqual,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint16,
                                value = new IntPtr(547)
                            }
                        };
                        Marshal.StructureToPtr(udpCond, twoCondsPtr, false);
                        Marshal.StructureToPtr(dhcpV6PortCond, IntPtr.Add(twoCondsPtr, condSize), false);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, twoCondsPtr, 2,
                            LayerAleAuthConnectV6, $"{BootGuardPrefix} permit DHCPv6",
                            weight: 12, FwpActionPermit, FwpmFilterFlagBoottime);

                        var icmpV6Cond = new FwpmFilterCondition0
                        {
                            fieldKey = ConditionIpProtocol,
                            matchType = FwpMatchEqual,
                            conditionValue = new FwpConditionValue0
                            {
                                type = FwpDataTypeUint8,
                                value = new IntPtr(58)
                            }
                        };
                        Marshal.StructureToPtr(icmpV6Cond, oneCondPtr, false);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, oneCondPtr, 1,
                            LayerAleAuthConnectV6, $"{BootGuardPrefix} permit ICMPv6 NDP",
                            weight: 12, FwpActionPermit, FwpmFilterFlagBoottime);

                        installed += AddFilter(engine, providerPtr, BootSublayerKey, IntPtr.Zero, 0,
                            LayerAleAuthConnectV4, $"{BootGuardPrefix} block outbound V4",
                            weight: 10, FwpActionBlock, FwpmFilterFlagBoottime);
                        installed += AddFilter(engine, providerPtr, BootSublayerKey, IntPtr.Zero, 0,
                            LayerAleAuthConnectV6, $"{BootGuardPrefix} block outbound V6",
                            weight: 10, FwpActionBlock, FwpmFilterFlagBoottime);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(oneCondPtr);
                        Marshal.FreeHGlobal(twoCondsPtr);
                        Marshal.FreeHGlobal(providerPtr);
                    }
                }

                Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
                committed = true;
                return installed;
            }
            finally
            {
                if (!committed) FwpmTransactionAbort0(engine);
            }
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int CountPersistentGuards()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var engine = OpenEngine();
        try
        {
            return EnumerateFilterIds(engine, PerAppGuardPrefix, FwpmFilterFlagPersistent).Count;
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int CountDnsLeakGuards()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var engine = OpenEngine();
        try
        {
            return EnumerateFilterIds(engine, DnsGuardPrefix, FwpmFilterFlagPersistent).Count;
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    public static int CountBootGuards()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var engine = OpenEngine();
        try
        {
            return EnumerateFilterIds(engine, BootGuardPrefix, FwpmFilterFlagBoottime).Count;
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    private static IntPtr OpenEngine()
    {
        Check(FwpmEngineOpen0(null, RpcCAuthnWinnt, IntPtr.Zero, IntPtr.Zero, out var engine),
            "FwpmEngineOpen0");
        return engine;
    }

    private static void EnsureProviderAndSublayer(IntPtr engine)
    {
        var provider = new FwpmProvider0
        {
            providerKey = ProviderKey,
            displayData = new FwpmDisplayData0 { name = "AppRoute laboratory provider" },
            flags = FwpmProviderFlagPersistent,
            serviceName = null
        };
        var provErr = FwpmProviderAdd0(engine, ref provider, IntPtr.Zero);
        if (provErr is not (0 or FwpErrAlreadyExists))
            ThrowWfpError("FwpmProviderAdd0", provErr);

        var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            Marshal.StructureToPtr(ProviderKey, providerPtr, false);
            var sublayer = new FwpmSublayer0
            {
                subLayerKey = SublayerKey,
                displayData = new FwpmDisplayData0 { name = "AppRoute laboratory sublayer" },
                flags = FwpmSublayerFlagPersistent,
                providerKey = providerPtr,
                weight = 0x7fff
            };
            var slErr = FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero);
            if (slErr is not (0 or FwpErrAlreadyExists))
                ThrowWfpError("FwpmSubLayerAdd0", slErr);
        }
        finally
        {
            Marshal.FreeHGlobal(providerPtr);
        }
    }

    private static void EnsureDnsSublayer(IntPtr engine)
    {
        var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            Marshal.StructureToPtr(ProviderKey, providerPtr, false);
            var sublayer = new FwpmSublayer0
            {
                subLayerKey = DnsSublayerKey,
                displayData = new FwpmDisplayData0 { name = "AppRoute DNS guard sublayer" },
                flags = FwpmSublayerFlagPersistent,
                providerKey = providerPtr,
                weight = 0x7ffe
            };
            var slErr = FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero);
            if (slErr is not (0 or FwpErrAlreadyExists))
                ThrowWfpError("FwpmSubLayerAdd0(DnsSublayerKey)", slErr);
        }
        finally
        {
            Marshal.FreeHGlobal(providerPtr);
        }
    }

    private static void EnsureBootSublayer(IntPtr engine)
    {
        var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            Marshal.StructureToPtr(ProviderKey, providerPtr, false);
            var sublayer = new FwpmSublayer0
            {
                subLayerKey = BootSublayerKey,
                displayData = new FwpmDisplayData0 { name = "AppRoute boot guard sublayer" },
                flags = FwpmSublayerFlagPersistent,
                providerKey = providerPtr,
                weight = 0x7ffd
            };
            var slErr = FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero);
            if (slErr is not (0 or FwpErrAlreadyExists))
                ThrowWfpError("FwpmSubLayerAdd0(BootSublayerKey)", slErr);
        }
        finally
        {
            Marshal.FreeHGlobal(providerPtr);
        }
    }

    private static int AddFilter(
        IntPtr engine,
        IntPtr providerPtr,
        Guid sublayerKey,
        IntPtr conditionPtr,
        uint numConditions,
        Guid layerKey,
        string name,
        byte weight,
        uint actionType,
        uint flags)
    {
        _ = AddFilterWithId(engine, providerPtr, sublayerKey, conditionPtr, numConditions,
            layerKey, name, weight, actionType, flags);
        return 1;
    }

    internal static ulong AddFilterWithId(
        IntPtr engine,
        IntPtr providerPtr,
        Guid sublayerKey,
        IntPtr conditionPtr,
        uint numConditions,
        Guid layerKey,
        string name,
        byte weight,
        uint actionType,
        uint flags)
    {
        var filter = new FwpmFilter0
        {
            filterKey = Guid.NewGuid(),
            displayData = new FwpmDisplayData0 { name = name },
            flags = flags,
            providerKey = providerPtr,
            layerKey = layerKey,
            subLayerKey = sublayerKey,
            weight = new FwpValue0 { type = FwpDataTypeUint8, value = weight },
            numFilterConditions = numConditions,
            filterCondition = conditionPtr,
            action = new FwpmAction0 { type = actionType }
        };
        Check(FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out var id), $"FwpmFilterAdd0({name})");
        return id;
    }

    internal static IntPtr OpenDynamicSession(string name)
    {
        var session = new FwpmSession0
        {
            sessionKey = Guid.NewGuid(),
            displayData = new FwpmDisplayData0 { name = name },
            flags = FwpmSessionFlagDynamic
        };
        var sessionPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FwpmSession0>());
        try
        {
            Marshal.StructureToPtr(session, sessionPtr, false);
            Check(FwpmEngineOpen0(null, RpcCAuthnWinnt, IntPtr.Zero, sessionPtr, out var engine),
                "FwpmEngineOpen0(Dynamic)");
            return engine;
        }
        finally
        {
            Marshal.DestroyStructure<FwpmSession0>(sessionPtr);
            Marshal.FreeHGlobal(sessionPtr);
        }
    }

    internal static void CloseEngine(IntPtr engine) => _ = FwpmEngineClose0(engine);

    internal static List<ulong> SyncDynamicTunnelPermitsCore(
        IntPtr engine,
        List<ulong> previousFilterIds,
        ulong tunnelLuid,
        IReadOnlyList<string> proxyExecutablePaths,
        IReadOnlyList<string>? udpAllowedExecutablePaths = null)
    {
        var normalized = proxyExecutablePaths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var udpSet = new HashSet<string>(
            (udpAllowedExecutablePaths ?? [])
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);

        Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0(Dynamic)");
        var committed = false;
        var newIds = new List<ulong>(normalized.Length * 4);
        try
        {
            EnsureProviderAndSublayer(engine);

            foreach (var oldId in previousFilterIds)
            {
                var err = FwpmFilterDeleteById0(engine, oldId);
                if (err is not (0 or FwpErrFilterNotFound))
                    ThrowWfpError("FwpmFilterDeleteById0(Dynamic)", err);
            }

            if (tunnelLuid != 0 && normalized.Length > 0)
            {
                var providerPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
                var luidPtr = Marshal.AllocHGlobal(sizeof(ulong));
                var condSize = Marshal.SizeOf<FwpmFilterCondition0>();
                var threeCondsPtr = Marshal.AllocHGlobal(condSize * 3);
                var twoCondsPtr = Marshal.AllocHGlobal(condSize * 2);
                try
                {
                    Marshal.StructureToPtr(ProviderKey, providerPtr, false);
                    Marshal.WriteInt64(luidPtr, unchecked((long)tunnelLuid));

                    var ifaceCond = new FwpmFilterCondition0
                    {
                        fieldKey = ConditionIpLocalInterface,
                        matchType = FwpMatchEqual,
                        conditionValue = new FwpConditionValue0
                        {
                            type = FwpDataTypeUint64,
                            value = luidPtr
                        }
                    };
                    var tcpCond = new FwpmFilterCondition0
                    {
                        fieldKey = ConditionIpProtocol,
                        matchType = FwpMatchEqual,
                        conditionValue = new FwpConditionValue0
                        {
                            type = FwpDataTypeUint8,
                            value = new IntPtr(6)
                        }
                    };
                    var udpCond = new FwpmFilterCondition0
                    {
                        fieldKey = ConditionIpProtocol,
                        matchType = FwpMatchEqual,
                        conditionValue = new FwpConditionValue0
                        {
                            type = FwpDataTypeUint8,
                            value = new IntPtr(17)
                        }
                    };
                    var loopbackCond = new FwpmFilterCondition0
                    {
                        fieldKey = ConditionFlags,
                        matchType = FwpMatchFlagsAllSet,
                        conditionValue = new FwpConditionValue0
                        {
                            type = FwpDataTypeUint32,
                            value = new IntPtr(FwpConditionFlagIsLoopback)
                        }
                    };
                    var dnsPortCond = new FwpmFilterCondition0
                    {
                        fieldKey = ConditionIpRemotePort,
                        matchType = FwpMatchEqual,
                        conditionValue = new FwpConditionValue0
                        {
                            type = FwpDataTypeUint16,
                            value = new IntPtr(53)
                        }
                    };

                    foreach (var exePath in normalized)
                    {
                        var appIdBlob = IntPtr.Zero;
                        try
                        {
                            Check(FwpmGetAppIdFromFileName0(exePath, out appIdBlob),
                                $"FwpmGetAppIdFromFileName0({exePath})");
                            var appCond = new FwpmFilterCondition0
                            {
                                fieldKey = ConditionAleAppId,
                                matchType = FwpMatchEqual,
                                conditionValue = new FwpConditionValue0
                                {
                                    type = FwpDataTypeByteBlob,
                                    value = appIdBlob
                                }
                            };

                            // Permit TCP over Wintun adapter (weight 10 > persistent block weight 5).
                            Marshal.StructureToPtr(appCond, threeCondsPtr, false);
                            Marshal.StructureToPtr(ifaceCond, IntPtr.Add(threeCondsPtr, condSize), false);
                            Marshal.StructureToPtr(tcpCond, IntPtr.Add(threeCondsPtr, condSize * 2), false);

                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV4, $"{TunnelPermitPrefix} TCP V4",
                                weight: 10, FwpActionPermit, flags: 0));
                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV6, $"{TunnelPermitPrefix} TCP V6",
                                weight: 10, FwpActionPermit, flags: 0));

                            // Permit loopback TCP (localhost IPC/OAuth/MCP) while service is active.
                            Marshal.StructureToPtr(appCond, threeCondsPtr, false);
                            Marshal.StructureToPtr(loopbackCond, IntPtr.Add(threeCondsPtr, condSize), false);
                            Marshal.StructureToPtr(tcpCond, IntPtr.Add(threeCondsPtr, condSize * 2), false);

                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV4, $"{TunnelPermitPrefix} loopback TCP V4",
                                weight: 10, FwpActionPermit, flags: 0));
                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV6, $"{TunnelPermitPrefix} loopback TCP V6",
                                weight: 10, FwpActionPermit, flags: 0));

                            // Permit loopback port 53 (local AppRoute DNS server) while service is active.
                            Marshal.StructureToPtr(appCond, threeCondsPtr, false);
                            Marshal.StructureToPtr(loopbackCond, IntPtr.Add(threeCondsPtr, condSize), false);
                            Marshal.StructureToPtr(dnsPortCond, IntPtr.Add(threeCondsPtr, condSize * 2), false);

                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV4, $"{TunnelPermitPrefix} loopback DNS V4",
                                weight: 10, FwpActionPermit, flags: 0));
                            newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                LayerAleAuthConnectV6, $"{TunnelPermitPrefix} loopback DNS V6",
                                weight: 10, FwpActionPermit, flags: 0));

                            // Only permit UDP over Wintun LUID when rule explicitly enables UDP ASSOCIATE.
                            if (udpSet.Contains(exePath))
                            {
                                Marshal.StructureToPtr(appCond, threeCondsPtr, false);
                                Marshal.StructureToPtr(ifaceCond, IntPtr.Add(threeCondsPtr, condSize), false);
                                Marshal.StructureToPtr(udpCond, IntPtr.Add(threeCondsPtr, condSize * 2), false);

                                newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                    LayerAleAuthConnectV4, $"{TunnelPermitPrefix} UDP V4",
                                    weight: 10, FwpActionPermit, flags: 0));
                                newIds.Add(AddFilterWithId(engine, providerPtr, SublayerKey, threeCondsPtr, 3,
                                    LayerAleAuthConnectV6, $"{TunnelPermitPrefix} UDP V6",
                                    weight: 10, FwpActionPermit, flags: 0));
                            }
                        }
                        finally
                        {
                            if (appIdBlob != IntPtr.Zero) FwpmFreeMemory0(ref appIdBlob);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(twoCondsPtr);
                    Marshal.FreeHGlobal(threeCondsPtr);
                    Marshal.FreeHGlobal(luidPtr);
                    Marshal.FreeHGlobal(providerPtr);
                }
            }

            Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0(Dynamic)");
            committed = true;
            return newIds;
        }
        finally
        {
            if (!committed) FwpmTransactionAbort0(engine);
        }
    }

    private static int DeletePersistentFilters(IntPtr engine, string? namePrefix, uint flagMask)
    {
        var ids = EnumerateFilterIds(engine, namePrefix, flagMask);
        foreach (var id in ids)
        {
            var err = FwpmFilterDeleteById0(engine, id);
            if (err is not (0 or FwpErrFilterNotFound))
                ThrowWfpError("FwpmFilterDeleteById0", err);
        }
        return ids.Count;
    }

    private static List<ulong> EnumerateFilterIds(IntPtr engine, string? namePrefix, uint flagMask)
    {
        var result = new List<ulong>();
        Check(FwpmFilterCreateEnumHandle0(engine, IntPtr.Zero, out var enumHandle),
            "FwpmFilterCreateEnumHandle0");
        try
        {
            while (true)
            {
                Check(FwpmFilterEnum0(engine, enumHandle, 128, out var entriesPtr, out var count),
                    "FwpmFilterEnum0");
                if (entriesPtr == IntPtr.Zero || count == 0)
                {
                    if (entriesPtr != IntPtr.Zero) FwpmFreeMemory0(ref entriesPtr);
                    break;
                }
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var itemPtr = Marshal.ReadIntPtr(entriesPtr, i * IntPtr.Size);
                        if (itemPtr == IntPtr.Zero) continue;
                        var filter = Marshal.PtrToStructure<FwpmFilter0>(itemPtr);
                        if ((filter.flags & flagMask) != 0 &&
                            filter.providerKey != IntPtr.Zero &&
                            Marshal.PtrToStructure<Guid>(filter.providerKey) == ProviderKey &&
                            (namePrefix is null ||
                             (filter.displayData.name?.StartsWith(namePrefix, StringComparison.Ordinal) ?? false)))
                        {
                            result.Add(filter.filterId);
                        }
                    }
                }
                finally
                {
                    FwpmFreeMemory0(ref entriesPtr);
                }
            }
        }
        finally
        {
            FwpmFilterDestroyEnumHandle0(engine, enumHandle);
        }
        return result;
    }

    private static void Check(uint status, string operation)
    {
        if (status != 0) ThrowWfpError(operation, status);
    }

    private static void ThrowWfpError(string operation, uint status)
    {
        throw new Win32Exception(unchecked((int)status), $"{operation} failed with WFP error 0x{status:X8}.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FwpmSession0
    {
        public Guid sessionKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public uint txnWaitTimeoutInMSec;
        public uint processId;
        public IntPtr sid;
        public string? username;
        [MarshalAs(UnmanagedType.Bool)]
        public bool kernelMode;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FwpmDisplayData0
    {
        public string? name;
        public string? description;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpByteBlob
    {
        public uint size;
        public IntPtr data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FwpmProvider0
    {
        public Guid providerKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public FwpByteBlob providerData;
        public string? serviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FwpmSublayer0
    {
        public Guid subLayerKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FwpByteBlob providerData;
        public ushort weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpValue0
    {
        public uint type;
        public ulong value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpConditionValue0
    {
        public uint type;
        public IntPtr value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpmFilterCondition0
    {
        public Guid fieldKey;
        public uint matchType;
        public FwpConditionValue0 conditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpmAction0
    {
        public uint type;
        public Guid filterTypeOrCalloutKey;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct FwpmFilterContextUnion
    {
        [FieldOffset(0)]
        public ulong rawContext;
        [FieldOffset(0)]
        public Guid providerContextKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FwpmFilter0
    {
        public Guid filterKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FwpByteBlob providerData;
        public Guid layerKey;
        public Guid subLayerKey;
        public FwpValue0 weight;
        public uint numFilterConditions;
        public IntPtr filterCondition;
        public FwpmAction0 action;
        public FwpmFilterContextUnion context;
        public IntPtr reserved;
        public ulong filterId;
        public FwpValue0 effectiveWeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FwpmFilterEnumTemplate0
    {
        public IntPtr providerKey;
        public Guid layerKey;
        public uint enumType;
        public uint flags;
        public IntPtr providerContextTemplate;
        public uint numFilterConditions;
        public IntPtr filterCondition;
        public uint actionMask;
        public IntPtr calloutKey;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(
        string? serverName,
        uint authnService,
        IntPtr authIdentity,
        IntPtr session,
        out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmProviderAdd0(
        IntPtr engineHandle,
        ref FwpmProvider0 provider,
        IntPtr sd);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmProviderDeleteByKey0(IntPtr engineHandle, ref Guid key);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(
        IntPtr engineHandle,
        ref FwpmSublayer0 subLayer,
        IntPtr sd);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerDeleteByKey0(IntPtr engineHandle, ref Guid key);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(
        IntPtr engineHandle,
        ref FwpmFilter0 filter,
        IntPtr sd,
        out ulong id);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteById0(IntPtr engineHandle, ulong id);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterCreateEnumHandle0(
        IntPtr engineHandle,
        IntPtr enumTemplate,
        out IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDestroyEnumHandle0(IntPtr engineHandle, IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterEnum0(
        IntPtr engineHandle,
        IntPtr enumHandle,
        uint numEntriesRequested,
        out IntPtr entries,
        out uint numEntriesReturned);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr p);
}

public sealed class WfpDynamicTunnelGuard : IDisposable
{
    private readonly object gate = new();
    private IntPtr engine;
    private List<ulong> activeFilterIds = [];
    private bool disposed;

    public WfpDynamicTunnelGuard()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        engine = WfpGuardManager.OpenDynamicSession("AppRoute Wintun Dynamic Guard Session");
    }

    public int ActiveFilterCount
    {
        get
        {
            lock (gate) return activeFilterIds.Count;
        }
    }

    public int SyncTunnelPermits(
        ulong tunnelLuid,
        IReadOnlyList<string> proxyExecutablePaths,
        IReadOnlyList<string>? udpAllowedExecutablePaths = null)
    {
        ArgumentNullException.ThrowIfNull(proxyExecutablePaths);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeFilterIds = WfpGuardManager.SyncDynamicTunnelPermitsCore(
                engine, activeFilterIds, tunnelLuid, proxyExecutablePaths, udpAllowedExecutablePaths);
            return activeFilterIds.Count;
        }
    }

    public void ClearPermits()
    {
        lock (gate)
        {
            if (disposed || engine == IntPtr.Zero) return;
            activeFilterIds = WfpGuardManager.SyncDynamicTunnelPermitsCore(
                engine, activeFilterIds, 0, []);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (engine != IntPtr.Zero)
            {
                WfpGuardManager.CloseEngine(engine);
                engine = IntPtr.Zero;
                activeFilterIds.Clear();
            }
        }
    }
}
