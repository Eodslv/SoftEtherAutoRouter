using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SoftEtherAutoRouter;

/// <summary>
/// Applies an inclusive (selected applications only) split tunnel through the
/// Windscribe WFP callout driver. WFP policy objects live in a dynamic session,
/// so Windows removes them automatically if this process terminates abnormally.
/// </summary>
public sealed class WfpAppSplit : IDisposable
{
    const string DriverService = "SoftEtherAutoRouterSplitTunnel";
    const string ConflictingService = "WindscribeSplitTunnel";
    const string DriverResource = "SoftEtherAutoRouter.WindscribeSplitTunnel.sys";
    const string DriverSha256 = "8D76267F9C632801B64CCAB24584E2AB60CB9D358C281A81CC80813B49426B3D";

    static readonly Guid BindCallout = new("5DF29179-344E-4F9C-A45D-C30F959B012D");
    static readonly Guid TcpCallout = new("B53C4ADE-7A35-4A63-B690-D96BD4262303");
    static readonly Guid ProviderContextIp = new("9DCD5EC9-56A2-42D3-A18A-52A799A1D462");
    static readonly Guid SubLayer = new("B32BE898-4077-45E2-BC77-1FA46E994A4B");
    static readonly Guid LayerBindRedirectV4 = new("66978CAD-C704-42AC-86AC-7C1A231BD253");
    static readonly Guid LayerConnectRedirectV4 = new("C6E63C8C-B784-4562-AA7D-0A67CFCaf9A3");
    static readonly Guid LayerAuthConnectV6 = new("4A72393B-319F-44BC-84C3-BA54DCB3B6B4");
    static readonly Guid ConditionAppId = new("D78E1E87-8644-4EA5-9437-D809ECEFC971");
    static readonly Guid ConditionIpProtocol = new("3971EF2B-623E-4F9A-8CB1-6E79B806B9A7");

    IntPtr _engine;
    bool _driverStarted;

    public bool Active => _engine != IntPtr.Zero;

