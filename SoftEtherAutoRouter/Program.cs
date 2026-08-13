using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace SoftEtherAutoRouter;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(Environment.GetCommandLineArgs().Skip(1).Any(x => x.Equals("--tray", StringComparison.OrdinalIgnoreCase))));
    }
}

public sealed class AppConfig
{
    public string Country { get; set; } = "Japan";
    public int MaxPingMs { get; set; } = 120;
    public int MinSpeedMbps { get; set; } = 20;
    public bool RequireEncryptedDns { get; set; } = true;
    public bool ProtectIpv6 { get; set; } = true;
    public bool ProtectWebRtc { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool AutoConnectOnLaunch { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public List<string> Domains { get; set; } = new();
    public List<string> Applications { get; set; } = new();
    public Dictionary<string, ServerState> ServerStates { get; set; } = new();
}

public sealed class ServerState
{
    public bool Favorite { get; set; }
    public bool Blacklisted { get; set; }
    public int Failures { get; set; }
    public string LastFailureReason { get; set; } = "";
    public DateTime LastSeenUtc { get; set; }
}

public sealed record VpnGateServer(string HostName, string Ip, int Port, string Country, int PingMs, int SpeedMbps, int Score, int Sessions)
{
    public override string ToString() => $"{Country,-18} {Ip}:{Port,-5} ping {PingMs,4} ms  speed {SpeedMbps,5} Mbps  score {Score}";
}

public sealed class MainForm : Form
{
    readonly TextBox _country = new() { Text = "Japan", Width = 130 };
    readonly NumericUpDown _maxPing = new() { Minimum = 1, Maximum = 5000, Value = 120, Width = 80 };
    readonly NumericUpDown _minSpeed = new() { Minimum = 0, Maximum = 100000, Value = 20, Width = 80 };
    readonly TextBox _domain = new() { Width = 250, PlaceholderText = "example.com 또는 *.example.com" };
    readonly TextBox _app = new() { Width = 350, PlaceholderText = @"C:\Path\app.exe" };
    readonly ListBox _domains = new() { Height = 80, Width = 430 };
    readonly ListBox _apps = new() { Height = 80, Width = 430 };
    readonly ListBox _servers = new() { Dock = DockStyle.Fill, Font = new Font("Consolas", 9) };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    readonly Label _status = new() { Text = "준비됨", AutoSize = true, ForeColor = Color.DarkSlateGray };
    readonly Button _connect = new() { Text = "자동 연결", Width = 110 };
    readonly Button _disconnect = new() { Text = "연결 해제", Width = 110 };
    readonly CheckBox _startWithWindows = new() { Text = "Windows 로그인 시 자동 실행", AutoSize = true };
    readonly CheckBox _autoConnectOnLaunch = new() { Text = "프로그램 실행 시 자동 연결", AutoSize = true };
    readonly CheckBox _startMinimized = new() { Text = "프로그램 실행 시 트레이로 최소화", AutoSize = true };
    readonly NotifyIcon _tray = new() { Icon = SystemIcons.Application, Text = "SoftEther Auto Router", Visible = true };
    readonly AppConfig _config;
    readonly string _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoftEtherAutoRouter");
    readonly string _configPath;
    readonly string _logPath;
    readonly VpnGateClient _gate = new();
    readonly SoftEtherClient _softEther = new();
    readonly RouteManager _routes;
    readonly WfpAppSplit _appSplit = new();
    readonly SemaphoreSlim _operationLock = new(1, 1);
    CancellationTokenSource? _connectCancellation;
    CancellationTokenSource? _healthCancellation;
    Task? _healthTask;
    VpnGateServer? _currentServer;
    List<VpnGateServer> _serverCache = new();
    bool _closing;
    volatile bool _cancelRequested;
    readonly bool _startHidden;

    public MainForm(bool startHidden = false)
    {
        _startHidden = startHidden;
        Text = "SoftEther Auto Router · MVP";
        Width = 1000; Height = 760; MinimumSize = new Size(850, 620);
        StartPosition = FormStartPosition.CenterScreen;
        _configPath = Path.Combine(_dataDir, "config.json");
        _logPath = Path.Combine(_dataDir, "app.log");
        _config = LoadConfig(_configPath);
        _routes = new RouteManager(Path.Combine(_dataDir, "active-routes.json"));
        _country.Text = _config.Country;
        _maxPing.Value = Math.Clamp(_config.MaxPingMs, (int)_maxPing.Minimum, (int)_maxPing.Maximum);
        _minSpeed.Value = Math.Clamp(_config.MinSpeedMbps, (int)_minSpeed.Minimum, (int)_minSpeed.Maximum);
        _startWithWindows.Checked = _config.StartWithWindows;
        _autoConnectOnLaunch.Checked = _config.AutoConnectOnLaunch;
        _startMinimized.Checked = _config.StartMinimized;
        _domains.Items.AddRange(_config.Domains.ToArray()); _apps.Items.AddRange(_config.Applications.ToArray());
        BuildUi();
        Shown += async (_, _) => await InitializeAsync();
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Items.Add("창 열기", null, (_, _) => ShowFromTray());
        _tray.ContextMenuStrip.Items.Add("연결 해제", null, async (_, _) => await DisconnectAsync());
        _tray.ContextMenuStrip.Items.Add("종료", null, (_, _) => Close());
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) HideToTray(); };
        FormClosing += async (_, e) => { if (!_closing) { e.Cancel = true; _closing = true; await DisconnectAsync(); _tray.Visible = false; Application.Exit(); } };
    }

    async Task InitializeAsync()
    {
        await _operationLock.WaitAsync();
        try
        {
            SetStatus("이전 네트워크 상태 복구 중...");
            ApplyStartupRegistration();
            if (_startHidden || _config.StartMinimized) HideToTray();
            await _appSplit.RecoverAsync(Log);
            await _softEther.DisconnectAsync(Log);
            await _routes.RecoverAsync(Log);
        }
        catch (Exception ex)
        {
            Log("시작 복구 오류: " + ex.Message);
            SetStatus("시작 복구 실패");
        }
        finally { _operationLock.Release(); }
        await Task.Delay(1500);
        if (!_closing && _config.AutoConnectOnLaunch) await ConnectAsync();
        else if (!_closing) SetStatus("준비됨 · 자동 연결 꺼짐");
    }

    void ApplyStartupRegistration()
    {
        try
        {
            var taskName = "SoftEtherAutoRouter";
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (_config.StartWithWindows)
            {
                var startupCommand = $"\"{Application.ExecutablePath}\"" + (_config.StartMinimized ? " --tray" : "");
                psi.ArgumentList.Add("/Create");
                psi.ArgumentList.Add("/TN"); psi.ArgumentList.Add(taskName);
                psi.ArgumentList.Add("/TR"); psi.ArgumentList.Add(startupCommand);
                psi.ArgumentList.Add("/SC"); psi.ArgumentList.Add("ONLOGON");
                psi.ArgumentList.Add("/RL"); psi.ArgumentList.Add("HIGHEST");
                psi.ArgumentList.Add("/F");
            }
            else
            {
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/TN"); psi.ArgumentList.Add(taskName);
                psi.ArgumentList.Add("/F");
            }
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
            if (p is null || p.ExitCode != 0)
                Log(_config.StartWithWindows ? "자동 시작 등록 실패: 작업 스케줄러 권한을 확인하세요." : "자동 시작 해제 실패: 작업 스케줄러를 확인하세요.");
            else
                Log(_config.StartWithWindows ? "Windows 자동 실행: 켜짐" : "Windows 자동 실행: 꺼짐");
        }
        catch (Exception ex) { Log("자동 시작 등록 경고: " + ex.Message); }
    }

