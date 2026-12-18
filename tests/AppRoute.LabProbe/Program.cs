using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AppRoute.Dns;

if (args.Length < 2 || !(
    (args[0] == "target" && args.Length is 2 or 4) ||
    ((args[0] is "mock-socks" or "mock-socks-hold" or "mock-socks-forward" or "mock-direct" or "hold-server" or "mock-split-dns") && args.Length == 2) ||
    (args[0] == "mock-doh" && args.Length == 3) ||
    (args[0] == "mock-socks-auth" && args.Length is 4 or 5) ||
    (args[0] == "hold-client" && args.Length == 5) ||
    (args[0] == "udp-listen" && args.Length == 3) ||
    (args[0] == "udp-target" && args.Length == 4) ||
    (args[0] == "spawn-child" && args.Length == 6)))
{
    Console.Error.WriteLine("Usage: mock-socks|mock-socks-hold|mock-socks-forward|mock-direct|hold-server|mock-split-dns <port> | mock-doh <port> <thumbprint> | mock-socks-auth <port> <user> <pass> [count] | target <signal-file> [address port] | hold-client <direct|socks> <address> <port> <ready-file> | udp-listen <v4|v6> <port> | udp-target <signal-file> <address> <port> | spawn-child <exe> <signal> <address> <port> <result-file>");
    return 2;
}

