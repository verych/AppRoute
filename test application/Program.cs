using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AppRouteTestApp;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--child-fetch")
        {
            return RunChildFetch(args[1]);
        }

        if (args.Length >= 1 && args[0] == "--run-suite-json")
        {
            return HeadlessSuiteRunner.Run(args);
        }

        ApplicationConfiguration.Initialize();
#pragma warning disable WFO5001
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001
        Application.Run(new MainForm());
        return 0;
    }

    private static int RunChildFetch(string url)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 AppRouteTestApp-Child/1.0");
            using var resp = client.GetAsync(url).GetAwaiter().GetResult();
            var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim();
            Console.WriteLine($"PID={Environment.ProcessId} | HTTP {(int)resp.StatusCode} (HTTP/{resp.Version}) | {body}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PID={Environment.ProcessId} | {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}

internal static class HeadlessSuiteRunner
{
    private static readonly object OutputLock = new();

    public static int Run(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        var httpUrl = GetArg(args, "--http-url") ?? "https://api.ipify.org/";
        var domain = GetArg(args, "--domain") ?? "google.com";
        var dnsServer = GetArg(args, "--dns-server") ?? "1.1.1.1";
        var quicUrl = GetArg(args, "--quic-url") ?? "https://cloudflare-quic.com/";
        var tcpTarget = GetArg(args, "--tcp-target") ?? "1.1.1.1:443";
        var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";

        Emit(new
        {
            type = "start",
            pid = Environment.ProcessId,
            exePath
        });

        var results = RunAllAsync(httpUrl, domain, dnsServer, quicUrl, tcpTarget, exePath).GetAwaiter().GetResult();
        var passed = results.Count(static r => r.Ok);
        var failed = results.Length - passed;
        var externalIp = results.FirstOrDefault(static r => r.Id == "http")?.ExternalIp
            ?? results.FirstOrDefault(static r => r.Id == "child")?.ExternalIp;

        Emit(new
        {
            type = "complete",
            passed,
            failed,
            externalIp
        });
        return 0;
    }

    private sealed record ProbeOutcome(string Id, bool Ok, string? ExternalIp = null);

    private static async Task<ProbeOutcome[]> RunAllAsync(
        string httpUrl,
        string domain,
        string dnsServer,
        string quicUrl,
        string tcpTarget,
        string exePath)
    {
        var tasks = new[]
        {
            RunHttpAsync(httpUrl),
            RunSystemDnsAsync(domain),
            RunRawUdpDnsAsync(domain, dnsServer),
            RunQuicAsync(quicUrl),
            RunTcpTlsAsync(tcpTarget),
            RunChildAsync(exePath, httpUrl)
        };
        return await Task.WhenAll(tasks);
    }

    private static async Task<ProbeOutcome> RunHttpAsync(string url)
    {
        EmitProbe("http", "running", "Fetching...", url, 0);
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(7),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppRouteTestApp/1.0");
            using var resp = await client.GetAsync(url, cts.Token);
            var rawBody = (await resp.Content.ReadAsStringAsync(cts.Token)).Trim();
            sw.Stop();

            var summary = ProbeHelpers.ExtractHttpSummary(rawBody);
            var ip = ProbeHelpers.ExtractIpAddress(rawBody);
            var ok = resp.IsSuccessStatusCode;
            EmitProbe("http", ok ? "ok" : "fail", summary,
                $"HTTP {(int)resp.StatusCode} (HTTP/{resp.Version}) | {sw.ElapsedMilliseconds} ms",
                sw.ElapsedMilliseconds, ip);
            return new ProbeOutcome("http", ok, ok ? ip : null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("http", "fail", ProbeHelpers.ShortError(ex), $"{sw.ElapsedMilliseconds} ms | {url}", sw.ElapsedMilliseconds);
            return new ProbeOutcome("http", false);
        }
    }

    private static async Task<ProbeOutcome> RunSystemDnsAsync(string domain)
    {
        EmitProbe("sysdns", "running", "Resolving...", domain, 0);
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var addresses = await Dns.GetHostAddressesAsync(domain, cts.Token);
            sw.Stop();
            var first = addresses.FirstOrDefault()?.ToString() ?? "empty";
            EmitProbe("sysdns", "ok", first, $"{addresses.Length} addresses | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("sysdns", true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("sysdns", "fail", ProbeHelpers.ShortError(ex), $"{sw.ElapsedMilliseconds} ms | {domain}", sw.ElapsedMilliseconds);
            return new ProbeOutcome("sysdns", false);
        }
    }

    private static async Task<ProbeOutcome> RunRawUdpDnsAsync(string domain, string dnsServer)
    {
        EmitProbe("udpdns", "running", "UDP:53...", $"{domain} @ {dnsServer}", 0);
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var query = ProbeHelpers.BuildDnsAQuery(domain, out var txId);
            using var udp = new UdpClient();
            udp.Connect(dnsServer, 53);
            await udp.SendAsync(query, cts.Token);
            var result = await udp.ReceiveAsync(cts.Token);
            sw.Stop();
            var ips = ProbeHelpers.ParseDnsAResponse(result.Buffer, txId);
            var first = ips.FirstOrDefault() ?? $"{result.Buffer.Length} bytes";
            EmitProbe("udpdns", "ok", first, $"via {dnsServer}:53 | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("udpdns", true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("udpdns", "fail", ProbeHelpers.ShortError(ex), $"via {dnsServer}:53 | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("udpdns", false);
        }
    }

    private static async Task<ProbeOutcome> RunQuicAsync(string url)
    {
        EmitProbe("quic", "running", "HTTP/3...", url, 0);
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 AppRouteTestApp-QUIC/1.0");
            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using var resp = await client.SendAsync(req, cts.Token);
            _ = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();
            EmitProbe("quic", "ok", $"HTTP/{resp.Version} {(int)resp.StatusCode}", $"{sw.ElapsedMilliseconds} ms | UDP:443 reachable", sw.ElapsedMilliseconds);
            return new ProbeOutcome("quic", true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("quic", "fail", ProbeHelpers.ShortError(ex), $"{sw.ElapsedMilliseconds} ms | QUIC blocked or unavailable", sw.ElapsedMilliseconds);
            return new ProbeOutcome("quic", false);
        }
    }

    private static async Task<ProbeOutcome> RunTcpTlsAsync(string target)
    {
        EmitProbe("tcp", "running", "Connecting...", target, 0);
        var sw = Stopwatch.StartNew();
        try
        {
            var parts = target.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[1], out var port) || port is < 1 or > 65535)
                throw new ArgumentException("Invalid host:port target.");

            var host = parts[0];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token);
            var connectMs = sw.ElapsedMilliseconds;
            var remoteEp = tcp.Client.RemoteEndPoint;
            var headline = $"TCP OK ({connectMs} ms)";
            if (port == 443)
            {
                using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cts.Token);
                headline = $"{ssl.SslProtocol} OK";
            }
            sw.Stop();
            EmitProbe("tcp", "ok", headline, $"{remoteEp} | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("tcp", true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("tcp", "fail", ProbeHelpers.ShortError(ex), $"{target} | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("tcp", false);
        }
    }

    private static async Task<ProbeOutcome> RunChildAsync(string exePath, string url)
    {
        EmitProbe("child", "running", "Spawning...", url, 0);
        var sw = Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(exePath))
                throw new InvalidOperationException("Executable path unknown.");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--child-fetch");
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child process.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            var stdout = (await stdoutTask).Trim();
            sw.Stop();

            var ok = proc.ExitCode == 0;
            var shortVal = ok ? ProbeHelpers.ExtractChildValue(stdout) : $"ExitCode={proc.ExitCode}";
            var ip = ok ? ProbeHelpers.ExtractIpAddress(shortVal) : null;
            EmitProbe("child", ok ? "ok" : "fail", shortVal, $"child process | {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds, ip);
            return new ProbeOutcome("child", ok, ip);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitProbe("child", "fail", ProbeHelpers.ShortError(ex), $"{sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds);
            return new ProbeOutcome("child", false);
        }
    }

    private static void EmitProbe(string id, string state, string value, string meta, long elapsedMs, string? externalIp = null) =>
        Emit(new
        {
            type = "probe",
            id,
            state,
            value,
            meta,
            elapsedMs,
            externalIp
        });

    private static void Emit(object payload)
    {
        var line = JsonSerializer.Serialize(payload);
        lock (OutputLock)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}