    void HideToTray()
    {
        WindowState = FormWindowState.Normal;
        ShowInTaskbar = false;
        Hide();
    }

    void BuildUi()
    {
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8), WrapContents = false };
        top.Controls.Add(new Label { Text = "국가", AutoSize = true, Padding = new Padding(0, 7, 4, 0) }); top.Controls.Add(_country);
        top.Controls.Add(new Label { Text = "최대 Ping", AutoSize = true, Padding = new Padding(12, 7, 4, 0) }); top.Controls.Add(_maxPing);
        top.Controls.Add(new Label { Text = "최소 속도", AutoSize = true, Padding = new Padding(12, 7, 4, 0) }); top.Controls.Add(_minSpeed);
        var refresh = new Button { Text = "서버 새로고침", Width = 110 }; refresh.Click += async (_, _) => await RefreshServersAsync(); top.Controls.Add(refresh);
        _connect.Click += async (_, _) => await ConnectAsync(); _disconnect.Click += async (_, _) => await DisconnectAsync(); top.Controls.Add(_connect); top.Controls.Add(_disconnect); top.Controls.Add(_status);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var split = new TabPage("Split Tunnel");
        split.Controls.Add(BuildSplitPanel());
        var servers = new TabPage("VPN Gate 서버");
        var serverMenu = new ContextMenuStrip();
        serverMenu.Items.Add("즐겨찾기 전환", null, (_, _) => ToggleSelectedServerFavorite());
        serverMenu.Items.Add("블랙리스트 전환", null, (_, _) => ToggleSelectedServerBlacklist());
        serverMenu.Items.Add("실패 기록 보기", null, (_, _) => ShowSelectedServerFailures());
        serverMenu.Items.Add("실패 기록 초기화", null, (_, _) => ClearSelectedServerFailures());
        _servers.ContextMenuStrip = serverMenu;
        servers.Controls.Add(_servers);
        var security = new TabPage("보호·검증"); security.Controls.Add(BuildSecurityPanel());
        var logs = new TabPage("로그"); logs.Controls.Add(_log);
        tabs.TabPages.AddRange(new[] { split, servers, security, logs });
        Controls.Add(tabs); Controls.Add(top);
    }

    Control BuildSplitPanel()
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), AutoScroll = true, WrapContents = false };
        panel.Controls.Add(new Label { Text = "VPN으로 보낼 도메인", AutoSize = true });
        var drow = new FlowLayoutPanel { Width = 800, Height = 32 }; var addD = new Button { Text = "도메인 추가" }; addD.Click += (_, _) => AddItem(_domain, _domains); drow.Controls.Add(_domain); drow.Controls.Add(addD); panel.Controls.Add(drow); panel.Controls.Add(_domains);
        var dremove = new Button { Text = "선택 도메인 삭제", Width = 130 }; dremove.Click += (_, _) => RemoveSelected(_domains); panel.Controls.Add(dremove);
        panel.Controls.Add(new Label { Text = "VPN으로 보낼 앱", AutoSize = true, Padding = new Padding(0, 12, 0, 0) });
        var arow = new FlowLayoutPanel { Width = 800, Height = 32 }; var browse = new Button { Text = "EXE 선택" }; browse.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "실행 파일|*.exe" }; if (d.ShowDialog() == DialogResult.OK) _app.Text = d.FileName; }; var addA = new Button { Text = "앱 추가" }; addA.Click += (_, _) => AddItem(_app, _apps); arow.Controls.Add(_app); arow.Controls.Add(browse); arow.Controls.Add(addA); panel.Controls.Add(arow); panel.Controls.Add(_apps);
        var aremove = new Button { Text = "선택 앱 삭제", Width = 130 }; aremove.Click += (_, _) => RemoveSelected(_apps); panel.Controls.Add(aremove);
        panel.Controls.Add(new Label { Text = "도메인은 VPN host route, 앱은 WFP 연결 리디렉션으로 적용됩니다. 둘 다 비어 있을 때만 전체 VPN입니다. 앱은 새로 시작한 연결부터 적용됩니다.", AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DarkGreen, Padding = new Padding(0, 16, 0, 0) });
        panel.Controls.Add(new Label { Text = "시작 설정", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 18, 0, 4) });
        _startWithWindows.CheckedChanged += (_, _) => SaveStartupSettings(applyTask: true);
        _autoConnectOnLaunch.CheckedChanged += (_, _) => SaveStartupSettings(applyTask: false);
        _startMinimized.CheckedChanged += (_, _) => SaveStartupSettings(applyTask: _startWithWindows.Checked);
        panel.Controls.Add(_startWithWindows);
        panel.Controls.Add(_autoConnectOnLaunch);
        panel.Controls.Add(_startMinimized);
        panel.Controls.Add(new Label { Text = "※ 시작 설정 변경은 다음 실행부터 적용됩니다.", AutoSize = true, ForeColor = Color.DimGray });
        return panel;
    }

    void SaveStartupSettings(bool applyTask)
    {
        _config.StartWithWindows = _startWithWindows.Checked;
        _config.AutoConnectOnLaunch = _autoConnectOnLaunch.Checked;
        _config.StartMinimized = _startMinimized.Checked;
        SaveConfig();
        if (applyTask) ApplyStartupRegistration();
    }

    Control BuildSecurityPanel()
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), WrapContents = false };
        p.Controls.Add(new Label { Text = "MVP 보안 동작", Font = new Font(Font, FontStyle.Bold), AutoSize = true });
        p.Controls.Add(new Label { Text = "✓ 도메인별 VPN host route 및 Route Guard\n✓ 선택 EXE별 WFP Split Tunnel\n✓ 선택 앱 직접 IPv6 우회 차단\n✓ 연결 후 SoftEther·어댑터·DNS·route 상태 검증\n✓ 연결 중 1시간마다 세션·route·WFP 상태 자동 점검\n△ DNS 암호화 강제는 아직 적용하지 않음 (기존 DNS를 무단 변경하지 않음)\n△ WebRTC 보호는 상태 경고 단계\n✓ 비정상 종료 시 WFP 자동 제거 및 다음 시작 때 route 복구\n✗ Kill Switch는 구현하지 않음", AutoSize = true });
        p.Controls.Add(new Label { Text = "현재 VPN 상태", AutoSize = true, Padding = new Padding(0, 20, 0, 0) }); p.Controls.Add(_status);
        return p;
    }

    void AddItem(TextBox input, ListBox target)
    { var v = input.Text.Trim(); if (v.Length > 0 && !target.Items.Contains(v)) target.Items.Add(v); input.Clear(); SaveConfig(); }
    void RemoveSelected(ListBox target)
    { if (target.SelectedIndex >= 0) { target.Items.RemoveAt(target.SelectedIndex); SaveConfig(); } }
    void ToggleSelectedServerFavorite()
    {
        if (_servers.SelectedItem is not VpnGateServer server) return;
        if (!_config.ServerStates.TryGetValue(server.Ip, out var state)) _config.ServerStates[server.Ip] = state = new();
        state.Favorite = !state.Favorite; SaveConfig(); Log($"{server.Ip} Favorite={state.Favorite}");
    }
    void ToggleSelectedServerBlacklist()
    {
        if (_servers.SelectedItem is not VpnGateServer server) return;
        if (!_config.ServerStates.TryGetValue(server.Ip, out var state)) _config.ServerStates[server.Ip] = state = new();
        state.Blacklisted = !state.Blacklisted; SaveConfig(); Log($"{server.Ip} Blacklist={state.Blacklisted}");
    }
    void ShowSelectedServerFailures()
    {
        if (_servers.SelectedItem is not VpnGateServer server) return;
        _config.ServerStates.TryGetValue(server.Ip, out var state);
        MessageBox.Show(this,
            state is null || state.Failures == 0
                ? "기록된 연결 실패가 없습니다."
                : $"실패 횟수: {state.Failures}\n마지막 사유: {state.LastFailureReason}",
            server.Ip,
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
    void ClearSelectedServerFailures()
    {
        if (_servers.SelectedItem is not VpnGateServer server || !_config.ServerStates.TryGetValue(server.Ip, out var state)) return;
        state.Failures = 0;
        state.LastFailureReason = "";
        SaveConfig();
        Log($"{server.Ip} 실패 기록 초기화");
    }
    bool IsUnavailable(VpnGateServer server)
    {
        return _config.ServerStates.TryGetValue(server.Ip, out var state) && state.Blacklisted;
    }
    async Task RefreshServersAsync()
    {
        if (!await _operationLock.WaitAsync(0)) return;
        try { SetStatus("VPN Gate 목록 받는 중..."); _serverCache = await _gate.FetchAsync(_country.Text.Trim(), (int)_maxPing.Value, (int)_minSpeed.Value, _config); _servers.Items.Clear(); foreach (var s in _serverCache) _servers.Items.Add(s); Log($"후보 {_serverCache.Count}개"); SetStatus($"후보 {_serverCache.Count}개"); }
        catch (Exception ex) { Log("서버 목록 오류: " + ex.Message); SetStatus("서버 목록 실패"); }
        finally { _operationLock.Release(); }
    }

    async Task ConnectAsync(string? skipServerIp = null)
    {
        if (!await _operationLock.WaitAsync(0)) return;
        using var connectionCancellation = new CancellationTokenSource();
        _connectCancellation = connectionCancellation;
        var cancellationToken = connectionCancellation.Token;
        try
        {
            _cancelRequested = false;
            await CleanupConnectionAsync();
            SaveConfig();
            var configuredDomains = _config.Domains.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var configuredApps = _config.Applications.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var missingApps = configuredApps.Where(x => !File.Exists(x)).ToList();
            if (missingApps.Count > 0)
            {
                Log("설정 오류: 앱 EXE를 찾을 수 없습니다: " + string.Join(", ", missingApps));
                SetStatus("앱 경로 확인 필요");
                return;
            }
            var fullTunnel = configuredDomains.Count == 0 && configuredApps.Count == 0;
            SetStatus("VPN Gate 목록 받는 중...");
            _serverCache = await _gate.FetchAsync(_country.Text.Trim(), (int)_maxPing.Value, (int)_minSpeed.Value, _config, cancellationToken);
            _servers.Items.Clear(); foreach (var s in _serverCache) _servers.Items.Add(s);
            var connectionCandidates = _serverCache
                .Where(server => !IsUnavailable(server))
                .Where(server => string.IsNullOrWhiteSpace(skipServerIp) ||
                    !server.Ip.Equals(skipServerIp, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Log($"검색 결과 {_serverCache.Count}개, 현재 연결 가능 {connectionCandidates.Count}개");
            foreach (var server in connectionCandidates)
            {
                if (_cancelRequested || _closing) break;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SetStatus($"연결 시도: {server.Ip}:{server.Port}"); Log($"연결 시도 {server}");
                    _routes.CapturePhysicalBaseline(Log);
                    await _softEther.ConnectAsync(server, Log, cancellationToken);
                    SetStatus("Split Tunnel route 적용 중...");
                    await _routes.ApplyAsync(configuredDomains, _softEther.AdapterName, Log, splitTunnel: !fullTunnel, appSplit: configuredApps.Count > 0);
                    if (configuredApps.Count > 0)
                    {
                        SetStatus("선택 앱 WFP 적용 중...");
                        try { await _appSplit.EnableAsync(configuredApps, _softEther.AdapterName, _config.ProtectIpv6, Log); }
                        catch (Exception ex)
                        {
                            Log("앱 Split Tunnel 설정 실패: " + ex.Message);
                            await CleanupConnectionAsync();
                            SetStatus("앱 Split Tunnel 설정 실패");
                            return;
                        }
                    }
                    SetStatus("연결 상태 검증 중...");
                    var verify = await ConnectionVerifier.VerifyAsync(
                        _softEther,
                        configuredDomains,
                        _routes.AppliedCount,
                        requireHostRoutes: !fullTunnel && configuredDomains.Count > 0,
                        requireAppSplit: configuredApps.Count > 0,
                        appSplitActive: _appSplit.Active,
                        Log);
                    verify.Failures.AddRange(await _routes.CheckHealthAsync(
                        splitTunnel: !fullTunnel,
                        appSplit: configuredApps.Count > 0,
                        requireHostRoutes: !fullTunnel && configuredDomains.Count > 0));
                    EndpointProbeResult? melonbooksCheck = null;
                    // 등록 도메인은 모두 route 대상으로 사용하지만, HTTP 404/200
                    // 품질 검사는 테스트용으로 지정한 Melonbooks에만 적용한다.
                    if (configuredDomains
                        .Select(NormalizeProbeDomain)
                        .Any(IsMelonbooksDomain))
                    {
                        const string probeDomain = "www.melonbooks.co.jp";
                        SetStatus($"테스트 사이트 검증: {probeDomain}");
                        melonbooksCheck = await EndpointProbe.CheckAsync(
                            $"https://{probeDomain}/",
                            _routes.ResolvedAddresses,
                            _routes.VpnAddress,
                            Log,
                            cancellationToken);
                        if (!melonbooksCheck.Passed) verify.Failures.Add(melonbooksCheck.Reason);
                    }
                    if (_cancelRequested || _closing)
                    {
                        await CleanupConnectionAsync();
                        break;
                    }
                    if (verify.Failures.Count == 0 && melonbooksCheck?.Passed != false)
                    {
                        _currentServer = server;
                        StartHourlyHealthMonitor(fullTunnel, configuredDomains, configuredApps, server);
                        SetStatus(fullTunnel ? "PROTECTED · 전체 VPN" : "PROTECTED · Split Tunnel");
                        Log("연결 검증 통과 · 1시간마다 자동 점검");
                        return;
                    }
                    Log("검증 실패: " + string.Join(", ", verify.Failures));
                    await CleanupConnectionAsync();
                    MarkFailure(server, string.Join(", ", verify.Failures));
                }
                catch (Exception ex)
                {
                    Log("연결 실패: " + ex.Message);
                    await CleanupConnectionAsync();
                    if (!_cancelRequested && !_closing) MarkFailure(server, ex.Message);
                }
            }
            SetStatus(_cancelRequested || _closing ? "연결 취소됨" : "조건에 맞는 서버 연결 실패");
        }
        catch (OperationCanceledException) { SetStatus("연결 취소됨"); }
        catch (Exception ex) { Log("자동 연결 오류: " + ex.Message); SetStatus("자동 연결 실패"); }
        finally
        {
            if (ReferenceEquals(_connectCancellation, connectionCancellation)) _connectCancellation = null;
            _operationLock.Release();
        }
    }

    async Task DisconnectAsync()
    {
        _cancelRequested = true;
        try { _connectCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        await _operationLock.WaitAsync();
        try { await CleanupConnectionAsync(); SetStatus("연결 해제됨"); }
        finally { _operationLock.Release(); }
    }
    async Task CleanupConnectionAsync()
    {
        await StopHourlyHealthMonitorAsync();
        _currentServer = null;
        try { await _appSplit.DisableAsync(Log); } catch (Exception ex) { Log("WFP 정리 경고: " + ex.Message); }
        try { await _softEther.DisconnectAsync(Log); } catch (Exception ex) { Log("SoftEther 해제 경고: " + ex.Message); }
        try { await _routes.RemoveAsync(Log); } catch (Exception ex) { Log("Route 정리 경고: " + ex.Message); }
    }
    void StartHourlyHealthMonitor(bool fullTunnel, IReadOnlyList<string> domains, IReadOnlyList<string> applications, VpnGateServer server)
    {
        var cancellation = new CancellationTokenSource();
        _healthCancellation = cancellation;
        var token = cancellation.Token;
        var monitorDomains = domains.ToList();
        var requireAppSplit = applications.Count > 0;
        _healthTask = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromHours(1), token).ConfigureAwait(false);
                    var failures = await CheckHourlyHealthAsync(fullTunnel, monitorDomains, requireAppSplit, token).ConfigureAwait(false);
                    if (failures.Count == 0)
                    {
                        Log("정기 연결 점검 통과 · 다음 점검 1시간 후");
                        continue;
                    }

                    Log("정기 연결 점검 1차 실패: " + string.Join(", ", failures) + " · 15초 후 재확인");
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                    failures = await CheckHourlyHealthAsync(fullTunnel, monitorDomains, requireAppSplit, token).ConfigureAwait(false);
                    if (failures.Count == 0)
                    {
                        Log("정기 연결 점검 재확인 통과");
                        continue;
                    }

                    var reason = "정기 연결 점검 실패: " + string.Join(", ", failures);
                    if (!token.IsCancellationRequested && !_closing && !_cancelRequested)
                        BeginInvoke(new Action(async () => await HandleHealthFailureAsync(server, reason)));
                    break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log("정기 연결 점검 오류: " + ex.Message);
            }
        });
    }
    async Task<List<string>> CheckHourlyHealthAsync(bool fullTunnel, IReadOnlyList<string> domains, bool requireAppSplit, CancellationToken token)
    {
        var failures = new List<string>();
        try
        {
            if (!await _softEther.IsConnectedAsync().ConfigureAwait(false)) failures.Add("SoftEther 세션");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add("SoftEther 상태 조회 실패: " + ex.Message);
        }
        if (requireAppSplit && !_appSplit.Active) failures.Add("앱 WFP Split Tunnel");
        failures.AddRange(await _routes.CheckHealthAsync(
            splitTunnel: !fullTunnel,
            appSplit: requireAppSplit,
            requireHostRoutes: !fullTunnel && domains.Count > 0).ConfigureAwait(false));

        if (domains.Select(NormalizeProbeDomain).Any(IsMelonbooksDomain))
        {
            var check = await EndpointProbe.CheckAsync(
                "https://www.melonbooks.co.jp/",
                _routes.ResolvedAddresses,
                _routes.VpnAddress,
                Log,
                token).ConfigureAwait(false);
            if (!check.Passed) failures.Add(check.Reason);
        }
        return failures.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
    async Task HandleHealthFailureAsync(VpnGateServer server, string reason)
    {
        if (_closing || _cancelRequested || !ReferenceEquals(_currentServer, server)) return;
        Log(reason + " · 자동 failover 시작");
        MarkFailure(server, reason);
        SetStatus("정기 점검 실패 · 재연결 중...");
        await ConnectAsync(server.Ip);
    }
    async Task StopHourlyHealthMonitorAsync()
    {
        var cancellation = _healthCancellation;
        var task = _healthTask;
        _healthCancellation = null;
        _healthTask = null;
        if (cancellation is null) return;
        cancellation.Cancel();
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cancellation.Dispose();
    }
    void MarkFailure(VpnGateServer s, string reason)
    {
        if (!_config.ServerStates.TryGetValue(s.Ip, out var st)) _config.ServerStates[s.Ip] = st = new();
        st.Failures++;
        st.LastFailureReason = reason;
        SaveConfig();
        Log($"{s.Ip} 실패 기록 {st.Failures}회: {reason}");
    }
    void SetStatus(string text)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text)); return; }
        _status.Text = text;
        var trayText = "SoftEther Auto Router · " + text;
        _tray.Text = trayText.Length <= 63 ? trayText : trayText[..63];
    }
    void Log(string text)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { BeginInvoke(() => Log(text)); return; }
        var line = $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}";
        _log.AppendText(line);
        try { Directory.CreateDirectory(_dataDir); File.AppendAllText(_logPath, line, Encoding.UTF8); } catch { }
    }
    void ShowFromTray() { ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate(); }
    static string NormalizeProbeDomain(string value)
    {
        var domain = value.Trim();
        if (Uri.TryCreate(domain, UriKind.Absolute, out var uri)) domain = uri.Host;
        return domain.TrimEnd('.');
    }
    static bool IsMelonbooksDomain(string domain)
    {
        var normalized = domain.Trim().TrimStart('*', '.');
        return normalized.Equals("melonbooks.co.jp", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("www.melonbooks.co.jp", StringComparison.OrdinalIgnoreCase);
    }
    void SaveConfig() { Directory.CreateDirectory(_dataDir); _config.Country = _country.Text; _config.MaxPingMs = (int)_maxPing.Value; _config.MinSpeedMbps = (int)_minSpeed.Value; _config.StartWithWindows = _startWithWindows.Checked; _config.AutoConnectOnLaunch = _autoConnectOnLaunch.Checked; _config.StartMinimized = _startMinimized.Checked; _config.Domains = _domains.Items.Cast<string>().ToList(); _config.Applications = _apps.Items.Cast<string>().ToList(); File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true })); }
    static AppConfig LoadConfig(string path) { try { return File.Exists(path) ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path)) ?? new() : new(); } catch { return new(); } }
}