    public async Task EnableAsync(IEnumerable<string> applications, string adapterHint, bool protectIpv6, Action<string> log)
    {
        await DisableAsync(log);
        var apps = applications.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (apps.Count == 0) return;
        var missing = apps.Where(x => !File.Exists(x)).ToList();
        if (missing.Count > 0) throw new FileNotFoundException("앱 split tunnel 대상 EXE를 찾을 수 없습니다: " + string.Join(", ", missing));
        ValidateNativeLayouts();

        var binding = FindBinding(adapterHint);
        if (await IsServiceRunningAsync(ConflictingService))
            throw new InvalidOperationException("Windscribe Split Tunnel 드라이버가 이미 사용 중입니다. Windscribe를 종료한 뒤 다시 시도하세요.");

        await EnsureDriverStartedAsync(log);
        try
        {
            using var sessionName = new NativeString("SoftEther Auto Router dynamic split tunnel");
            var session = new FWPM_SESSION0
            {
                displayData = new() { name = sessionName.Pointer },
                flags = 1, // FWPM_SESSION_FLAG_DYNAMIC
                txnWaitTimeoutInMSec = 5000
            };
            Check(FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out _engine), "FwpmEngineOpen0");
            Check(FwpmTransactionBegin0(_engine, 0), "FwpmTransactionBegin0");
            var committed = false;
            try
            {
                AddProviderContext(binding.PhysicalV4, binding.VpnV4);
                AddCallout(BindCallout, LayerBindRedirectV4, "SoftEther Auto Router non-TCP redirect");
                AddCallout(TcpCallout, LayerConnectRedirectV4, "SoftEther Auto Router TCP redirect");
                AddSubLayer();
                foreach (var app in apps)
                {
                    AddRedirectFilter(app, tcp: true);
                    AddRedirectFilter(app, tcp: false);
                    if (protectIpv6) AddIpv6BlockFilter(app);
                }
                Check(FwpmTransactionCommit0(_engine), "FwpmTransactionCommit0");
                committed = true;
            }
            finally
            {
                if (!committed) FwpmTransactionAbort0(_engine);
            }
            log($"앱 Split Tunnel: {apps.Count}개 EXE를 VPN 어댑터 {binding.VpnV4}에 연결했습니다.");
            if (protectIpv6) log("IPv6 Leak Protection: 선택 앱의 직접 IPv6 연결을 차단했습니다.");
        }
        catch
        {
            await DisableAsync(log);
            throw;
        }
    }

    public async Task RecoverAsync(Action<string> log)
    {
        if (await IsServiceRunningAsync(DriverService))
        {
            await RunScAsync(new[] { "stop", DriverService }, ignoreFailure: true);
            log("이전 실행에서 남은 앱 Split Tunnel 드라이버를 정리했습니다.");
        }
    }

    public async Task DisableAsync(Action<string>? log = null)
    {
        if (_engine != IntPtr.Zero)
        {
            FwpmEngineClose0(_engine);
            _engine = IntPtr.Zero;
            log?.Invoke("앱 Split Tunnel: WFP 정책 원복");
        }
        if (_driverStarted)
        {
            try { await RunScAsync(new[] { "stop", DriverService }, ignoreFailure: true); } catch { }
            _driverStarted = false;
        }
    }

    public void Dispose()
    {
        if (_engine != IntPtr.Zero)
        {
            FwpmEngineClose0(_engine);
            _engine = IntPtr.Zero;
        }
    }

    static BindingInfo FindBinding(string adapterHint)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();
        var vpn = all.FirstOrDefault(x => x.OperationalStatus == OperationalStatus.Up &&
            (x.Name.Contains(adapterHint, StringComparison.OrdinalIgnoreCase) || x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidOperationException("앱 Split Tunnel: SoftEther VPN 어댑터를 찾지 못했습니다.");
        var vpnIp = GetUsableV4(vpn) ?? throw new InvalidOperationException("앱 Split Tunnel: SoftEther 어댑터 IPv4 주소가 아직 없습니다.");
        var physical = all.Where(x => x.Id != vpn.Id && x.OperationalStatus == OperationalStatus.Up &&
            !x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase) && GetUsableV4(x) is not null)
            .OrderByDescending(x => x.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .ThenByDescending(x => x.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("앱 Split Tunnel: 물리 인터넷 어댑터를 찾지 못했습니다.");
        return new(GetUsableV4(physical)!, vpnIp);
    }

    static IPAddress? GetUsableV4(NetworkInterface ni) => ni.GetIPProperties().UnicastAddresses
        .Select(x => x.Address)
        .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x) && !x.ToString().StartsWith("169.254.", StringComparison.Ordinal));

    async Task EnsureDriverStartedAsync(Action<string> log)
    {
        var driverPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers", "SoftEtherAutoRouterSplitTunnel.sys");
        var bytes = ReadDriverResource();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!hash.Equals(DriverSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("내장 WFP 드라이버 무결성 검사에 실패했습니다.");
        if (!File.Exists(driverPath) || !Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(driverPath))).Equals(DriverSha256, StringComparison.OrdinalIgnoreCase))
            await File.WriteAllBytesAsync(driverPath, bytes);

        var query = await RunScAsync(new[] { "query", DriverService }, ignoreFailure: true);
        if (query.ExitCode != 0)
        {
            var create = await RunScAsync(new[] { "create", DriverService, "type=", "kernel", "start=", "demand", "binPath=", @"\SystemRoot\System32\drivers\SoftEtherAutoRouterSplitTunnel.sys", "DisplayName=", "SoftEther Auto Router Split Tunnel Driver" }, false);
            if (create.ExitCode != 0) throw new InvalidOperationException("WFP 드라이버 서비스 생성 실패: " + create.Output.Trim());
        }
        var start = await RunScAsync(new[] { "start", DriverService }, ignoreFailure: true);
        if (start.ExitCode != 0 && !start.Output.Contains("1056", StringComparison.Ordinal))
            throw new InvalidOperationException("WFP 드라이버 시작 실패: " + start.Output.Trim());
        _driverStarted = true;
        await Task.Delay(250);
        if (!await IsServiceRunningAsync(DriverService)) throw new InvalidOperationException("WFP 드라이버가 실행 상태로 전환되지 않았습니다.");
        log("앱 Split Tunnel: Microsoft 서명 WFP 드라이버 시작");
    }

    static byte[] ReadDriverResource()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(DriverResource)
            ?? throw new InvalidOperationException("내장 WFP 드라이버 리소스를 찾지 못했습니다.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    static async Task<bool> IsServiceRunningAsync(string name)
    {
        var r = await RunScAsync(new[] { "query", name }, ignoreFailure: true);
        return r.ExitCode == 0 && r.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<(int ExitCode, string Output)> RunScAsync(IEnumerable<string> args, bool ignoreFailure)
    {
        var psi = new ProcessStartInfo("sc.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("sc.exe를 실행하지 못했습니다.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("WFP 드라이버 서비스 명령이 10초 안에 끝나지 않았습니다.");
        }
        var output = (await stdout.ConfigureAwait(false)) + Environment.NewLine + (await stderr.ConfigureAwait(false));
        if (!ignoreFailure && p.ExitCode != 0) throw new InvalidOperationException(output.Trim());
        return (p.ExitCode, output);
    }

    void AddProviderContext(IPAddress physical, IPAddress vpn)
    {
        var lan = new (string Address, int Prefix)[]
        {
            ("10.0.0.0",9), ("10.128.0.0",10), ("10.192.0.0",11), ("10.224.0.0",12),
            ("10.240.0.0",13), ("10.248.0.0",14), ("10.252.0.0",15), ("10.254.0.0",16),
            ("127.0.0.0",8), ("169.254.0.0",16), ("172.16.0.0",12), ("192.168.0.0",16), ("224.0.0.0",4)
        };
        var data = new byte[11 + lan.Length * 8];
        Buffer.BlockCopy(physical.GetAddressBytes(), 0, data, 0, 4);
        Buffer.BlockCopy(vpn.GetAddressBytes(), 0, data, 4, 4);
        data[8] = 0; // inclusive: filtered apps use vpnIp
        BitConverter.GetBytes((ushort)(lan.Length * 2)).CopyTo(data, 9);
        var offset = 11;
        foreach (var (address, prefix) in lan)
        {
            var hostAddress = ToHostOrder(IPAddress.Parse(address));
            var mask = prefix == 0 ? 0U : uint.MaxValue << (32 - prefix);
            BitConverter.GetBytes(hostAddress).CopyTo(data, offset); offset += 4;
            BitConverter.GetBytes(mask).CopyTo(data, offset); offset += 4;
        }

        using var nativeData = new NativeBuffer(data);
        var blob = new FWP_BYTE_BLOB { size = (uint)data.Length, data = nativeData.Pointer };
        using var nativeBlob = new NativeStruct<FWP_BYTE_BLOB>(blob);
        using var name = new NativeString("SoftEther Auto Router IPv4 provider context");
        var context = new FWPM_PROVIDER_CONTEXT1
        {
            providerContextKey = ProviderContextIp,
            displayData = new() { name = name.Pointer },
            type = 8, // FWPM_GENERAL_CONTEXT
            dataBuffer = nativeBlob.Pointer
        };
        Check(FwpmProviderContextAdd1(_engine, ref context, IntPtr.Zero, out _), "FwpmProviderContextAdd1");
    }

    static uint ToHostOrder(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return BitConverter.ToUInt32(bytes);
    }

    static void ValidateNativeLayouts()
    {
        var filterContextOffset = Marshal.OffsetOf<FWPM_FILTER0>(nameof(FWPM_FILTER0.context)).ToInt32();
        if (IntPtr.Size != 8 || filterContextOffset != 152 || Marshal.SizeOf<FWPM_FILTER0>() != 200 ||
            Marshal.SizeOf<FWPM_PROVIDER_CONTEXT1>() != 88 || Marshal.SizeOf<FWPM_FILTER_CONDITION0>() != 40)
            throw new InvalidOperationException(
                $"WFP native structure layout mismatch: filter={Marshal.SizeOf<FWPM_FILTER0>()}, contextOffset={filterContextOffset}");
    }

    void AddCallout(Guid key, Guid layer, string label)
    {
        using var name = new NativeString(label);
        var callout = new FWPM_CALLOUT0 { calloutKey = key, displayData = new() { name = name.Pointer }, flags = 0x00020000, applicableLayer = layer };
        Check(FwpmCalloutAdd0(_engine, ref callout, IntPtr.Zero, out _), "FwpmCalloutAdd0");
    }

    void AddSubLayer()
    {
        using var name = new NativeString("SoftEther Auto Router app split sublayer");
        var sub = new FWPM_SUBLAYER0 { subLayerKey = SubLayer, displayData = new() { name = name.Pointer }, weight = 0x200 };
        Check(FwpmSubLayerAdd0(_engine, ref sub, IntPtr.Zero), "FwpmSubLayerAdd0");
    }

    void AddRedirectFilter(string app, bool tcp)
    {
        Check(FwpmGetAppIdFromFileName0(app, out var appBlob), "FwpmGetAppIdFromFileName0");
        try
        {
            var conditions = new[]
            {
                new FWPM_FILTER_CONDITION0 { fieldKey = ConditionAppId, matchType = 0, conditionValue = new() { type = 12, pointer = appBlob } },
                new FWPM_FILTER_CONDITION0 { fieldKey = ConditionIpProtocol, matchType = tcp ? 0U : 10U, conditionValue = new() { type = 1, uint8 = 6 } }
            };
            using var nativeConditions = new NativeArray<FWPM_FILTER_CONDITION0>(conditions);
            using var name = new NativeString($"SoftEther Auto Router {(tcp ? "TCP" : "non-TCP")} {Path.GetFileName(app)}");
            var filter = new FWPM_FILTER0
            {
                displayData = new() { name = name.Pointer }, flags = 4, layerKey = tcp ? LayerConnectRedirectV4 : LayerBindRedirectV4,
                subLayerKey = SubLayer, weight = new() { type = 1, uint8 = 0 }, numFilterConditions = 2,
                filterCondition = nativeConditions.Pointer, action = new() { type = 0x00004005, calloutKey = tcp ? TcpCallout : BindCallout },
                context = new() { providerContextKey = ProviderContextIp }
            };
            Check(FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out _), "FwpmFilterAdd0 redirect");
        }
        finally { FwpmFreeMemory0(ref appBlob); }
    }

    void AddIpv6BlockFilter(string app)
    {
        Check(FwpmGetAppIdFromFileName0(app, out var appBlob), "FwpmGetAppIdFromFileName0(v6)");
        try
        {
            var conditions = new[] { new FWPM_FILTER_CONDITION0 { fieldKey = ConditionAppId, matchType = 0, conditionValue = new() { type = 12, pointer = appBlob } } };
            using var nativeConditions = new NativeArray<FWPM_FILTER_CONDITION0>(conditions);
            using var name = new NativeString("SoftEther Auto Router IPv6 leak block " + Path.GetFileName(app));
            var filter = new FWPM_FILTER0
            {
                displayData = new() { name = name.Pointer }, layerKey = LayerAuthConnectV6, subLayerKey = SubLayer,
                weight = new() { type = 1, uint8 = 15 }, numFilterConditions = 1, filterCondition = nativeConditions.Pointer,
                action = new() { type = 0x00001001 }
            };
            Check(FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out _), "FwpmFilterAdd0 IPv6 block");
        }
        finally { FwpmFreeMemory0(ref appBlob); }
    }

    static void Check(uint error, string operation)
    {
        if (error != 0) throw new Win32Exception(unchecked((int)error), $"{operation} 실패 (0x{error:X8})");
    }

    readonly record struct BindingInfo(IPAddress PhysicalV4, IPAddress VpnV4);

    sealed class NativeString : IDisposable
    {
        public IntPtr Pointer { get; }
        public NativeString(string value) => Pointer = Marshal.StringToHGlobalUni(value);
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }
    sealed class NativeBuffer : IDisposable
    {
        public IntPtr Pointer { get; }
        public NativeBuffer(byte[] value) { Pointer = Marshal.AllocHGlobal(value.Length); Marshal.Copy(value, 0, Pointer, value.Length); }
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }
    sealed class NativeStruct<T> : IDisposable where T : struct
    {
        public IntPtr Pointer { get; }
        public NativeStruct(T value) { Pointer = Marshal.AllocHGlobal(Marshal.SizeOf<T>()); Marshal.StructureToPtr(value, Pointer, false); }
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }
    sealed class NativeArray<T> : IDisposable where T : struct
    {
        public IntPtr Pointer { get; }
        public NativeArray(T[] values)
        {
            var size = Marshal.SizeOf<T>(); Pointer = Marshal.AllocHGlobal(size * values.Length);
            for (var i = 0; i < values.Length; i++) Marshal.StructureToPtr(values[i], Pointer + i * size, false);
        }
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }

    [StructLayout(LayoutKind.Sequential)] struct FWPM_DISPLAY_DATA0 { public IntPtr name; public IntPtr description; }
    [StructLayout(LayoutKind.Sequential)] struct FWP_BYTE_BLOB { public uint size; public IntPtr data; }
    [StructLayout(LayoutKind.Explicit)] struct FWP_VALUE0 { [FieldOffset(0)] public uint type; [FieldOffset(8)] public byte uint8; [FieldOffset(8)] public IntPtr pointer; }
    [StructLayout(LayoutKind.Explicit)] struct FWP_CONDITION_VALUE0 { [FieldOffset(0)] public uint type; [FieldOffset(8)] public byte uint8; [FieldOffset(8)] public IntPtr pointer; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_ACTION0 { public uint type; public Guid calloutKey; }
    // Native FWPM_FILTER0 uses a 16-byte union containing either UINT64 rawContext
    // or GUID providerContextKey. The UINT64 member gives the union 8-byte alignment
    // on x64. A bare Guid field is only 4-byte aligned by .NET and shifts the key four
    // bytes early, which makes BFE report FWP_E_PROVIDER_CONTEXT_NOT_FOUND.
    [StructLayout(LayoutKind.Explicit, Size = 16)] struct FWPM_FILTER_CONTEXT0
    {
        [FieldOffset(0)] public ulong rawContext;
        [FieldOffset(0)] public Guid providerContextKey;
    }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_FILTER_CONDITION0 { public Guid fieldKey; public uint matchType; public FWP_CONDITION_VALUE0 conditionValue; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_SESSION0 { public Guid sessionKey; public FWPM_DISPLAY_DATA0 displayData; public uint flags; public uint txnWaitTimeoutInMSec; public uint processId; public IntPtr sid; public IntPtr username; [MarshalAs(UnmanagedType.Bool)] public bool kernelMode; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_PROVIDER_CONTEXT1 { public Guid providerContextKey; public FWPM_DISPLAY_DATA0 displayData; public uint flags; public IntPtr providerKey; public FWP_BYTE_BLOB providerData; public uint type; public IntPtr dataBuffer; public ulong providerContextId; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_CALLOUT0 { public Guid calloutKey; public FWPM_DISPLAY_DATA0 displayData; public uint flags; public IntPtr providerKey; public FWP_BYTE_BLOB providerData; public Guid applicableLayer; public uint calloutId; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_SUBLAYER0 { public Guid subLayerKey; public FWPM_DISPLAY_DATA0 displayData; public uint flags; public IntPtr providerKey; public FWP_BYTE_BLOB providerData; public ushort weight; }
    [StructLayout(LayoutKind.Sequential)] struct FWPM_FILTER0
    {
        public Guid filterKey; public FWPM_DISPLAY_DATA0 displayData; public uint flags; public IntPtr providerKey; public FWP_BYTE_BLOB providerData;
        public Guid layerKey; public Guid subLayerKey; public FWP_VALUE0 weight; public uint numFilterConditions; public IntPtr filterCondition;
        public FWPM_ACTION0 action; public FWPM_FILTER_CONTEXT0 context; public IntPtr reserved; public ulong filterId; public FWP_VALUE0 effectiveWeight;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)] static extern uint FwpmEngineOpen0(string? serverName, uint authnService, IntPtr authIdentity, ref FWPM_SESSION0 session, out IntPtr engineHandle);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmEngineClose0(IntPtr engineHandle);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionCommit0(IntPtr engineHandle);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionAbort0(IntPtr engineHandle);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmProviderContextAdd1(IntPtr engineHandle, ref FWPM_PROVIDER_CONTEXT1 providerContext, IntPtr sd, out ulong id);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmCalloutAdd0(IntPtr engineHandle, ref FWPM_CALLOUT0 callout, IntPtr sd, out uint id);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmSubLayerAdd0(IntPtr engineHandle, ref FWPM_SUBLAYER0 subLayer, IntPtr sd);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterAdd0(IntPtr engineHandle, ref FWPM_FILTER0 filter, IntPtr sd, out ulong id);
    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)] static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);
    [DllImport("fwpuclnt.dll")] static extern void FwpmFreeMemory0(ref IntPtr p);
}