try
{
    if (args[0] == "spawn-child")
    {
        Console.WriteLine($"PARENT_READY pid={Environment.ProcessId}");
        var start = new ProcessStartInfo(args[1])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "target", args[2], args[3], args[4] })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Child process was not created.");
        Console.WriteLine($"CHILD_STARTED pid={child.Id}");
        var outputTask = child.StandardOutput.ReadToEndAsync();
        var errorTask = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        File.WriteAllText(args[5], $"CHILD_PID={child.Id}\n{output}{error}");
        if (child.ExitCode != 0 || !output.Contains("TARGET_PROXIED", StringComparison.Ordinal))
            throw new InvalidDataException("Child did not complete through the proxy.");
        Console.WriteLine("CHILD_PROXIED");
        return 0;
    }
    if (args[0] == "udp-listen")
    {
        var family = args[1] == "v6" ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var bindAddress = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        using var listener = new UdpClient(new IPEndPoint(bindAddress, ushort.Parse(args[2])));
        Console.WriteLine("UDP_READY");
        using var controlTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = await listener.ReceiveAsync(controlTimeout.Token);
        if (Encoding.ASCII.GetString(control.Buffer) != "CONTROL")
            throw new InvalidDataException("UDP control datagram was not received.");
        Console.WriteLine("CONTROL_RECEIVED");
        using var targetTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            var unexpected = await listener.ReceiveAsync(targetTimeout.Token);
            Console.WriteLine($"UDP_LEAK payload={Encoding.ASCII.GetString(unexpected.Buffer)}");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("MANAGED_NONE");
        }
        return 0;
    }
    if (args[0] == "udp-target")
    {
        Console.WriteLine($"UDP_TARGET_READY pid={Environment.ProcessId}");
        var udpDeadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(args[1]) && DateTime.UtcNow < udpDeadline) await Task.Delay(100);
        if (!File.Exists(args[1])) throw new TimeoutException("UDP signal was not received.");
        var destination = IPAddress.Parse(args[2]);
        using var sender = new UdpClient(destination.AddressFamily);
        var bytes = Encoding.ASCII.GetBytes("MANAGED");
        await sender.SendAsync(bytes, new IPEndPoint(destination, ushort.Parse(args[3])));
        Console.WriteLine("UDP_SENT");
        return 0;
    }
    if (args[0] == "mock-direct")
    {
        var port = ushort.Parse(args[1]);
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"DIRECT_READY port={port}");
        using var acceptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            using var accepted = await listener.AcceptTcpClientAsync(acceptTimeout.Token);
            Console.WriteLine("DIRECT_ACCEPT");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("DIRECT_NONE");
        }
        return 0;
    }
    if (args[0] == "hold-server")
    {
        var port = ushort.Parse(args[1]);
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"HOLD_SERVER_READY port={port}");
        using var acceptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = await listener.AcceptTcpClientAsync(acceptTimeout.Token);
        await using var stream = client.GetStream();
        var ping = new byte[5];
        await stream.ReadExactlyAsync(ping, acceptTimeout.Token);
        if (Encoding.ASCII.GetString(ping) != "PING\n")
            throw new InvalidDataException("Unexpected hold-server ping.");
        await stream.WriteAsync(Encoding.ASCII.GetBytes("PONG\n"), acceptTimeout.Token);
        using var holdTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var scratch = new byte[64];
        try
        {
            while (await stream.ReadAsync(scratch, holdTimeout.Token) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        Console.WriteLine("HOLD_SERVER_DONE");
        return 0;
    }
    if (args[0] == "hold-client")
    {
        var mode = args[1];
        var address = IPAddress.Parse(args[2]);
        var port = ushort.Parse(args[3]);
        var readyFile = args[4];
        using var holdSocket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var holdConnectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await holdSocket.ConnectAsync(address, port, holdConnectTimeout.Token);
        if (mode == "direct")
        {
            await holdSocket.SendAsync(Encoding.ASCII.GetBytes("PING\n"), SocketFlags.None, holdConnectTimeout.Token);
        }
        var pong = new byte[5];
        var got = 0;
        while (got < pong.Length)
        {
            var n = await holdSocket.ReceiveAsync(pong.AsMemory(got), SocketFlags.None, holdConnectTimeout.Token);
            if (n == 0) throw new IOException("Server closed before PONG.");
            got += n;
        }
        if (Encoding.ASCII.GetString(pong) != "PONG\n")
            throw new InvalidDataException("Unexpected PONG signature.");

        using var proc = Process.GetCurrentProcess();
        File.WriteAllText(readyFile, $"CONNECTED pid={proc.Id} creation={proc.StartTime.ToFileTimeUtc()}");
        Console.WriteLine($"HOLD_CONNECTED pid={proc.Id}");

        using var waitAbort = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[64];
        try
        {
            while (!waitAbort.IsCancellationRequested)
            {
                var n = await holdSocket.ReceiveAsync(buffer, SocketFlags.None, waitAbort.Token);
                if (n == 0)
                {
                    Console.WriteLine("FLOW_ABORTED detail=EOF");
                    return 0;
                }
            }
            Console.Error.WriteLine("FLOW_SURVIVED");
            return 1;
        }
        catch (OperationCanceledException) when (waitAbort.IsCancellationRequested)
        {
            Console.Error.WriteLine("FLOW_SURVIVED");
            return 1;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            Console.WriteLine($"FLOW_ABORTED detail={ex.GetType().Name}");
            return 0;
        }
    }
    if (args[0] == "mock-socks-forward")
    {
        var port = ushort.Parse(args[1]);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"MOCK_READY port={port} pid={Environment.ProcessId}");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!lifetime.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(lifetime.Token); }
            catch (OperationCanceledException) { break; }
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    try
                    {
                        var greeting = new byte[2];
                        await stream.ReadExactlyAsync(greeting, lifetime.Token);
                        var methods = new byte[greeting[1]];
                        await stream.ReadExactlyAsync(methods, lifetime.Token);
                        await stream.WriteAsync(new byte[] { 5, 0 }, lifetime.Token);

                        var req = new byte[4];
                        await stream.ReadExactlyAsync(req, lifetime.Token);
                        IPAddress targetIp;
                        if (req[3] == 1)
                        {
                            var b = new byte[4];
                            await stream.ReadExactlyAsync(b, lifetime.Token);
                            targetIp = new IPAddress(b);
                        }
                        else if (req[3] == 4)
                        {
                            var b = new byte[16];
                            await stream.ReadExactlyAsync(b, lifetime.Token);
                            targetIp = new IPAddress(b);
                        }
                        else throw new InvalidDataException("Unsupported address type in forwarder.");
                        var portBytes = new byte[2];
                        await stream.ReadExactlyAsync(portBytes, lifetime.Token);
                        var targetPort = (portBytes[0] << 8) | portBytes[1];

                        using var upstream = new TcpClient(targetIp.AddressFamily);
                        await upstream.ConnectAsync(targetIp, targetPort, lifetime.Token);
                        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, lifetime.Token);
                        Console.WriteLine($"MOCK_FORWARD destination={targetIp}:{targetPort}");
                        await using var upStream = upstream.GetStream();
                        var t1 = stream.CopyToAsync(upStream, lifetime.Token);
                        var t2 = upStream.CopyToAsync(stream, lifetime.Token);
                        await Task.WhenAny(t1, t2);
                    }
                    catch { }
                }
            });
        }
        return 0;
    }
    if (args[0] == "mock-doh")
    {
        var port = ushort.Parse(args[1]);
        var thumbprint = args[2];
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        if (found.Count == 0) throw new InvalidOperationException($"Certificate '{thumbprint}' not found in LocalMachine\\My.");
        using var cert = found[0];

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"MOCK_DOH_READY port={port}");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!lifetime.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(lifetime.Token); }
            catch (OperationCanceledException) { break; }
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var raw = client.GetStream())
                using (var tls = new SslStream(raw, leaveInnerStreamOpen: false))
                {
                    try
                    {
                        await tls.AuthenticateAsServerAsync(cert, false, SslProtocols.None, false);
                        var buf = new byte[8192];
                        var total = 0;
                        var headerEnd = -1;
                        while (total < buf.Length)
                        {
                            var n = await tls.ReadAsync(buf.AsMemory(total, buf.Length - total), lifetime.Token);
                            if (n == 0) return;
                            total += n;
                            for (var i = 0; i <= total - 4; i++)
                            {
                                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                                {
                                    headerEnd = i;
                                    break;
                                }
                            }
                            if (headerEnd >= 0) break;
                        }
                        if (headerEnd < 0) return;
                        var headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
                        var contentLen = 0;
                        foreach (var line in headerText.Split("\r\n"))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                contentLen = int.Parse(line.Split(':', 2)[1].Trim(), CultureInfo.InvariantCulture);
                        }
                        var body = new byte[contentLen];
                        var initialLen = Math.Min(contentLen, total - (headerEnd + 4));
                        Buffer.BlockCopy(buf, headerEnd + 4, body, 0, initialLen);
                        if (initialLen < contentLen)
                            await tls.ReadExactlyAsync(body.AsMemory(initialLen, contentLen - initialLen), lifetime.Token);

                        byte[] dnsResp;
                        if (DnsMessageCodec.TryParseQuery(body, out var q))
                        {
                            Console.WriteLine($"MOCK_DOH_QUERY name={q.QName} type={q.QType}");
                            if (q.QName == "public.example" && q.QType == DnsMessageCodec.TypeA)
                                dnsResp = DnsMessageCodec.BuildSimpleResponse(body, DnsMessageCodec.TypeA, IPAddress.Parse("203.0.113.42").GetAddressBytes());
                            else if (q.QName == "large.example" && q.QType == DnsMessageCodec.TypeTxt)
                                dnsResp = DnsMessageCodec.BuildSimpleResponse(body, DnsMessageCodec.TypeTxt, DnsMessageCodec.BuildTxtRdata(new string('A', 650)));
                            else
                                dnsResp = DnsMessageCodec.BuildErrorResponse(body, DnsMessageCodec.RcodeNxDomain);
                        }
                        else
                        {
                            dnsResp = DnsMessageCodec.BuildErrorResponse(body, DnsMessageCodec.RcodeFormErr);
                        }

                        var respHdr = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/dns-message\r\n" +
                            $"Content-Length: {dnsResp.Length}\r\n" +
                            "Connection: close\r\n\r\n");
                        await tls.WriteAsync(respHdr, lifetime.Token);
                        await tls.WriteAsync(dnsResp, lifetime.Token);
                        await tls.FlushAsync(lifetime.Token);
                    }
                    catch { }
                }
            });
        }
        return 0;
    }
    if (args[0] == "mock-split-dns")
    {
        var port = ushort.Parse(args[1]);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        Console.WriteLine($"MOCK_SPLIT_READY port={port}");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!lifetime.IsCancellationRequested)
        {
            UdpReceiveResult req;
            try { req = await udp.ReceiveAsync(lifetime.Token); }
            catch (OperationCanceledException) { break; }
            byte[] resp;
            if (DnsMessageCodec.TryParseQuery(req.Buffer, out var q))
            {
                Console.WriteLine($"MOCK_SPLIT_QUERY name={q.QName} type={q.QType}");
                resp = q.QName == "app.corp.local" && q.QType == DnsMessageCodec.TypeA
                    ? DnsMessageCodec.BuildSimpleResponse(req.Buffer, DnsMessageCodec.TypeA, IPAddress.Parse("10.99.0.5").GetAddressBytes())
                    : DnsMessageCodec.BuildErrorResponse(req.Buffer, DnsMessageCodec.RcodeNxDomain);
            }
            else
            {
                resp = DnsMessageCodec.BuildErrorResponse(req.Buffer, DnsMessageCodec.RcodeFormErr);
            }
            await udp.SendAsync(resp, req.RemoteEndPoint, lifetime.Token);
        }
        return 0;
    }
    if (args[0] == "mock-socks-auth")
    {
        var port = ushort.Parse(args[1]);
        var expectedUser = args[2];
        var expectedPass = args[3];
        var count = args.Length == 5 ? int.Parse(args[4]) : 3;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"MOCK_READY port={port} pid={Environment.ProcessId}");
        using var totalTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        for (var i = 0; i < count; i++)
        {
            using var client = await listener.AcceptTcpClientAsync(totalTimeout.Token);
            await using var stream = client.GetStream();
            var greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, totalTimeout.Token);
            if (greeting[0] != 5 || greeting[1] == 0) throw new InvalidDataException("Invalid SOCKS greeting.");
            var methods = new byte[greeting[1]];
            await stream.ReadExactlyAsync(methods, totalTimeout.Token);
            if (!methods.Contains((byte)2)) throw new InvalidDataException("Username/password auth method (0x02) was not offered.");
            await stream.WriteAsync(new byte[] { 5, 2 }, totalTimeout.Token);

            var authHeader = new byte[2];
            await stream.ReadExactlyAsync(authHeader, totalTimeout.Token);
            if (authHeader[0] != 1 || authHeader[1] == 0) throw new InvalidDataException("Invalid RFC 1929 header.");
            var userBytes = new byte[authHeader[1]];
            await stream.ReadExactlyAsync(userBytes, totalTimeout.Token);
            var passLen = new byte[1];
            await stream.ReadExactlyAsync(passLen, totalTimeout.Token);
            var passBytes = new byte[passLen[0]];
            await stream.ReadExactlyAsync(passBytes, totalTimeout.Token);
            var user = Encoding.UTF8.GetString(userBytes);
            var pass = Encoding.UTF8.GetString(passBytes);
            if (user != expectedUser || pass != expectedPass)
            {
                await stream.WriteAsync(new byte[] { 1, 1 }, totalTimeout.Token);
                throw new InvalidDataException($"Rejected SOCKS credentials for user '{user}'.");
            }
            await stream.WriteAsync(new byte[] { 1, 0 }, totalTimeout.Token);

            var request = new byte[4];
            await stream.ReadExactlyAsync(request, totalTimeout.Token);
            if (request[0] != 5 || request[1] != 1 || request[2] != 0)
                throw new InvalidDataException("Invalid SOCKS CONNECT request.");
            string destination;
            if (request[3] == 1)
            {
                var address = new byte[4];
                await stream.ReadExactlyAsync(address, totalTimeout.Token);
                destination = new IPAddress(address).ToString();
            }
            else if (request[3] == 4)
            {
                var address = new byte[16];
                await stream.ReadExactlyAsync(address, totalTimeout.Token);
                destination = new IPAddress(address).ToString();
            }
            else if (request[3] == 3)
            {
                var dlen = new byte[1];
                await stream.ReadExactlyAsync(dlen, totalTimeout.Token);
                var domain = new byte[dlen[0]];
                await stream.ReadExactlyAsync(domain, totalTimeout.Token);
                destination = Encoding.ASCII.GetString(domain);
            }
            else throw new InvalidDataException("Unexpected SOCKS address type.");
            var portBytes = new byte[2];
            await stream.ReadExactlyAsync(portBytes, totalTimeout.Token);
            var destinationPort = (portBytes[0] << 8) | portBytes[1];
            Console.WriteLine($"MOCK_AUTH_OK destination={destination}:{destinationPort}");
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, totalTimeout.Token);
            try { await stream.WriteAsync(Encoding.ASCII.GetBytes("PROXIED\n"), totalTimeout.Token); }
            catch (IOException) { }
        }
        Console.WriteLine("MOCK_DONE");
        return 0;
    }
    if (args[0] is "mock-socks" or "mock-socks-hold")
    {
        var hold = args[0] == "mock-socks-hold";
        var port = ushort.Parse(args[1]);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"MOCK_READY port={port} pid={Environment.ProcessId}");
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting);
        if (greeting[0] != 5 || greeting[1] == 0) throw new InvalidDataException("Invalid SOCKS greeting.");
        var methods = new byte[greeting[1]];
        await stream.ReadExactlyAsync(methods);
        if (!methods.Contains((byte)0)) throw new InvalidDataException("No no-auth method.");
        await stream.WriteAsync(new byte[] { 5, 0 });
        var request = new byte[4];
        await stream.ReadExactlyAsync(request);
        if (request[0] != 5 || request[1] != 1 || request[2] != 0)
            throw new InvalidDataException("Invalid SOCKS CONNECT request.");
        string destination;
        if (request[3] == 1)
        {
            var address = new byte[4];
            await stream.ReadExactlyAsync(address);
            destination = new IPAddress(address).ToString();
        }
        else if (request[3] == 4)
        {
            var address = new byte[16];
            await stream.ReadExactlyAsync(address);
            destination = new IPAddress(address).ToString();
        }
        else throw new InvalidDataException("Unexpected SOCKS address type.");
        var portBytes = new byte[2];
        await stream.ReadExactlyAsync(portBytes);
        var destinationPort = (portBytes[0] << 8) | portBytes[1];
        Console.WriteLine($"MOCK_CONNECT destination={destination}:{destinationPort}");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 });
        if (hold)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("PONG\n"));
            using var holdTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var scratch = new byte[64];
            try
            {
                while (await stream.ReadAsync(scratch, holdTimeout.Token) > 0) { }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
        else
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("PROXIED\n"));
        }
        Console.WriteLine("MOCK_DONE");
        return 0;
    }

    var signalFile = args[1];
    Console.WriteLine($"TARGET_READY pid={Environment.ProcessId}");
    var deadline = DateTime.UtcNow.AddSeconds(60);
    while (!File.Exists(signalFile) && DateTime.UtcNow < deadline)
        await Task.Delay(100);
    if (!File.Exists(signalFile)) throw new TimeoutException("Configuration signal was not received.");
    var targetAddress = args.Length == 4 ? IPAddress.Parse(args[2]) : IPAddress.Parse("198.51.100.10");
    var targetPort = args.Length == 4 ? int.Parse(args[3]) : 443;
    using var socket = new Socket(targetAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
    using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await socket.ConnectAsync(targetAddress, targetPort, connectTimeout.Token);
    var response = new byte[8];
    var received = 0;
    while (received < response.Length)
    {
        var count = await socket.ReceiveAsync(response.AsMemory(received), SocketFlags.None, connectTimeout.Token);
        if (count == 0) throw new IOException("Proxy closed before the signature was received.");
        received += count;
    }
    if (Encoding.ASCII.GetString(response) != "PROXIED\n")
        throw new InvalidDataException("Unexpected proxy response.");
    Console.WriteLine("TARGET_PROXIED");
    return 0;
}
catch (Exception ex)
{
    var socketError = ex is SocketException socket ? $" socket_error={socket.SocketErrorCode}" : "";
    Console.Error.WriteLine($"PROBE_FAILED {ex.GetType().Name}{socketError}: {ex.Message}");
    return 1;
}