public sealed class VpnGateClient
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    public async Task<List<VpnGateServer>> FetchAsync(string country, int maxPing, int minSpeed, AppConfig config, CancellationToken cancellationToken = default)
    {
        var text = await _http.GetStringAsync("https://www.vpngate.net/api/iphone/", cancellationToken);
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).ToList();
        var headerLineIndex = lines.FindIndex(x => x.TrimStart().StartsWith("#HostName", StringComparison.OrdinalIgnoreCase));
        if (headerLineIndex < 0 || headerLineIndex + 1 >= lines.Count) throw new InvalidOperationException("VPN Gate CSV 헤더를 찾지 못했습니다.");
        var header = Csv(lines[headerLineIndex]);
        if (header.Count > 0) header[0] = header[0].TrimStart('\uFEFF', '#').Trim();
        var result = new List<VpnGateServer>();
        foreach (var line in lines.Skip(headerLineIndex + 1).Where(x => !x.StartsWith("#", StringComparison.Ordinal)))
        {
            var c = Csv(line); string Get(string n) { var i = header.FindIndex(h => h.Equals(n, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i < c.Count ? c[i] : ""; }
            var ip = Get("IP"); var host = Get("HostName"); var cc = Get("CountryShort"); var cl = Get("CountryLong");
            if (!IPAddress.TryParse(ip, out _)) continue;
            if (!int.TryParse(Get("Ping"), out var ping) || !long.TryParse(Get("Speed"), out var speedBps) || !int.TryParse(Get("Score"), out var score)) continue;
            if (country.Length > 0 && !cl.Contains(country, StringComparison.OrdinalIgnoreCase) && !cc.Equals(country, StringComparison.OrdinalIgnoreCase)) continue;
            if (ping > maxPing || speedBps < minSpeed * 1_000_000L) continue;
            if (!config.ServerStates.TryGetValue(ip, out var st)) config.ServerStates[ip] = st = new ServerState();
            st.LastSeenUtc = DateTime.UtcNow;
            // VPN Gate's public CSV does not expose a separate SoftEther listener
            // field. In practice its TCP OpenVPN endpoint is also accepted by many
            // volunteer SoftEther servers; 443 is only the safe fallback when the
            // configuration cannot be decoded.
            var port = ExtractTcpPort(Get("OpenVPN_ConfigData_Base64")) ?? 443;
            result.Add(new VpnGateServer(host, ip, port, cl, ping, (int)Math.Min(int.MaxValue, speedBps / 1_000_000L), score, int.TryParse(Get("NumVpnSessions"), out var ss) ? ss : 0));
        }
        // VPN Gate 플러그인은 필터에 맞는 공개 목록을 최대 200개까지 보여준다.
        // 여기서 20개로 자르면 조건에 맞지만 Score가 낮은 서버가 화면에서 사라진다.
        return result
            .OrderByDescending(s => config.ServerStates.TryGetValue(s.Ip, out var st) && st.Favorite)
            .ThenByDescending(s => s.Score)
            .ThenBy(s => s.PingMs)
            .Take(200)
            .ToList();
    }
    static int? ExtractTcpPort(string base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            var config = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            var lines = config.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).ToList();
            if (!lines.Any(x => x.StartsWith("proto tcp", StringComparison.OrdinalIgnoreCase))) return null;
            foreach (var line in lines.Where(x => x.StartsWith("remote ", StringComparison.OrdinalIgnoreCase)))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && int.TryParse(parts[2], out var port) && port is > 0 and <= 65535) return port;
            }
        }
        catch { }
        return null;
    }
    static List<string> Csv(string line) { var r = new List<string>(); var b = new StringBuilder(); bool q = false; foreach (var ch in line) { if (ch == '"') q = !q; else if (ch == ',' && !q) { r.Add(b.ToString()); b.Clear(); } else b.Append(ch); } r.Add(b.ToString()); return r; }
}

