using System.Net;
using System.Net.Sockets;
using System.Text;
using BeeMemoryBank.Hosting;

namespace BeeMemoryBank.Node.Tests.StubProcess;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? readyFilePath = null;
        List<string>? explicitUrls = null;
        int exitCode = 0;
        bool crashImmediately = false;
        bool writeReadyFile = true;
        int exitDelayMs = -1;
        string appName = "StubApp";
        string? heldLockProofFile = null;
        string? urlsFilePath = null;
        bool serveHttp = false;
        int startDelayMs = 0;
        bool heartbeat = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--ready-file" && i + 1 < args.Length)
            {
                readyFilePath = args[++i];
            }
            else if (args[i] == "--urls" && i + 1 < args.Length)
            {
                explicitUrls = args[++i].Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            }
            else if (args[i] == "--urls-file" && i + 1 < args.Length)
            {
                urlsFilePath = args[++i];
            }
            else if (args[i] == "--exit-code" && i + 1 < args.Length)
            {
                exitCode = int.Parse(args[++i]);
            }
            else if (args[i] == "--crash-immediately")
            {
                crashImmediately = true;
            }
            else if (args[i] == "--no-ready-file")
            {
                writeReadyFile = false;
            }
            else if (args[i] == "--exit-delay-ms" && i + 1 < args.Length)
            {
                exitDelayMs = int.Parse(args[++i]);
            }
            else if (args[i] == "--app-name" && i + 1 < args.Length)
            {
                appName = args[++i];
            }
            else if (args[i] == "--write-held-lock-proof" && i + 1 < args.Length)
            {
                heldLockProofFile = args[++i];
            }
            else if (args[i] == "--start-delay-ms" && i + 1 < args.Length)
            {
                startDelayMs = int.Parse(args[++i]);
            }
            else if (args[i] == "--heartbeat")
            {
                heartbeat = true;
            }
            else if (args[i] == "--serve-http")
            {
                serveHttp = true;
            }
        }

        // If BMB_READY_FILE environment variable is specified, use it as fallback
        readyFilePath ??= Environment.GetEnvironmentVariable("BMB_READY_FILE");

        var envUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        List<string>? fileUrls = null;
        if (!string.IsNullOrEmpty(urlsFilePath) && File.Exists(urlsFilePath))
        {
            var text = File.ReadAllText(urlsFilePath).Trim();
            if (text.Length > 0)
                fileUrls = text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }
        var urls = fileUrls
            ?? explicitUrls
            ?? (!string.IsNullOrWhiteSpace(envUrls)
                ? envUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : new List<string> { "http://127.0.0.1:8080" });

        if (crashImmediately)
        {
            Console.WriteLine("[StubProcess] Crashing immediately with exit code 99");
            return 99;
        }

        if (!string.IsNullOrEmpty(heldLockProofFile))
        {
            File.WriteAllText(heldLockProofFile, Environment.GetEnvironmentVariable("BMB_HELD_LOCK_PROOFS") ?? string.Empty);
        }

        TcpListener? listener = null;
        CancellationTokenSource? serverCts = null;
        Task? serverTask = null;

        if (serveHttp)
        {
            var rawUrl = urls.FirstOrDefault() ?? "http://127.0.0.1:0";
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                Console.Error.WriteLine($"[StubProcess] Invalid URL '{rawUrl}'");
                return 2;
            }

            try
            {
                listener = new TcpListener(IPAddress.Loopback, uri.Port);
                listener.Start();
            }
            catch (SocketException ex)
            {
                Console.Error.WriteLine($"[StubProcess] Failed to bind '{rawUrl}': {ex.Message}");
                return 2;
            }

            var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var boundUrl = $"http://127.0.0.1:{boundPort}";
            urls = new List<string> { boundUrl };
            serverCts = new CancellationTokenSource();
            var ct = serverCts.Token;
            var pid = Environment.ProcessId;
            serverTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(ct);
                    }
                    catch
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            using (var stream = client.GetStream())
                            {
                                var buf = new byte[4096];
                                _ = await stream.ReadAsync(buf, ct);
                                var body = Encoding.UTF8.GetBytes($"{{\"pid\":{pid},\"url\":\"{boundUrl}\"}}");
                                var header = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\n" +
                                    "Content-Type: application/json\r\n" +
                                    $"Content-Length: {body.Length}\r\n" +
                                    "Connection: close\r\n\r\n");
                                await stream.WriteAsync(header, ct);
                                await stream.WriteAsync(body, ct);
                            }
                        }
                        catch { }
                    }, ct);
                }
            }, ct);
        }

        // Disposed (the sign removed) only after the ready file is written, as the Api does.
        IDisposable? starting = null;
        try
        {
            // A start that takes long (a migration over a large log), with or without the sign of life beside the ready file.
            if (startDelayMs > 0)
            {
                starting = heartbeat && !string.IsNullOrEmpty(readyFilePath) ? StartupHeartbeat.Start(readyFilePath) : null;
                await Task.Delay(startDelayMs);
            }

            if (writeReadyFile && !string.IsNullOrEmpty(readyFilePath))
            {
                Console.WriteLine($"[StubProcess] Writing ready file to '{readyFilePath}'...");
                var info = new ReadyFileInfo(
                    Pid: Environment.ProcessId,
                    Urls: urls,
                    ApplicationName: appName,
                    Version: "1.0.0-stub",
                    StartupTimeUtc: DateTime.UtcNow
                );
                ReadyFileManager.Write(readyFilePath, info);
            }
            starting?.Dispose();

            if (exitDelayMs >= 0)
            {
                Console.WriteLine($"[StubProcess] Sleeping for {exitDelayMs}ms before exit...");
                await Task.Delay(exitDelayMs);
                Console.WriteLine($"[StubProcess] Exiting with code {exitCode}");
                return exitCode;
            }

            // Wait on stdin until standard input is closed (signals clean shutdown)
            Console.WriteLine("[StubProcess] Waiting on stdin until closed...");
            try
            {
                while (Console.ReadLine() != null)
                {
                    // Continue reading
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[StubProcess] Exception reading stdin: {ex.Message}");
            }

            Console.WriteLine($"[StubProcess] Stdin closed, exiting with code {exitCode}");
            return exitCode;
        }
        finally
        {
            if (serverCts != null)
            {
                serverCts.Cancel();
                try { listener?.Stop(); } catch { }
                if (serverTask != null)
                {
                    try { await serverTask; } catch { }
                }
                serverCts.Dispose();
            }
        }
    }
}
