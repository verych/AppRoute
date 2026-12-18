param([string]$TestRoot = 'C:\AppRoute\Work')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}

$driverStatus = & sc.exe query AppRouteLab
$serviceStatus = & sc.exe query AppRouteLabService
if ($LASTEXITCODE -ne 0 -or -not ($driverStatus | Select-String -Quiet 'RUNNING') -or
    ($serviceStatus | Select-String -Quiet 'RUNNING')) {
    throw 'Driver must be running and laboratory service must be stopped.'
}

$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$runDir = Join-Path $TestRoot ('perf-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$csSource = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

public static class PerfBench
{
    private static void ReadFull(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = s.Read(buf, off, buf.Length - off);
            if (n <= 0) throw new EndOfStreamException("Unexpected EOF");
            off += n;
        }
    }

    public static double MeasureThroughputMbps(int totalBytes)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(() =>
        {
            using (var srv = listener.AcceptTcpClient())
            using (var s = srv.GetStream())
            {
                var buf = new byte[65536];
                long received = 0;
                while (received < totalBytes)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    received += n;
                }
                s.Write(new byte[] { 0x4F, 0x4B }, 0, 2);
            }
        });

        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, port);
            var stream = client.GetStream();
            var chunk = new byte[65536];
            new Random(42).NextBytes(chunk);
            var sw = Stopwatch.StartNew();
            int sent = 0;
            while (sent < totalBytes)
            {
                int toSend = Math.Min(chunk.Length, totalBytes - sent);
                stream.Write(chunk, 0, toSend);
                sent += toSend;
            }
            stream.Flush();
            var ack = new byte[2];
            ReadFull(stream, ack);
            sw.Stop();
            serverTask.GetAwaiter().GetResult();
            listener.Stop();
            return (totalBytes * 8.0 / 1000000.0) / sw.Elapsed.TotalSeconds;
        }
    }

    public static double MeasureSocks5HandshakeRate(int count)
    {
        var targetListener = new TcpListener(IPAddress.Loopback, 0);
        targetListener.Start();
        int targetPort = ((IPEndPoint)targetListener.LocalEndpoint).Port;
        var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        int socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;

        var acceptTask = Task.Run(() =>
        {
            for (int i = 0; i < count; i++)
            {
                using (var cli = socksListener.AcceptTcpClient())
                using (var st = cli.GetStream())
                {
                    var g = new byte[3];
                    ReadFull(st, g);
                    st.Write(new byte[] { 5, 0 }, 0, 2);
                    var r = new byte[10];
                    ReadFull(st, r);
                    using (var up = new TcpClient())
                    {
                        up.Connect(IPAddress.Loopback, targetPort);
                        using (var srvCli = targetListener.AcceptTcpClient())
                        {
                            st.Write(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, 0, 10);
                        }
                    }
                }
            }
        });

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, socksPort);
                var st = c.GetStream();
                st.Write(new byte[] { 5, 1, 0 }, 0, 3);
                var g = new byte[2];
                ReadFull(st, g);
                var ip = IPAddress.Loopback.GetAddressBytes();
                st.Write(new byte[] { 5, 1, 0, 1, ip[0], ip[1], ip[2], ip[3], (byte)(targetPort >> 8), (byte)(targetPort & 0xff) }, 0, 10);
                var r = new byte[10];
                ReadFull(st, r);
            }
        }
        sw.Stop();
        acceptTask.GetAwaiter().GetResult();
        socksListener.Stop();
        targetListener.Stop();
        return count / sw.Elapsed.TotalSeconds;
    }
}
'@

Add-Type -TypeDefinition $csSource

try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    $gen = [DateTime]::UtcNow.Ticks
    $perfProxyId = [guid]::NewGuid()
    ([ordered]@{
        Generation = $gen
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $probe; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $perfProxyId })
        Proxies = @(@{ Id = $perfProxyId; Name = 'Perf Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21501; HasCredentials = $false })
    } | ConvertTo-Json -Depth 5) | Set-Content -Path $policyPath -Encoding utf8

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service failed to start for perf test.' }
    $dl = (Get-Date).AddSeconds(20)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    while ((Get-Date) -lt $dl) {
        $st = & $cli service-status 2>$null
        if ($LASTEXITCODE -eq 0 -and ($st -join "`n") -match 'State=Ready\b') { break }
        Start-Sleep -Milliseconds 150
    }
    $ErrorActionPreference = $prev

    Start-Sleep -Seconds 5
    $svcProc = Get-Process -Name 'AppRoute.Service'
    $cpu1 = $svcProc.TotalProcessorTime.TotalSeconds
    $t1 = Get-Date
    Start-Sleep -Seconds 5
    $svcProc.Refresh()
    $cpu2 = $svcProc.TotalProcessorTime.TotalSeconds
    $t2 = Get-Date
    $idleCpuPct = [Math]::Round((($cpu2 - $cpu1) / ($t2 - $t1).TotalSeconds) / [Environment]::ProcessorCount * 100.0, 3)
    $idleWsMb = [Math]::Round($svcProc.WorkingSet64 / 1MB, 2)
    $idlePrivMb = [Math]::Round($svcProc.PrivateMemorySize64 / 1MB, 2)
    $idleHandles = $svcProc.HandleCount

    $directMbps = [Math]::Round([PerfBench]::MeasureThroughputMbps(16 * 1024 * 1024), 1)
    $hsRate = [Math]::Round([PerfBench]::MeasureSocks5HandshakeRate(100), 1)

    $svcProc.Refresh()
    $afterWsMb = [Math]::Round($svcProc.WorkingSet64 / 1MB, 2)
    $afterHandles = $svcProc.HandleCount

    $os = Get-CimInstance Win32_OperatingSystem
    $cpuName = (Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty Name).Trim()
    $ramGb = [Math]::Round($os.TotalVisibleMemorySize / 1MB, 1)

    Write-Host "PERF_BENCH_PASS cpu='$cpuName' ram_gb=$ramGb os='$($os.Caption) $($os.BuildNumber)' idle_cpu_pct=$idleCpuPct idle_ws_mb=$idleWsMb idle_priv_mb=$idlePrivMb idle_handles=$idleHandles direct_loopback_mbps=$directMbps socks5_handshakes_per_sec=$hsRate post_ws_mb=$afterWsMb post_handles=$afterHandles"
}
finally {
    & sc.exe stop AppRouteLabService *> $null
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 150
    }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force -ErrorAction SilentlyContinue }
}