public sealed class SoftEtherClient
{
    public string AdapterName { get; private set; } = "VPN";
    readonly string _account = "SoftEtherAutoRouter";
    string? _vpncmd;
    public SoftEtherClient() { _vpncmd = Find("vpncmd.exe"); }
    public async Task ConnectAsync(VpnGateServer s, Action<string> log, CancellationToken cancellationToken = default)
    {
        if (_vpncmd is null) throw new FileNotFoundException("vpncmd.exe를 찾지 못했습니다. SoftEther VPN Client를 설치하세요.");
        AdapterName = FindAdapterName();
        log($"SoftEther 어댑터: {AdapterName}");
        await RunAsync($"/client localhost /cmd AccountDisconnect {_account}", log, ignoreFailure: true, suppressOutput: true, cancellationToken);
        await RunAsync($"/client localhost /cmd AccountDelete {_account}", log, ignoreFailure: true, suppressOutput: true, cancellationToken);
        await RunAsync($"/client localhost /cmd AccountCreate {_account} /SERVER:{s.Ip}:{s.Port} /HUB:VPNGATE /USERNAME:vpn /NICNAME:\"{AdapterName}\"", log, suppressOutput: true, cancellationToken: cancellationToken);
        await RunAsync($"/client localhost /cmd AccountUsernameSet {_account} /USERNAME:vpn", log, suppressOutput: true, cancellationToken: cancellationToken);
        await RunAsync($"/client localhost /cmd AccountPasswordSet {_account} /PASSWORD:vpn /TYPE:standard", log, suppressOutput: true, cancellationToken: cancellationToken);
        log("주의: VPN Gate 공개 서버의 인증서 pinning은 하지 않습니다. 민감한 용도로 사용하지 마세요.");
        await RunAsync($"/client localhost /cmd AccountStatusHide {_account}", log, ignoreFailure: true, suppressOutput: true, cancellationToken);
        await RunAsync($"/client localhost /cmd AccountConnect {_account}", log, suppressOutput: true, cancellationToken: cancellationToken);
        log("SoftEther 연결 명령 완료, 세션 확인 중...");
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(1000, cancellationToken);
            var status = await RunAsync($"/client localhost /cmd AccountStatusGet {_account}", log, ignoreFailure: true, suppressOutput: true, cancellationToken);
            if (IsEstablishedStatus(status))
            {
                AdapterName = FindAdapterName();
                await WaitForAdapterAddressAsync();
                log("SoftEther 세션 및 VPN 어댑터 IPv4 준비 완료");
                return;
            }
            if (status.Contains("Error occurred", StringComparison.OrdinalIgnoreCase) || status.Contains("Connection Failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SoftEther 계정 연결 상태가 실패로 보고되었습니다.");
        }
        throw new TimeoutException("SoftEther 연결 확인 시간 초과");
    }
    public async Task DisconnectAsync(Action<string> log) { if (_vpncmd is not null) await RunAsync($"/client localhost /cmd AccountDisconnect {_account}", log, ignoreFailure: true, suppressOutput: true); }
    public async Task<bool> IsConnectedAsync()
    {
        if (_vpncmd is null) return false;
        var output = await RunAsync($"/client localhost /cmd AccountStatusGet {_account}", _ => { }, ignoreFailure: true);
        return IsEstablishedStatus(output);
    }
    static bool IsEstablishedStatus(string output) =>
        output.Contains("Connection Completed (Session Established)", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("Session Established", StringComparison.OrdinalIgnoreCase);
    async Task WaitForAdapterAddressAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x =>
                x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase) ||
                x.Name.Contains(AdapterName, StringComparison.OrdinalIgnoreCase));
            var hasV4 = adapter?.OperationalStatus == OperationalStatus.Up && adapter.GetIPProperties().UnicastAddresses.Any(x =>
                x.Address.AddressFamily == AddressFamily.InterNetwork && !x.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
            var hasGateway = adapter?.GetIPProperties().GatewayAddresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork) == true;
            if (hasV4 && hasGateway) return;
            await Task.Delay(500);
        }
        throw new TimeoutException("SoftEther VPN 어댑터의 IPv4/gateway 준비 시간 초과");
    }
    async Task<string> RunAsync(string args, Action<string> log, bool ignoreFailure = false, bool suppressOutput = false, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(_vpncmd!, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.Default,
            StandardErrorEncoding = Encoding.Default
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("vpncmd.exe 프로세스를 시작하지 못했습니다.");
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"vpncmd 명령 시간 초과: {args}");
        }
        var o = await stdoutTask; var e = await stderrTask;
        if (!suppressOutput && !string.IsNullOrWhiteSpace(o)) log(o.Trim());
        var combined = o + Environment.NewLine + e;
        if (!ignoreFailure && (p.ExitCode != 0 || combined.Contains("Error occurred.", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(e) ? o.Trim() : e.Trim());
        return combined;
    }
    static string? Find(string name) { var candidates = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoftEther VPN Client", name), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "SoftEther VPN Client", name), name }; return candidates.FirstOrDefault(File.Exists) ?? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(x => Path.Combine(x, name)).FirstOrDefault(File.Exists); }
    static string FindAdapterName()
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("VPN Client Adapter", StringComparison.OrdinalIgnoreCase));
        if (adapter is null) return "VPN";
        const string suffix = " - VPN Client";
        return adapter.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? adapter.Name[..^suffix.Length] : adapter.Name;
    }
}