internal static class ProbeHelpers
{
    public static string? ExtractIpAddress(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (IPAddress.TryParse(trimmed, out var direct))
            return direct.ToString();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("ip", out var pIp))
                {
                    var s = pIp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s) && IPAddress.TryParse(s, out var parsed))
                        return parsed.ToString();
                }
            }
            catch { }
        }
        var firstToken = trimmed.Split([' ', '\r', '\n', '|'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return firstToken is not null && IPAddress.TryParse(firstToken, out var tok) ? tok.ToString() : null;
    }

    public static string ExtractHttpSummary(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(empty response)";
        if (body.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var ip = root.TryGetProperty("ip", out var pIp) ? pIp.GetString() : null;
                var country = root.TryGetProperty("country", out var pC) ? pC.GetString() : null;
                var org = root.TryGetProperty("org", out var pO) ? pO.GetString() : null;
                if (!string.IsNullOrWhiteSpace(ip))
                    return string.IsNullOrWhiteSpace(country) ? ip : $"{ip} ({country})";
                if (!string.IsNullOrWhiteSpace(org))
                    return org;
            }
            catch { }
        }

        var firstLine = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? body;
        return firstLine.Length > 34 ? firstLine[..34] + "..." : firstLine;
    }

    public static string ExtractChildValue(string stdout)
    {
        var idx = stdout.LastIndexOf('|');
        if (idx >= 0 && idx + 1 < stdout.Length)
        {
            var val = stdout[(idx + 1)..].Trim();
            return val.Length > 32 ? val[..32] + "..." : val;
        }
        return stdout.Length > 32 ? stdout[..32] + "..." : stdout;
    }

    public static string ShortError(Exception ex)
    {
        if (ex is OperationCanceledException or TaskCanceledException) return "Timeout / Blocked";
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        var msg = inner.Message;
        return msg.Length > 34 ? msg[..34] + "..." : msg;
    }

    public static byte[] BuildDnsAQuery(string domain, out ushort txId)
    {
        txId = (ushort)Random.Shared.Next(1, 65535);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        ms.Write([0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

        foreach (var label in domain.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00);
        ms.Write([0x00, 0x01, 0x00, 0x01]);
        return ms.ToArray();
    }

    public static List<string> ParseDnsAResponse(byte[] data, ushort expectedTxId)
    {
        var results = new List<string>();
        if (data.Length < 12) return results;
        var txId = (ushort)((data[0] << 8) | data[1]);
        if (txId != expectedTxId) return results;

        var qdCount = (data[4] << 8) | data[5];
        var anCount = (data[6] << 8) | data[7];
        var pos = 12;

        for (var i = 0; i < qdCount && pos < data.Length; i++)
        {
            pos = SkipDnsName(data, pos);
            pos += 4;
        }

        for (var i = 0; i < anCount && pos + 12 <= data.Length; i++)
        {
            pos = SkipDnsName(data, pos);
            if (pos + 10 > data.Length) break;
            var type = (data[pos] << 8) | data[pos + 1];
            var rdLength = (data[pos + 8] << 8) | data[pos + 9];
            pos += 10;
            if (pos + rdLength > data.Length) break;

            if (type == 1 && rdLength == 4)
            {
                results.Add(new IPAddress(data.AsSpan(pos, 4)).ToString());
            }
            pos += rdLength;
        }
        return results;
    }

    private static int SkipDnsName(byte[] data, int pos)
    {
        while (pos < data.Length)
        {
            var len = data[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0) return pos + 2;
            pos += 1 + len;
        }
        return pos;
    }
}

/// <summary>Exact StrangeVPN dark hacker palette and typography.</summary>
internal static class HackerTheme
{
    public static readonly Color BgWindow = Color.FromArgb(11, 15, 23);        // #0B0F17
    public static readonly Color BgCard = Color.FromArgb(18, 24, 38);          // #121826
    public static readonly Color BgInput = Color.FromArgb(13, 18, 29);         // #0D121D
    public static readonly Color BgButton = Color.FromArgb(26, 36, 56);        // #1A2438
    public static readonly Color BgButtonHover = Color.FromArgb(37, 51, 78);   // #25334E
    public static readonly Color BorderCard = Color.FromArgb(36, 50, 77);      // #24324D
    public static readonly Color TextPrimary = Color.FromArgb(232, 240, 250);  // #E8F0FA
    public static readonly Color TextMuted = Color.FromArgb(142, 160, 186);    // #8EA0BA
    public static readonly Color AccentGreen = Color.FromArgb(0, 229, 155);    // #00E59B
    public static readonly Color AccentGreenBtn = Color.FromArgb(14, 138, 95); // #0E8A5F
    public static readonly Color AccentCyan = Color.FromArgb(56, 189, 248);    // #38BDF8
    public static readonly Color AccentAmber = Color.FromArgb(245, 158, 11);   // #F59E0B
    public static readonly Color AccentRed = Color.FromArgb(220, 38, 38);      // #DC2626
    public static readonly Color AccentRedSoft = Color.FromArgb(248, 113, 113);

    public static readonly Color PillBg = Color.FromArgb(20, 34, 54);
    public static readonly Color PillOkBg = Color.FromArgb(14, 52, 39);
    public static readonly Color PillWarnBg = Color.FromArgb(58, 42, 14);
    public static readonly Color PillFailBg = Color.FromArgb(62, 22, 28);

    public static readonly Font FontUi = new("Segoe UI", 9.5F, FontStyle.Regular);
    public static readonly Font FontUiSemi = new("Segoe UI Semibold", 9.5F, FontStyle.Regular);
    public static readonly Font FontSection = new("Consolas", 9.5F, FontStyle.Bold);
    public static readonly Font FontMono = new("Consolas", 9.5F, FontStyle.Regular);
    public static readonly Font FontMonoBold = new("Consolas", 9.5F, FontStyle.Bold);
    public static readonly Font FontHeroTitle = new("Consolas", 14F, FontStyle.Bold);
    public static readonly Font FontHeroCta = new("Consolas", 11F, FontStyle.Bold);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string? pszSubIdList);

    public static void EnableDarkTitleBar(Form form)
    {
        void Apply()
        {
            if (!form.IsHandleCreated) return;
            try
            {
                var dark = 1;
                _ = DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int));
                var caption = (BgWindow.B << 16) | (BgWindow.G << 8) | BgWindow.R;
                _ = DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
            }
            catch { }
        }
        if (form.IsHandleCreated) Apply();
        else form.HandleCreated += (_, _) => Apply();
    }

    public static void ApplyDarkNativeTheme(Control control, string themeName = "DarkMode_Explorer")
    {
        void Apply()
        {
            if (!control.IsHandleCreated) return;
            try { _ = SetWindowTheme(control.Handle, themeName, null); }
            catch { }
        }
        if (control.IsHandleCreated) Apply();
        else control.HandleCreated += (_, _) => Apply();
    }

    public static Button CreateGhostButton(string text)
    {
        var btn = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = BgButton,
            ForeColor = TextPrimary,
            Font = FontUiSemi,
            Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleCenter,
            UseVisualStyleBackColor = false,
            UseMnemonic = false,
            Margin = new Padding(0)
        };
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = BorderCard;
        btn.FlatAppearance.MouseOverBackColor = BgButtonHover;
        btn.FlatAppearance.MouseDownBackColor = BgCard;
        return btn;
    }

    public static void StyleMainCta(Button btn, Color fill)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.BackColor = fill;
        btn.ForeColor = Color.White;
        btn.UseVisualStyleBackColor = false;
        btn.UseMnemonic = false;
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = ControlPaint.Light(fill, 0.25f);
        btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(fill, 0.12f);
        btn.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(fill, 0.12f);
    }
}