public sealed class RouteManager
{
    readonly List<(IPAddress Address, int IfIndex)> _v4 = new();
    readonly List<(IPAddress Address, int IfIndex)> _v6 = new();
    (IPAddress Gateway, int IfIndex)? _appFallback;
    IPAddress? _vpnGateway;
    int _vpnIndex = -1;
    PhysicalDefault? _physicalBaseline;
    CancellationTokenSource? _guardCancellation;
    Task? _guardTask;
    readonly string _statePath;
    public Dictionary<string, IPAddress[]> ResolvedAddresses { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IPAddress? VpnAddress { get; private set; }
    public RouteManager(string statePath) { _statePath = statePath; }
    public int AppliedCount => _v4.Count + _v6.Count;
    public void CapturePhysicalBaseline(Action<string> log)
    {
        var candidate = NetworkInterface.GetAllNetworkInterfaces()
            .Where(x => x.OperationalStatus == OperationalStatus.Up && !x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase))
            .Select(x => new { Adapter = x, Gateway = x.GetIPProperties().GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))?.Address })
            .FirstOrDefault(x => x.Gateway is not null && x.Adapter.GetIPProperties().GetIPv4Properties()?.Index is not null);
        if (candidate is null) return;
        _physicalBaseline = new(candidate.Gateway!, candidate.Adapter.GetIPProperties().GetIPv4Properties()!.Index);
        log($"Route Guard: 물리 기본 경로 기억 {_physicalBaseline.Gateway} IF {_physicalBaseline.IfIndex}");
    }
    public async Task ApplyAsync(IEnumerable<string> domains, string adapterHint, Action<string> log, bool splitTunnel, bool appSplit)
    {
        var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.Name.Contains(adapterHint, StringComparison.OrdinalIgnoreCase) || x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase));
        var index = ni?.GetIPProperties().GetIPv4Properties()?.Index ?? -1;
        if (ni is null || index < 0) throw new InvalidOperationException("Route Guard: SoftEther adapter index를 찾지 못했습니다.");
        VpnAddress = ni.GetIPProperties().UnicastAddresses
            .Select(x => x.Address)
            .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(x) &&
                !x.ToString().StartsWith("169.254.", StringComparison.Ordinal));
        if (VpnAddress is null) throw new InvalidOperationException("Route Guard: SoftEther adapter IPv4를 찾지 못했습니다.");
        var gateway = ni.GetIPProperties().GatewayAddresses.FirstOrDefault(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address;
        if (gateway is null) throw new InvalidOperationException("Route Guard: VPN gateway를 찾지 못했습니다.");
        _vpnGateway = gateway;
        _vpnIndex = index;
        if (!splitTunnel)
        {
            log("Full Tunnel: VPN 기본 route를 유지합니다.");
            return;
        }
        var requestedDomains = domains.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (_physicalBaseline is null) throw new InvalidOperationException("Route Guard: VPN 연결 전 물리 기본 route를 확인하지 못했습니다.");
        // ADD may report that the route already exists. That is harmless; the important
        // invariant is that the user's physical default remains available in split mode.
        await RunAsync("route.exe", $"ADD 0.0.0.0 MASK 0.0.0.0 {_physicalBaseline.Gateway} IF {_physicalBaseline.IfIndex} METRIC 1", log, true);

        // Remove the low-metric SoftEther default so ordinary applications keep using
        // the physical default route. Selected apps are source-bound to the VPN address
        // by WFP and use the last-resort VPN default below.
        await RunAsync("route.exe", $"DELETE 0.0.0.0 MASK 0.0.0.0 {gateway} IF {index}", log, true);
        if (appSplit)
        {
            await RunAsync("route.exe", $"ADD 0.0.0.0 MASK 0.0.0.0 {gateway} IF {index} METRIC 5000", log);
            _appFallback = (gateway, index);
            SaveState();
            log("Route Guard: 선택 앱용 VPN 최후순위 route 적용 (일반 인터넷은 물리 경로 유지)");
        }
        StartRouteGuard(gateway, index, appSplit, log);
        var resolved = new List<(string Domain, IPAddress[] Addresses)>();
        var expandedDomains = requestedDomains
            .Select(x => x.Trim().TrimStart('*', '.'))
            .Where(x => x.Length > 0)
            .SelectMany(x => x.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? new[] { x, x[4..] }
                : new[] { x, "www." + x })
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var domain in expandedDomains)
        {
            IPAddress[] ips;
            try { ips = await Dns.GetHostAddressesAsync(domain); }
            catch (Exception ex) { log($"Route Guard DNS 조회 실패: {domain} ({ex.Message})"); continue; }
            if (ips.Length > 0) resolved.Add((domain, ips.Distinct().ToArray()));
        }
        if (requestedDomains.Count > 0 && resolved.Count == 0) throw new InvalidOperationException("Route Guard: 등록 도메인의 DNS 결과가 없어 host route를 만들지 못했습니다.");
        ResolvedAddresses.Clear();
        foreach (var item in resolved) ResolvedAddresses[item.Domain] = item.Addresses;
        foreach (var ip in resolved.SelectMany(x => x.Addresses).Distinct())
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                await RunAsync("route.exe", $"DELETE {ip} MASK 255.255.255.255 IF {index}", log, true);
                await RunAsync("route.exe", $"ADD {ip} MASK 255.255.255.255 {gateway} IF {index} METRIC 5", log);
                _v4.Add((ip, index));
                SaveState();
            }
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                await RunAsync("netsh.exe", $"interface ipv6 delete route {ip}/128 interface={index} store=active", log, true);
                await RunAsync("netsh.exe", $"interface ipv6 add route {ip}/128 interface={index} metric=5 store=active", log);
                _v6.Add((ip, index));
                SaveState();
            }
        }
        log($"Route Guard: {_v4.Count} IPv4 / {_v6.Count} IPv6 host route 적용");
    }
    public async Task<List<string>> CheckHealthAsync(bool splitTunnel, bool appSplit, bool requireHostRoutes)
    {
        var failures = new List<string>();
        if (_vpnGateway is null || _vpnIndex < 0)
        {
            failures.Add("VPN route 기준 없음");
            return failures;
        }

        IReadOnlyList<RouteEntry> routes;
        try { routes = await ReadActiveRoutesAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            failures.Add("Windows route 조회 실패: " + ex.Message);
            return failures;
        }

        var defaults = routes.Where(x => x.DestinationPrefix.Equals("0.0.0.0/0", StringComparison.OrdinalIgnoreCase)).ToList();
        var vpnDefaults = defaults.Where(x => x.InterfaceIndex == _vpnIndex && AddressEquals(x.NextHop, _vpnGateway)).ToList();
        if (!splitTunnel)
        {
            if (vpnDefaults.Count == 0) failures.Add("VPN 기본 route 없음");
            return failures;
        }

        if (_physicalBaseline is not { } physical ||
            !defaults.Any(x => x.InterfaceIndex == physical.IfIndex &&
                AddressEquals(x.NextHop, physical.Gateway) && x.RouteMetric <= 10))
            failures.Add("물리 인터넷 우선 route 없음");

        if (appSplit)
        {
            if (!vpnDefaults.Any(x => x.RouteMetric >= 4000))
                failures.Add("선택 앱용 VPN 최후순위 route 없음");
        }
        else if (vpnDefaults.Count > 0)
        {
            failures.Add("미선택 앱까지 VPN이 적용되는 기본 route 감지");
        }

        if (requireHostRoutes)
        {
            if (_v4.Count + _v6.Count == 0) failures.Add("도메인 host route 없음");
            foreach (var (address, ifIndex) in _v4)
                if (!routes.Any(x => x.InterfaceIndex == ifIndex && PrefixEquals(x.DestinationPrefix, address, 32)))
                    failures.Add($"도메인 IPv4 route 누락: {address}");
            foreach (var (address, ifIndex) in _v6)
                if (!routes.Any(x => x.InterfaceIndex == ifIndex && PrefixEquals(x.DestinationPrefix, address, 128)))
                    failures.Add($"도메인 IPv6 route 누락: {address}");
        }
        return failures;
    }
    public async Task RemoveAsync(Action<string> log)
    {
        await StopRouteGuardAsync();
        foreach (var (ip, index) in _v4) await RunAsync("route.exe", $"DELETE {ip} MASK 255.255.255.255 IF {index}", log, true);
        foreach (var (ip, index) in _v6) await RunAsync("netsh.exe", $"interface ipv6 delete route {ip}/128 interface={index} store=active", log, true);
        if (_appFallback is { } fallback)
        {
            await RunAsync("route.exe", $"DELETE 0.0.0.0 MASK 0.0.0.0 {fallback.Gateway} IF {fallback.IfIndex}", log, true);
            log("Route Guard: 선택 앱용 VPN 최후순위 route 원복");
        }
        if (_v4.Count + _v6.Count > 0) log("Route Guard: 임시 host route 원복");
        _v4.Clear(); _v6.Clear();
        _appFallback = null;
        _vpnGateway = null;
        _vpnIndex = -1;
        VpnAddress = null;
        ResolvedAddresses.Clear();
        try { if (File.Exists(_statePath)) File.Delete(_statePath); } catch { }
    }
    void StartRouteGuard(IPAddress vpnGateway, int vpnIndex, bool appSplit, Action<string> log)
    {
        if (_physicalBaseline is null) return;
        _guardCancellation?.Cancel();
        _guardCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _guardCancellation = cancellation;
        var physical = _physicalBaseline;
        _guardTask = Task.Run(async () =>
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), cancellation.Token).ConfigureAwait(false);

                    // SoftEther's virtual DHCP can refresh its low-metric default route
                    // after the initial split setup. Reassert both invariants so an
                    // unselected process can never become full-tunnel later.
                    var physicalChanged = await RunAsync(
                        "route.exe",
                        $"CHANGE 0.0.0.0 MASK 0.0.0.0 {physical.Gateway} IF {physical.IfIndex} METRIC 1",
                        _ => { },
                        true).ConfigureAwait(false);
                    if (!physicalChanged)
                        await RunAsync(
                            "route.exe",
                            $"ADD 0.0.0.0 MASK 0.0.0.0 {physical.Gateway} IF {physical.IfIndex} METRIC 1",
                            _ => { },
                            true).ConfigureAwait(false);

                    if (appSplit)
                    {
                        var vpnChanged = await RunAsync(
                            "route.exe",
                            $"CHANGE 0.0.0.0 MASK 0.0.0.0 {vpnGateway} IF {vpnIndex} METRIC 5000",
                            _ => { },
                            true).ConfigureAwait(false);
                        if (!vpnChanged)
                            await RunAsync(
                                "route.exe",
                                $"ADD 0.0.0.0 MASK 0.0.0.0 {vpnGateway} IF {vpnIndex} METRIC 5000",
                                _ => { },
                                true).ConfigureAwait(false);
                    }
                    else
                    {
                        await RunAsync(
                            "route.exe",
                            $"DELETE 0.0.0.0 MASK 0.0.0.0 {vpnGateway} IF {vpnIndex}",
                            _ => { },
                            true).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                catch (Exception ex) { log("Route Guard 자동 복구 경고: " + ex.Message); }
            }
        });
        log("Route Guard: 기본 route를 8초마다 감시합니다.");
    }
    async Task StopRouteGuardAsync()
    {
        var cancellation = _guardCancellation;
        var guard = _guardTask;
        _guardCancellation = null;
        _guardTask = null;
        if (cancellation is null) return;
        cancellation.Cancel();
        if (guard is not null)
        {
            try { await guard.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cancellation.Dispose();
    }
    public async Task RecoverAsync(Action<string> log)
    {
        if (!File.Exists(_statePath)) return;
        try
        {
            var state = JsonSerializer.Deserialize<PersistedRoutes>(File.ReadAllText(_statePath));
            if (state is null) return;
            foreach (var route in state.V4) if (IPAddress.TryParse(route.Address, out var ip)) await RunAsync("route.exe", $"DELETE {ip} MASK 255.255.255.255 IF {route.IfIndex}", log, true);
            foreach (var route in state.V6) if (IPAddress.TryParse(route.Address, out var ip)) await RunAsync("netsh.exe", $"interface ipv6 delete route {ip}/128 interface={route.IfIndex} store=active", log, true);
            if (state.AppFallback is { } fallback && IPAddress.TryParse(fallback.Address, out var gateway))
                await RunAsync("route.exe", $"DELETE 0.0.0.0 MASK 0.0.0.0 {gateway} IF {fallback.IfIndex}", log, true);
            File.Delete(_statePath);
            log("이전 실행에서 남은 Auto Router route를 정리했습니다.");
        }
        catch (Exception ex) { log("이전 route 자동 복구 실패: " + ex.Message); }
    }
    void SaveState()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(new PersistedRoutes
            {
                V4 = _v4.Select(x => new PersistedRoute(x.Address.ToString(), x.IfIndex)).ToList(),
                V6 = _v6.Select(x => new PersistedRoute(x.Address.ToString(), x.IfIndex)).ToList(),
                AppFallback = _appFallback is { } fallback ? new PersistedRoute(fallback.Gateway.ToString(), fallback.IfIndex) : null
            }));
        }
        catch { }
    }
    sealed record PersistedRoutes
    {
        public List<PersistedRoute> V4 { get; init; } = new();
        public List<PersistedRoute> V6 { get; init; } = new();
        public PersistedRoute? AppFallback { get; init; }
    }
    sealed record PersistedRoute(string Address, int IfIndex);
    sealed record PhysicalDefault(IPAddress Gateway, int IfIndex);
    sealed record RouteEntry
    {
        public string DestinationPrefix { get; init; } = "";
        public string NextHop { get; init; } = "";
        public int InterfaceIndex { get; init; }
        public int RouteMetric { get; init; }
    }
    static bool AddressEquals(string value, IPAddress expected) =>
        IPAddress.TryParse(value, out var parsed) && parsed.Equals(expected);
    static bool PrefixEquals(string prefix, IPAddress expected, int prefixLength)
    {
        var parts = prefix.Split('/', 2);
        return parts.Length == 2 &&
            int.TryParse(parts[1], out var actualLength) && actualLength == prefixLength &&
            IPAddress.TryParse(parts[0], out var parsed) && parsed.Equals(expected);
    }
    static async Task<IReadOnlyList<RouteEntry>> ReadActiveRoutesAsync()
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("@(Get-NetRoute -PolicyStore ActiveStore -ErrorAction Stop | Select-Object DestinationPrefix,NextHop,InterfaceIndex,RouteMetric) | ConvertTo-Json -Compress");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell route 조회를 시작하지 못했습니다.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("Windows route 조회 시간 초과");
        }
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException((string.IsNullOrWhiteSpace(error) ? output : error).Trim());
        return JsonSerializer.Deserialize<List<RouteEntry>>(output) ?? new List<RouteEntry>();
    }
    static async Task<bool> RunAsync(string file, string args, Action<string> log, bool ignoreFailure = false)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{file} 명령 시간 초과: {args}");
        }
        var output = await stdout; var error = await stderr;
        if (p.ExitCode != 0 && !ignoreFailure)
        {
            var detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException($"{file} 실패: {detail.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(output)) log(output.Trim());
        return p.ExitCode == 0;
    }
}

public sealed record VerifyResult(bool AllPassed, List<string> Failures);

public sealed record EndpointProbeResult(bool Passed, string Reason);
public static class EndpointProbe
{
    public static async Task<EndpointProbeResult> CheckAsync(
        string url,
        IReadOnlyDictionary<string, IPAddress[]> resolvedAddresses,
        IPAddress? expectedVpnAddress,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var startUri)) return new(false, "검증 URL 형식 오류");
        if (expectedVpnAddress is null || expectedVpnAddress.AddressFamily != AddressFamily.InterNetwork)
            return new(false, "사이트 검증용 VPN IPv4가 없습니다.");
        try
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = true, UseProxy = false, AutomaticDecompression = System.Net.DecompressionMethods.All };
            handler.ConnectCallback = async (context, cancellationToken) =>
            {
                IPAddress[] addresses;
                if (resolvedAddresses.TryGetValue(context.DnsEndPoint.Host, out var knownAddresses) && knownAddresses.Length > 0)
                    addresses = knownAddresses;
                else
                    addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                foreach (var address in addresses.Where(x => x.AddressFamily == expectedVpnAddress.AddressFamily))
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        // Merely having a host route is not enough proof. Binding the
                        // probe to the VPN address guarantees the validation request
                        // cannot silently fall back to the physical interface.
                        socket.Bind(new IPEndPoint(expectedVpnAddress, 0));
                        await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                        var local = socket.LocalEndPoint as IPEndPoint;
                        if (local is null || !local.Address.Equals(expectedVpnAddress))
                            throw new InvalidOperationException($"사이트 검증이 VPN 주소를 사용하지 않았습니다: {local?.Address}");
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); }
                }
                throw new SocketException((int)SocketError.HostUnreachable);
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Whale/4.29.282.14 Safari/537.36");
            http.DefaultRequestHeaders.CacheControl = new() { NoCache = true, NoStore = true };
            using var response = await http.GetAsync(startUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var finalUri = response.RequestMessage?.RequestUri ?? startUri;
            var redirected = !string.Equals(startUri.Host, finalUri.Host, StringComparison.OrdinalIgnoreCase) || startUri.AbsolutePath != finalUri.AbsolutePath;
            var body = string.Empty;
            if (response.Content.Headers.ContentLength is null or <= 1_048_576) body = await response.Content.ReadAsStringAsync(cancellationToken);
            var looksLike404 = (int)response.StatusCode == 404 ||
                finalUri.AbsolutePath.Contains("404", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(body, "<title[^>]*>[^<]*(404|not found|見つかりません)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                body.Contains("ご指定のページが見つかりません", StringComparison.OrdinalIgnoreCase);
            if (looksLike404)
            {
                log($"사이트 검증 실패: {startUri.Host}가 404 페이지로 응답했습니다. 최종 URL={finalUri}");
                return new(false, $"사이트 404: {startUri.Host}");
            }
            if (!response.IsSuccessStatusCode)
            {
                log($"사이트 검증 실패: HTTP {(int)response.StatusCode}, 최종 URL={finalUri}");
                return new(false, $"사이트 HTTP {(int)response.StatusCode}: {startUri.Host}");
            }
            log($"사이트 검증 통과: HTTP {(int)response.StatusCode}, 최종 URL={finalUri}{(redirected ? " (redirected)" : "")}");
            return new(true, "");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            log($"사이트 검증 실패: {startUri.Host} ({ex.Message})");
            return new(false, $"사이트 접속 실패: {startUri.Host}");
        }
    }
}