internal sealed class HackerCard : Panel
{
    private Color _borderColor = HackerTheme.BorderCard;

    public HackerCard()
    {
        SetStyle(
            ControlStyles.ResizeRedraw |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.UserPaint,
            true);
        UpdateStyles();
        BackColor = HackerTheme.BgCard;
        ForeColor = HackerTheme.TextPrimary;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor
    {
        get => _borderColor;
        set
        {
            if (_borderColor == value) return;
            _borderColor = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        using var pen = new Pen(_borderColor, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
    }
}

internal sealed class HackerInput : Panel
{
    public TextBox Inner { get; }
    private bool _focused;

    public HackerInput(string initialText, bool readOnly = false, Color? textColor = null)
    {
        SetStyle(
            ControlStyles.ResizeRedraw |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.UserPaint,
            true);
        UpdateStyles();

        BackColor = HackerTheme.BgInput;
        Cursor = Cursors.IBeam;
        Margin = new Padding(0);

        Inner = new TextBox
        {
            Text = initialText,
            ReadOnly = readOnly,
            BorderStyle = BorderStyle.None,
            BackColor = HackerTheme.BgInput,
            ForeColor = textColor ?? HackerTheme.TextPrimary,
            Font = readOnly ? HackerTheme.FontMonoBold : HackerTheme.FontMono,
            TabStop = !readOnly
        };

        Inner.GotFocus += (_, _) => { _focused = true; Invalidate(); };
        Inner.LostFocus += (_, _) => { _focused = false; Invalidate(); };

        Controls.Add(Inner);
        Click += (_, _) => Inner.Focus();
    }

    public string Value => Inner.Text.Trim();

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var padX = Math.Max(6, LogicalToDeviceUnits(10));
        var innerH = Inner.PreferredHeight;
        var y = Math.Max(1, (ClientSize.Height - innerH) / 2);
        Inner.SetBounds(padX, y, Math.Max(16, ClientSize.Width - padX * 2), innerH);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var border = _focused ? HackerTheme.AccentCyan : HackerTheme.BorderCard;
        using var pen = new Pen(border, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
    }
}

internal enum CardState { Idle, Running, Ok, Fail }

internal sealed class ProbeTile : Panel
{
    private readonly Label _title;
    private readonly Label _badge;
    private readonly Label _value;
    private readonly Label _meta;
    private Color _borderColor = HackerTheme.BorderCard;

    public CardState State { get; private set; } = CardState.Idle;

    public ProbeTile(string title)
    {
        SetStyle(
            ControlStyles.ResizeRedraw |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.UserPaint,
            true);
        UpdateStyles();

        BackColor = HackerTheme.BgInput;
        Padding = new Padding(12, 9, 12, 8);
        Margin = new Padding(4);
        Dock = DockStyle.Fill;

        var top = new Panel { Dock = DockStyle.Top, Height = 20, BackColor = Color.Transparent };
        _title = new Label
        {
            Text = title,
            Dock = DockStyle.Left,
            AutoSize = true,
            ForeColor = HackerTheme.TextMuted,
            Font = new Font("Consolas", 8.5F, FontStyle.Bold),
            UseMnemonic = false
        };
        _badge = new Label
        {
            Text = "IDLE",
            Dock = DockStyle.Right,
            AutoSize = true,
            ForeColor = HackerTheme.TextMuted,
            BackColor = HackerTheme.PillBg,
            Padding = new Padding(6, 1, 6, 1),
            Font = new Font("Consolas", 7.5F, FontStyle.Bold),
            UseMnemonic = false
        };
        top.Controls.Add(_title);
        top.Controls.Add(_badge);

        _value = new Label
        {
            Text = "Not run",
            Dock = DockStyle.Fill,
            ForeColor = HackerTheme.TextPrimary,
            Font = HackerTheme.FontMonoBold,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false
        };

        _meta = new Label
        {
            Text = "Waiting for probe",
            Dock = DockStyle.Bottom,
            Height = 18,
            ForeColor = HackerTheme.TextMuted,
            Font = new Font("Consolas", 8F),
            AutoEllipsis = true,
            UseMnemonic = false
        };

        Controls.Add(_value);
        Controls.Add(_meta);
        Controls.Add(top);
    }

    public void SetState(CardState state, string value, string meta)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetState(state, value, meta));
            return;
        }

        State = state;
        _value.Text = value;
        _meta.Text = meta;

        switch (state)
        {
            case CardState.Running:
                _borderColor = Color.FromArgb(165, 112, 20);
                _badge.Text = "WAIT";
                _badge.BackColor = HackerTheme.PillWarnBg;
                _badge.ForeColor = HackerTheme.AccentAmber;
                _value.ForeColor = Color.FromArgb(254, 240, 138);
                break;
            case CardState.Ok:
                _borderColor = Color.FromArgb(24, 155, 110);
                _badge.Text = "OK";
                _badge.BackColor = HackerTheme.PillOkBg;
                _badge.ForeColor = HackerTheme.AccentGreen;
                _value.ForeColor = HackerTheme.AccentGreen;
                break;
            case CardState.Fail:
                _borderColor = Color.FromArgb(155, 42, 48);
                _badge.Text = "FAIL";
                _badge.BackColor = HackerTheme.PillFailBg;
                _badge.ForeColor = HackerTheme.AccentRedSoft;
                _value.ForeColor = HackerTheme.AccentRedSoft;
                break;
            default:
                _borderColor = HackerTheme.BorderCard;
                _badge.Text = "IDLE";
                _badge.BackColor = HackerTheme.PillBg;
                _badge.ForeColor = HackerTheme.TextMuted;
                _value.ForeColor = HackerTheme.TextPrimary;
                break;
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        using var pen = new Pen(_borderColor, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
    }
}

internal sealed class MainForm : Form
{
    private readonly string _exePath;

    // Hero card controls (SVPN style)
    private readonly HackerCard _heroCard = new();
    private readonly Label _statusDot = new();
    private readonly Label _statusHeadline = new();
    private readonly Label _statusMeta = new();
    private readonly Button _ctaRunAll = new();

    // Telemetry summary pill & tiles
    private readonly Label _telemetryBadge = new();
    private readonly ProbeTile _tileHttp = new("HTTP / EXTERNAL IP");
    private readonly ProbeTile _tileSysDns = new("DNS (SYSTEM OS)");
    private readonly ProbeTile _tileUdpDns = new("DNS (RAW UDP:53)");
    private readonly ProbeTile _tileQuic = new("QUIC / HTTP3 (UDP:443)");
    private readonly ProbeTile _tileTcp = new("TCP + TLS");
    private readonly ProbeTile _tileChild = new("CHILD PROCESS");
    private readonly ProbeTile[] _allTiles;

    // Inputs
    private readonly HackerInput _inputUrl = new("https://api.ipify.org/");
    private readonly HackerInput _inputDomain = new("google.com");
    private readonly HackerInput _inputDnsServer = new("1.1.1.1");
    private readonly HackerInput _inputQuicUrl = new("https://cloudflare-quic.com/");
    private readonly HackerInput _inputTcpTarget = new("1.1.1.1:443");
    private readonly CheckBox _chkBypassSystemProxy = new()
    {
        Text = "Bypass system proxy (raw socket for AppRoute)",
        Checked = true,
        AutoSize = true,
        ForeColor = HackerTheme.TextPrimary,
        BackColor = Color.Transparent,
        Font = HackerTheme.FontUi,
        UseMnemonic = false
    };

    // Output console & footer
    private readonly RichTextBox _txtOutput = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BorderStyle = BorderStyle.None,
        Font = HackerTheme.FontMono,
        BackColor = HackerTheme.BgInput,
        ForeColor = HackerTheme.TextPrimary,
        WordWrap = true
    };
    private readonly Label _footerStatus = new()
    {
        Text = "Ready",
        AutoSize = true,
        ForeColor = HackerTheme.TextMuted,
        Font = HackerTheme.FontMono,
        UseMnemonic = false
    };

    private CancellationTokenSource? _activeCts;
    private bool _isRunning;

    public MainForm()
    {
        _exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "unknown";
        _allTiles = [_tileHttp, _tileSysDns, _tileUdpDns, _tileQuic, _tileTcp, _tileChild];

        Text = "AppRoute // Test Bench";
        StartPosition = FormStartPosition.CenterScreen;
        Font = HackerTheme.FontUi;
        BackColor = HackerTheme.BgWindow;
        ForeColor = HackerTheme.TextPrimary;
        DoubleBuffered = true;

        try
        {
            if (File.Exists(_exePath))
                Icon = Icon.ExtractAssociatedIcon(_exePath);
        }
        catch { }

        HackerTheme.EnableDarkTitleBar(this);
        HackerTheme.ApplyDarkNativeTheme(_txtOutput);

        BuildLayout();
        ApplyInitialScaledSize();
        UpdateHeroState("Ready", null);

        AppendLog("READY", $"AppRoute Test Bench initialized (PID={Environment.ProcessId})",
            "Add this executable in AppRoute -> Applications, then press RUN ALL or any individual probe.",
            HackerTheme.AccentCyan);
    }

    private void ApplyInitialScaledSize()
    {
        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        var targetW = Math.Min(LogicalToDeviceUnits(1060), (int)(workArea.Width * 0.92));
        var targetH = Math.Min(LogicalToDeviceUnits(860), (int)(workArea.Height * 0.92));
        var minW = Math.Min(LogicalToDeviceUnits(920), targetW);
        var minH = Math.Min(LogicalToDeviceUnits(720), targetH);
        MinimumSize = new Size(minW, minH);
        ClientSize = new Size(targetW, targetH);
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(
                LogicalToDeviceUnits(20),
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(20),
                LogicalToDeviceUnits(14)),
            BackColor = HackerTheme.BgWindow
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 0: Hero card
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 1: Telemetry card
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 2: Targets & probes card
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 3: Live output card
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 4: Pinned footer bar
        Controls.Add(root);

        root.Controls.Add(BuildHeroCard(), 0, 0);
        root.Controls.Add(BuildTelemetryCard(), 0, 1);
        root.Controls.Add(BuildProbesCard(), 0, 2);
        root.Controls.Add(BuildOutputCard(), 0, 3);
        root.Controls.Add(BuildFooterBar(), 0, 4);
    }

    private Control BuildHeroCard()
    {
        _heroCard.Dock = DockStyle.Top;
        _heroCard.AutoSize = true;
        _heroCard.Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(12));
        _heroCard.Padding = new Padding(
            LogicalToDeviceUnits(18),
            LogicalToDeviceUnits(14),
            LogicalToDeviceUnits(18),
            LogicalToDeviceUnits(14));

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 2,
            AutoSize = true,
            BackColor = Color.Transparent
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(164)));

        _statusDot.Text = "●";
        _statusDot.Font = new Font("Segoe UI", 15F, FontStyle.Bold);
        _statusDot.AutoSize = true;
        _statusDot.UseMnemonic = false;
        _statusDot.Margin = new Padding(0, 1, LogicalToDeviceUnits(10), 0);
        _statusDot.ForeColor = HackerTheme.TextMuted;
        grid.Controls.Add(_statusDot, 0, 0);

        _statusHeadline.Text = "Ready";
        _statusHeadline.Font = HackerTheme.FontHeroTitle;
        _statusHeadline.AutoSize = true;
        _statusHeadline.UseMnemonic = false;
        _statusHeadline.ForeColor = HackerTheme.TextPrimary;
        _statusHeadline.Margin = new Padding(0, 1, LogicalToDeviceUnits(12), 0);
        grid.Controls.Add(_statusHeadline, 1, 0);

        _statusMeta.Font = HackerTheme.FontMono;
        _statusMeta.ForeColor = HackerTheme.TextMuted;
        _statusMeta.AutoSize = true;
        _statusMeta.UseMnemonic = false;
        _statusMeta.Margin = new Padding(0, LogicalToDeviceUnits(4), LogicalToDeviceUnits(12), 0);
        grid.Controls.Add(_statusMeta, 1, 1);

        _ctaRunAll.Text = "RUN ALL";
        _ctaRunAll.Dock = DockStyle.Fill;
        _ctaRunAll.MinimumSize = new Size(0, LogicalToDeviceUnits(46));
        _ctaRunAll.Font = HackerTheme.FontHeroCta;
        _ctaRunAll.Cursor = Cursors.Hand;
        HackerTheme.StyleMainCta(_ctaRunAll, HackerTheme.AccentGreenBtn);
        _ctaRunAll.Click += async (_, _) =>
        {
            if (_isRunning)
            {
                _activeCts?.Cancel();
            }
            else
            {
                await RunAllAsync();
            }
        };
        grid.Controls.Add(_ctaRunAll, 2, 0);
        grid.SetRowSpan(_ctaRunAll, 2);

        _heroCard.Controls.Add(grid);
        return _heroCard;
    }

    private Control BuildTelemetryCard()
    {
        var card = new HackerCard
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(12)),
            Padding = new Padding(
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(12),
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(12))
        };

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            BackColor = Color.Transparent
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(8)),
            BackColor = Color.Transparent
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        header.Controls.Add(CreateSectionHeader("// PROBE TELEMETRY"), 0, 0);

        _telemetryBadge.Text = "6 PROBES · IDLE";
        _telemetryBadge.Font = new Font("Consolas", 8.5F, FontStyle.Bold);
        _telemetryBadge.ForeColor = HackerTheme.AccentCyan;
        _telemetryBadge.BackColor = HackerTheme.PillBg;
        _telemetryBadge.Padding = new Padding(8, 2, 8, 2);
        _telemetryBadge.AutoSize = true;
        _telemetryBadge.UseMnemonic = false;
        _telemetryBadge.Anchor = AnchorStyles.Right;
        header.Controls.Add(_telemetryBadge, 1, 0);
        stack.Controls.Add(header, 0, 0);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 2,
            AutoSize = true,
            Margin = new Padding(-4, 0, -4, 0),
            BackColor = Color.Transparent
        };
        for (var c = 0; c < 3; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
        var tileH = LogicalToDeviceUnits(96);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, tileH));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, tileH));

        grid.Controls.Add(_tileHttp, 0, 0);
        grid.Controls.Add(_tileSysDns, 1, 0);
        grid.Controls.Add(_tileUdpDns, 2, 0);
        grid.Controls.Add(_tileQuic, 0, 1);
        grid.Controls.Add(_tileTcp, 1, 1);
        grid.Controls.Add(_tileChild, 2, 1);

        stack.Controls.Add(grid, 0, 1);
        card.Controls.Add(stack);
        return card;
    }

    private Control BuildProbesCard()
    {
        var card = new HackerCard
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(12)),
            Padding = new Padding(
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(12),
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(12))
        };

        var controlH = LogicalToDeviceUnits(34);
        var rowH = LogicalToDeviceUnits(42);
        var rowPadV = (rowH - controlH) / 2;
        var labelW = LogicalToDeviceUnits(118);
        var btnW = LogicalToDeviceUnits(154);
        var gapX = LogicalToDeviceUnits(8);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 7,
            AutoSize = true,
            BackColor = Color.Transparent
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, labelW));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, btnW + gapX));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, btnW));

        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));                     // Row 0: Header
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));               // Row 1: Target EXE
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));               // Row 2: HTTP
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));               // Row 3: DNS
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));               // Row 4: QUIC / IPv6
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));               // Row 5: TCP / Child
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(30))); // Row 6: Socket option

        // Row 0: Section header
        var headerLbl = CreateSectionHeader("// TARGETS & PROBES");
        headerLbl.Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(8));
        grid.Controls.Add(headerLbl, 0, 0);
        grid.SetColumnSpan(headerLbl, 4);

        // Row 1: Target EXE
        var inputExe = new HackerInput(_exePath, readOnly: true, textColor: HackerTheme.AccentGreen)
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, rowPadV, gapX, rowPadV)
        };
        var btnCopyPath = HackerTheme.CreateGhostButton("Copy Path");
        btnCopyPath.Dock = DockStyle.Fill;
        btnCopyPath.Margin = new Padding(0, rowPadV, gapX, rowPadV);
        btnCopyPath.Click += (_, _) =>
        {
            Clipboard.SetText(_exePath);
            AppendLog("INFO", "Target EXE path copied to clipboard", _exePath, HackerTheme.AccentCyan);
            _footerStatus.Text = "Copied EXE path";
        };

        var btnOpenFolder = HackerTheme.CreateGhostButton("Open Folder");
        btnOpenFolder.Dock = DockStyle.Fill;
        btnOpenFolder.Margin = new Padding(0, rowPadV, 0, rowPadV);
        btnOpenFolder.Click += (_, _) =>
        {
            try
            {
                Process.Start("explorer.exe", $"/select,\"{_exePath}\"");
            }
            catch { }
        };

        grid.Controls.Add(CreateFieldLabel("Target EXE"), 0, 1);
        grid.Controls.Add(inputExe, 1, 1);
        grid.Controls.Add(btnCopyPath, 2, 1);
        grid.Controls.Add(btnOpenFolder, 3, 1);

        // Row 2: HTTP URL
        _inputUrl.Dock = DockStyle.Fill;
        _inputUrl.Margin = new Padding(0, rowPadV, gapX, rowPadV);
        grid.Controls.Add(CreateFieldLabel("HTTP URL"), 0, 2);
        grid.Controls.Add(_inputUrl, 1, 2);
        grid.Controls.Add(MakeProbeBtn("Fetch URL", rowPadV, gapX, () => RunHttpAsync(_inputUrl.Value)), 2, 2);
        grid.Controls.Add(MakeProbeBtn("ipinfo.io (Geo)", rowPadV, 0, () => RunHttpAsync("https://ipinfo.io/json")), 3, 2);

        // Row 3: DNS Domain + UDP DNS
        var dnsRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 0, gapX, 0),
            BackColor = Color.Transparent
        };
        dnsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dnsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(74)));
        dnsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(128)));
        dnsRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _inputDomain.Dock = DockStyle.Fill;
        _inputDomain.Margin = new Padding(0, rowPadV, gapX, rowPadV);
        var lblUdp = CreateFieldLabel("UDP DNS");
        lblUdp.TextAlign = ContentAlignment.MiddleRight;
        lblUdp.Padding = new Padding(0, 0, LogicalToDeviceUnits(6), 0);
        _inputDnsServer.Dock = DockStyle.Fill;
        _inputDnsServer.Margin = new Padding(0, rowPadV, 0, rowPadV);

        dnsRow.Controls.Add(_inputDomain, 0, 0);
        dnsRow.Controls.Add(lblUdp, 1, 0);
        dnsRow.Controls.Add(_inputDnsServer, 2, 0);

        grid.Controls.Add(CreateFieldLabel("DNS Domain"), 0, 3);
        grid.Controls.Add(dnsRow, 1, 3);
        grid.Controls.Add(MakeProbeBtn("System OS DNS", rowPadV, gapX, () => RunSystemDnsAsync(_inputDomain.Value)), 2, 3);
        grid.Controls.Add(MakeProbeBtn("Raw UDP:53 DNS", rowPadV, 0, () => RunRawUdpDnsAsync(_inputDomain.Value, _inputDnsServer.Value)), 3, 3);

        // Row 4: QUIC & IPv6
        _inputQuicUrl.Dock = DockStyle.Fill;
        _inputQuicUrl.Margin = new Padding(0, rowPadV, gapX, rowPadV);
        grid.Controls.Add(CreateFieldLabel("QUIC / HTTP3"), 0, 4);
        grid.Controls.Add(_inputQuicUrl, 1, 4);
        grid.Controls.Add(MakeProbeBtn("Test QUIC", rowPadV, gapX, () => RunQuicAsync(_inputQuicUrl.Value)), 2, 4);
        grid.Controls.Add(MakeProbeBtn("Test IPv6", rowPadV, 0, () => RunHttpAsync("https://api6.ipify.org/")), 3, 4);

        // Row 5: TCP & Child Process
        _inputTcpTarget.Dock = DockStyle.Fill;
        _inputTcpTarget.Margin = new Padding(0, rowPadV, gapX, rowPadV);
        grid.Controls.Add(CreateFieldLabel("TCP Host:Port"), 0, 5);
        grid.Controls.Add(_inputTcpTarget, 1, 5);
        grid.Controls.Add(MakeProbeBtn("Test TCP + TLS", rowPadV, gapX, () => RunTcpTlsAsync(_inputTcpTarget.Value)), 2, 5);
        grid.Controls.Add(MakeProbeBtn("Child Process", rowPadV, 0, () => RunChildProcessAsync(_inputUrl.Value)), 3, 5);

        // Row 6: Socket mode toggle
        grid.Controls.Add(CreateFieldLabel("Socket"), 0, 6);
        _chkBypassSystemProxy.Anchor = AnchorStyles.Left;
        _chkBypassSystemProxy.Margin = new Padding(0, LogicalToDeviceUnits(4), 0, 0);
        _chkBypassSystemProxy.CheckedChanged += (_, _) => UpdateHeroMeta();
        grid.Controls.Add(_chkBypassSystemProxy, 1, 6);
        grid.SetColumnSpan(_chkBypassSystemProxy, 3);

        card.Controls.Add(grid);
        return card;
    }

    private Control BuildOutputCard()
    {
        var card = new HackerCard
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(12)),
            Padding = new Padding(
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(10),
                LogicalToDeviceUnits(16),
                LogicalToDeviceUnits(12))
        };

        var header = CreateSectionHeader("// LIVE OUTPUT");
        header.Dock = DockStyle.Top;
        header.Height = LogicalToDeviceUnits(24);

        var consoleFrame = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HackerTheme.BgInput,
            Padding = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(6), LogicalToDeviceUnits(8), LogicalToDeviceUnits(6))
        };
        consoleFrame.Controls.Add(_txtOutput);

        card.Controls.Add(consoleFrame);
        card.Controls.Add(header);
        return card;
    }

    private Control BuildFooterBar()
    {
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            BackColor = HackerTheme.BgWindow,
            Margin = new Padding(0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftBtns = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };

        var btnH = LogicalToDeviceUnits(34);
        var btnClear = HackerTheme.CreateGhostButton("Clear");
        btnClear.Size = new Size(LogicalToDeviceUnits(92), btnH);
        btnClear.Margin = new Padding(0, 0, LogicalToDeviceUnits(8), 0);
        btnClear.Click += (_, _) =>
        {
            _txtOutput.Clear();
            foreach (var tile in _allTiles)
                tile.SetState(CardState.Idle, "Not run", "Waiting for probe");
            UpdateHeroState("Ready", null);
            _footerStatus.Text = "Cleared";
        };

        var btnCopyLog = HackerTheme.CreateGhostButton("Copy Log");
        btnCopyLog.Size = new Size(LogicalToDeviceUnits(102), btnH);
        btnCopyLog.Margin = new Padding(0, 0, LogicalToDeviceUnits(12), 0);
        btnCopyLog.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_txtOutput.Text))
            {
                Clipboard.SetText(_txtOutput.Text);
                _footerStatus.Text = "Log copied to clipboard";
            }
        };

        leftBtns.Controls.Add(btnClear);
        leftBtns.Controls.Add(btnCopyLog);
        footer.Controls.Add(leftBtns, 0, 0);

        _footerStatus.Anchor = AnchorStyles.Left;
        _footerStatus.Margin = new Padding(LogicalToDeviceUnits(4), LogicalToDeviceUnits(8), 0, 0);
        footer.Controls.Add(_footerStatus, 1, 0);

        var version = new Label
        {
            Text = "AppRoute Test Bench · Net10",
            Font = HackerTheme.FontMono,
            ForeColor = HackerTheme.TextMuted,
            AutoSize = true,
            UseMnemonic = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(LogicalToDeviceUnits(12), LogicalToDeviceUnits(8), 0, 0)
        };
        footer.Controls.Add(version, 2, 0);

        return footer;
    }

    private static Label CreateSectionHeader(string text) => new()
    {
        Text = text,
        Font = HackerTheme.FontSection,
        ForeColor = HackerTheme.AccentCyan,
        AutoSize = true,
        UseMnemonic = false,
        Margin = new Padding(0)
    };

    private static Label CreateFieldLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = HackerTheme.TextMuted,
        Font = HackerTheme.FontUi,
        Margin = new Padding(0),
        UseMnemonic = false
    };

    private Button MakeProbeBtn(string text, int padV, int padRight, Func<Task> action)
    {
        var btn = HackerTheme.CreateGhostButton(text);
        btn.Dock = DockStyle.Fill;
        btn.Margin = new Padding(0, padV, padRight, padV);
        btn.Click += async (_, _) => await ExecuteSingleAsync(text, action);
        return btn;
    }

    private void UpdateHeroMeta()
    {
        var mode = _chkBypassSystemProxy.Checked ? "Raw Socket (Bypass System Proxy)" : "System Proxy Enabled";
        _statusMeta.Text = $"PID {Environment.ProcessId}  |  {Path.GetFileName(_exePath)}  |  {mode}";
    }

    private void UpdateHeroState(string headline, bool? isRunningOverride)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateHeroState(headline, isRunningOverride));
            return;
        }

        if (isRunningOverride.HasValue)
            _isRunning = isRunningOverride.Value;

        var okCount = _allTiles.Count(t => t.State == CardState.Ok);
        var failCount = _allTiles.Count(t => t.State == CardState.Fail);
        var runCount = _allTiles.Count(t => t.State == CardState.Running);
        var totalDone = okCount + failCount;

        _statusHeadline.Text = headline;
        UpdateHeroMeta();

        if (_isRunning || runCount > 0)
        {
            _statusDot.ForeColor = HackerTheme.AccentAmber;
            _statusHeadline.ForeColor = HackerTheme.AccentAmber;
            _heroCard.BorderColor = Color.FromArgb(165, 112, 20);
            _ctaRunAll.Text = "CANCEL";
            HackerTheme.StyleMainCta(_ctaRunAll, HackerTheme.AccentAmber);

            _telemetryBadge.Text = $"RUNNING · {okCount} OK / {failCount} FAIL";
            _telemetryBadge.BackColor = HackerTheme.PillWarnBg;
            _telemetryBadge.ForeColor = HackerTheme.AccentAmber;
        }
        else if (totalDone == 0)
        {
            _statusDot.ForeColor = HackerTheme.TextMuted;
            _statusHeadline.ForeColor = HackerTheme.TextPrimary;
            _heroCard.BorderColor = HackerTheme.BorderCard;
            _ctaRunAll.Text = "RUN ALL";
            HackerTheme.StyleMainCta(_ctaRunAll, HackerTheme.AccentGreenBtn);

            _telemetryBadge.Text = "6 PROBES · IDLE";
            _telemetryBadge.BackColor = HackerTheme.PillBg;
            _telemetryBadge.ForeColor = HackerTheme.AccentCyan;
        }
        else if (failCount == 0)
        {
            _statusDot.ForeColor = HackerTheme.AccentGreen;
            _statusHeadline.ForeColor = HackerTheme.AccentGreen;
            _heroCard.BorderColor = Color.FromArgb(24, 155, 110);
            _ctaRunAll.Text = "RUN ALL";
            HackerTheme.StyleMainCta(_ctaRunAll, HackerTheme.AccentGreenBtn);

            _telemetryBadge.Text = $"{okCount} / {_allTiles.Length} PASSED";
            _telemetryBadge.BackColor = HackerTheme.PillOkBg;
            _telemetryBadge.ForeColor = HackerTheme.AccentGreen;
        }
        else
        {
            _statusDot.ForeColor = HackerTheme.AccentRedSoft;
            _statusHeadline.ForeColor = HackerTheme.AccentRedSoft;
            _heroCard.BorderColor = Color.FromArgb(155, 42, 48);
            _ctaRunAll.Text = "RUN ALL";
            HackerTheme.StyleMainCta(_ctaRunAll, HackerTheme.AccentGreenBtn);

            _telemetryBadge.Text = $"{okCount} OK · {failCount} FAILED";
            _telemetryBadge.BackColor = HackerTheme.PillFailBg;
            _telemetryBadge.ForeColor = HackerTheme.AccentRedSoft;
        }
    }

    private async Task ExecuteSingleAsync(string title, Func<Task> action)
    {
        await ExecuteSafeAsync(title, action, standalone: true);
    }

    private async Task ExecuteSafeAsync(string title, Func<Task> action, bool standalone)
    {
        if (standalone)
        {
            _activeCts?.Cancel();
            _activeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            UpdateHeroState($"Running {title}...", true);
        }
        else
        {
            _activeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            UpdateHeroState($"Suite: {title}...", true);
        }

        _footerStatus.Text = $"Running: {title}...";
        try
        {
            await action();
            _footerStatus.Text = $"Completed: {title}";
        }
        catch (OperationCanceledException)
        {
            AppendLog("TIMEOUT", title, "Operation canceled or timed out (traffic may be blocked by AppRoute or unreachable).", HackerTheme.AccentAmber);
            _footerStatus.Text = $"Timed out: {title}";
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", title, FormatException(ex), HackerTheme.AccentRedSoft);
            _footerStatus.Text = $"Failed: {title}";
        }
        finally
        {
            if (standalone)
            {
                var ok = _allTiles.Count(t => t.State == CardState.Ok);
                var fail = _allTiles.Count(t => t.State == CardState.Fail);
                var summary = fail == 0 ? $"Probe OK ({ok}/{_allTiles.Length})" : $"{ok} Passed · {fail} Failed";
                UpdateHeroState(summary, false);
            }
        }
    }

    private SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = !_chkBypassSystemProxy.Checked,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.Zero
    };

    private async Task RunHttpAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _tileHttp.SetState(CardState.Running, "Fetching...", url);

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = CreateHandler();
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppRouteTestApp/1.0");

            using var resp = await client.GetAsync(url, ct);
            var rawBody = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            sw.Stop();

            var summary = ExtractHttpSummary(rawBody);
            var prettyBody = TryPrettyJson(rawBody);
            if (prettyBody.Length > 1500) prettyBody = prettyBody[..1500] + "\n... [truncated]";

            _tileHttp.SetState(
                resp.IsSuccessStatusCode ? CardState.Ok : CardState.Fail,
                summary,
                $"HTTP {(int)resp.StatusCode} (HTTP/{resp.Version}) | {sw.ElapsedMilliseconds} ms");

            AppendLog(
                resp.IsSuccessStatusCode ? "HTTP OK" : "HTTP ERR",
                $"GET {url} -> HTTP {(int)resp.StatusCode} (HTTP/{resp.Version}) in {sw.ElapsedMilliseconds} ms",
                prettyBody,
                resp.IsSuccessStatusCode ? HackerTheme.AccentGreen : HackerTheme.AccentRedSoft);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileHttp.SetState(CardState.Fail, ShortError(ex), $"{sw.ElapsedMilliseconds} ms | {url}");
            throw;
        }
    }

    private async Task RunSystemDnsAsync(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return;
        _tileSysDns.SetState(CardState.Running, "Resolving...", domain);

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(domain, ct);
            sw.Stop();

            var first = addresses.FirstOrDefault()?.ToString() ?? "empty";
            var details = string.Join("\n", addresses.Select(a => $"  - {a,-39} ({a.AddressFamily})"));

            _tileSysDns.SetState(CardState.Ok, first, $"{addresses.Length} addresses | {sw.ElapsedMilliseconds} ms");
            AppendLog("DNS-OS OK", $"System DNS: {domain} ({sw.ElapsedMilliseconds} ms)", details, HackerTheme.AccentGreen);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileSysDns.SetState(CardState.Fail, ShortError(ex), $"{sw.ElapsedMilliseconds} ms | {domain}");
            throw;
        }
    }

    private async Task RunRawUdpDnsAsync(string domain, string dnsServer)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(dnsServer)) return;
        _tileUdpDns.SetState(CardState.Running, "UDP:53...", $"{domain} @ {dnsServer}");

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            var query = BuildDnsAQuery(domain, out var txId);
            using var udp = new UdpClient();
            udp.Connect(dnsServer, 53);
            await udp.SendAsync(query, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await udp.ReceiveAsync(timeoutCts.Token);
            sw.Stop();

            var ips = ParseDnsAResponse(result.Buffer, txId);
            var first = ips.FirstOrDefault() ?? $"{result.Buffer.Length} bytes";
            var details = ips.Count > 0
                ? string.Join("\n", ips.Select(ip => $"  - A {ip}"))
                : $"  Response received ({result.Buffer.Length} bytes), no A records parsed";

            _tileUdpDns.SetState(CardState.Ok, first, $"via {dnsServer}:53 | {sw.ElapsedMilliseconds} ms");
            AppendLog("DNS-UDP OK", $"Raw UDP:53 {domain} -> {dnsServer}:53 ({sw.ElapsedMilliseconds} ms)", details, HackerTheme.AccentGreen);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileUdpDns.SetState(CardState.Fail, ShortError(ex), $"via {dnsServer}:53 | {sw.ElapsedMilliseconds} ms");
            throw;
        }
    }

    private async Task RunQuicAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _tileQuic.SetState(CardState.Running, "HTTP/3...", url);

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = CreateHandler();
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 AppRouteTestApp-QUIC/1.0");

            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };

            using var resp = await client.SendAsync(req, ct);
            var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            sw.Stop();

            var snippet = body.Length > 400 ? body[..400] + "..." : body;
            _tileQuic.SetState(CardState.Ok, $"HTTP/{resp.Version} {(int)resp.StatusCode}", $"{sw.ElapsedMilliseconds} ms | UDP:443 reachable");
            AppendLog("QUIC OK", $"HTTP/3 (QUIC) {url} -> {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)", snippet, HackerTheme.AccentGreen);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileQuic.SetState(CardState.Fail, ShortError(ex), $"{sw.ElapsedMilliseconds} ms | QUIC blocked or unavailable");
            throw;
        }
    }

    private async Task RunTcpTlsAsync(string target)
    {
        var parts = target.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port) || port is < 1 or > 65535)
        {
            AppendLog("WARN", "TCP + TLS", "Enter target in host:port format (for example, 1.1.1.1:443).", HackerTheme.AccentAmber);
            return;
        }

        var host = parts[0];
        _tileTcp.SetState(CardState.Running, "Connecting...", target);

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, ct);
            var connectMs = sw.ElapsedMilliseconds;
            var localEp = tcp.Client.LocalEndPoint;
            var remoteEp = tcp.Client.RemoteEndPoint;

            var tlsLine = "TLS: skipped (port != 443)";
            var cardHeadline = $"TCP OK ({connectMs} ms)";
            if (port == 443)
            {
                using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
                tlsLine = $"TLS: {ssl.SslProtocol} | Cert: {ssl.RemoteCertificate?.Subject}";
                cardHeadline = $"{ssl.SslProtocol} OK";
            }

            sw.Stop();
            _tileTcp.SetState(CardState.Ok, cardHeadline, $"{remoteEp} | {sw.ElapsedMilliseconds} ms");
            AppendLog("TCP OK", $"TCP+TLS {host}:{port} ({sw.ElapsedMilliseconds} ms)",
                $"  Local:  {localEp}\n  Remote: {remoteEp}\n  {tlsLine}",
                HackerTheme.AccentGreen);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileTcp.SetState(CardState.Fail, ShortError(ex), $"{target} | {sw.ElapsedMilliseconds} ms");
            throw;
        }
    }

    private async Task RunChildProcessAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(_exePath)) return;
        _tileChild.SetState(CardState.Running, "Spawning...", url);

        var ct = _activeCts?.Token ?? CancellationToken.None;
        var sw = Stopwatch.StartNew();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--child-fetch");
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child process.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            sw.Stop();

            var ok = proc.ExitCode == 0;
            var full = string.Join("\n", new[] { stdout, stderr }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var shortVal = ok ? ExtractChildValue(stdout) : $"ExitCode={proc.ExitCode}";

            _tileChild.SetState(ok ? CardState.Ok : CardState.Fail, shortVal, $"child process | {sw.ElapsedMilliseconds} ms");
            AppendLog(ok ? "CHILD OK" : "CHILD ERR",
                $"Child process -> {url} ({sw.ElapsedMilliseconds} ms)",
                full,
                ok ? HackerTheme.AccentGreen : HackerTheme.AccentRedSoft);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _tileChild.SetState(CardState.Fail, ShortError(ex), $"{sw.ElapsedMilliseconds} ms");
            throw;
        }
    }

    private async Task RunAllAsync()
    {
        _isRunning = true;
        UpdateHeroState("Running full suite...", true);
        AppendLog("SUITE", "Starting full AppRoute test suite", "HTTP -> System DNS -> Raw UDP:53 -> QUIC/HTTP3 -> TCP+TLS -> Child Process", HackerTheme.AccentCyan);

        await ExecuteSafeAsync("HTTP", () => RunHttpAsync(_inputUrl.Value), standalone: false);
        await ExecuteSafeAsync("DNS (System OS)", () => RunSystemDnsAsync(_inputDomain.Value), standalone: false);
        await ExecuteSafeAsync("DNS (Raw UDP:53)", () => RunRawUdpDnsAsync(_inputDomain.Value, _inputDnsServer.Value), standalone: false);
        await ExecuteSafeAsync("QUIC / HTTP3", () => RunQuicAsync(_inputQuicUrl.Value), standalone: false);
        await ExecuteSafeAsync("TCP + TLS", () => RunTcpTlsAsync(_inputTcpTarget.Value), standalone: false);
        await ExecuteSafeAsync("Child Process", () => RunChildProcessAsync(_inputUrl.Value), standalone: false);

        var okCount = _allTiles.Count(t => t.State == CardState.Ok);
        var failCount = _allTiles.Count(t => t.State == CardState.Fail);
        var headline = failCount == 0
            ? $"All {okCount} Probes Passed"
            : $"{okCount} Passed · {failCount} Failed";

        UpdateHeroState(headline, false);
        _footerStatus.Text = $"Suite complete: {okCount} passed, {failCount} failed";
        AppendLog("SUITE", $"Test suite completed ({okCount}/{_allTiles.Length} passed)", "Review probe telemetry above.", HackerTheme.AccentCyan);
    }

    private void AppendLog(string tag, string header, string body, Color tagColor)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(tag, header, body, tagColor));
            return;
        }

        AppendColored($"[{DateTime.Now:HH:mm:ss.fff}] ", HackerTheme.TextMuted);
        AppendColored($"[{tag}] ", tagColor, FontStyle.Bold);
        AppendColored(header + "\n", HackerTheme.TextPrimary, FontStyle.Bold);

        if (!string.IsNullOrWhiteSpace(body))
        {
            AppendColored(body.TrimEnd() + "\n", HackerTheme.TextMuted);
        }

        AppendColored(new string('-', 78) + "\n", HackerTheme.BorderCard);
        _txtOutput.ScrollToCaret();
    }

    private void AppendColored(string text, Color color, FontStyle style = FontStyle.Regular)
    {
        _txtOutput.SelectionStart = _txtOutput.TextLength;
        _txtOutput.SelectionLength = 0;
        _txtOutput.SelectionColor = color;
        _txtOutput.SelectionFont = new Font("Consolas", 9.5f, style);
        _txtOutput.AppendText(text);
    }

    private static string ExtractHttpSummary(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(empty response)";
        if (body.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var ip = root.TryGetProperty("ip", out var pIp) ? pIp.GetString() : null;
                var country = root.TryGetProperty("country", out var pC) ? pC.GetString() : null;
                var org = root.TryGetProperty("org", out var pO) ? pO.GetString() : null;
                if (!string.IsNullOrWhiteSpace(ip))
                    return string.IsNullOrWhiteSpace(country) ? ip : $"{ip} ({country})";
                if (!string.IsNullOrWhiteSpace(org))
                    return org;
            }
            catch { }
        }

        var firstLine = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? body;
        return firstLine.Length > 34 ? firstLine[..34] + "..." : firstLine;
    }

    private static string ExtractChildValue(string stdout)
    {
        var idx = stdout.LastIndexOf('|');
        if (idx >= 0 && idx + 1 < stdout.Length)
        {
            var val = stdout[(idx + 1)..].Trim();
            return val.Length > 32 ? val[..32] + "..." : val;
        }
        return stdout.Length > 32 ? stdout[..32] + "..." : stdout;
    }

    private static string TryPrettyJson(string text)
    {
        if (!text.StartsWith('{') && !text.StartsWith('[')) return text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return text;
        }
    }

    private static string ShortError(Exception ex)
    {
        if (ex is OperationCanceledException or TaskCanceledException) return "Timeout / Blocked";
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        var msg = inner.Message;
        return msg.Length > 34 ? msg[..34] + "..." : msg;
    }

    private static string FormatException(Exception ex)
    {
        var sb = new StringBuilder();
        var cur = ex;
        var depth = 0;
        while (cur is not null && depth < 5)
        {
            if (depth > 0) sb.Append("\n  -> ");
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        return sb.ToString();
    }

    private static byte[] BuildDnsAQuery(string domain, out ushort txId)
    {
        txId = (ushort)Random.Shared.Next(1, 65535);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        ms.Write([0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

        foreach (var label in domain.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00);
        ms.Write([0x00, 0x01, 0x00, 0x01]);
        return ms.ToArray();
    }

    private static List<string> ParseDnsAResponse(byte[] data, ushort expectedTxId)
    {
        var results = new List<string>();
        if (data.Length < 12) return results;
        var txId = (ushort)((data[0] << 8) | data[1]);
        if (txId != expectedTxId) return results;

        var qdCount = (data[4] << 8) | data[5];
        var anCount = (data[6] << 8) | data[7];
        var pos = 12;

        for (var i = 0; i < qdCount && pos < data.Length; i++)
        {
            pos = SkipDnsName(data, pos);
            pos += 4;
        }

        for (var i = 0; i < anCount && pos + 12 <= data.Length; i++)
        {
            pos = SkipDnsName(data, pos);
            if (pos + 10 > data.Length) break;
            var type = (data[pos] << 8) | data[pos + 1];
            var rdLength = (data[pos + 8] << 8) | data[pos + 9];
            pos += 10;
            if (pos + rdLength > data.Length) break;

            if (type == 1 && rdLength == 4)
            {
                results.Add(new IPAddress(data.AsSpan(pos, 4)).ToString());
            }
            pos += rdLength;
        }
        return results;
    }

    private static int SkipDnsName(byte[] data, int pos)
    {
        while (pos < data.Length)
        {
            var len = data[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0) return pos + 2;
            pos += 1 + len;
        }
        return pos;
    }
}