public static class ConnectionVerifier
{
    public static async Task<VerifyResult> VerifyAsync(
        SoftEtherClient softEther,
        IEnumerable<string> domains,
        int appliedRoutes,
        bool requireHostRoutes,
        bool requireAppSplit,
        bool appSplitActive,
        Action<string> log)
    {
        var fail = new List<string>();
        if (!await softEther.IsConnectedAsync()) fail.Add("SoftEther 연결 상태");
        var adapters = NetworkInterface.GetAllNetworkInterfaces(); var vpn = adapters.FirstOrDefault(x => x.Name.Contains(softEther.AdapterName, StringComparison.OrdinalIgnoreCase) || x.Description.Contains("SoftEther", StringComparison.OrdinalIgnoreCase)); if (vpn is null || vpn.OperationalStatus != OperationalStatus.Up) fail.Add("VPN adapter");
        if (requireHostRoutes && domains.Any() && appliedRoutes == 0) fail.Add("VPN route");
        if (requireAppSplit && !appSplitActive) fail.Add("앱 WFP Split Tunnel");
        foreach (var domain in domains.Where(d => !d.StartsWith("*"))) try { var ips = await Dns.GetHostAddressesAsync(domain); if (ips.Length == 0) fail.Add($"DNS:{domain}"); else log($"DNS {domain}: {string.Join(",", ips.Select(x => x.ToString()))}"); } catch { fail.Add($"DNS:{domain}"); }
        try { using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) }; var ip = await http.GetStringAsync("https://api.ipify.org"); log("Public IP: " + ip.Trim()); } catch (Exception ex) { log("Public IP 검증 경고: " + ex.Message); }
        if (NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal)) log("IPv6 global 주소 감지: 현재 MVP는 IPv6 전체 차단/WFP 검증을 적용하지 않습니다.");
        return new VerifyResult(fail.Count == 0, fail);
    }
}
