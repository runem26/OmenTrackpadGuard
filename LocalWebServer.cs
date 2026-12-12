using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace OmenTrackpadGuard;

public sealed class LocalWebServer : IDisposable
{
    private readonly TouchpadHardwareEngine _engine;
    private readonly Action<string> _onHotkeyChanged;
    private readonly int _port;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _wwwroot;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string BaseUrl { get; }

    public LocalWebServer(TouchpadHardwareEngine engine, int port, Action<string> onHotkeyChanged)
    {
        _engine = engine;
        _onHotkeyChanged = onHotkeyChanged;
        _port = port;
        BaseUrl = $"http://127.0.0.1:{port}/";

        string candidateDev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "wwwroot"));
        string candidateOut = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _wwwroot = Directory.Exists(candidateDev) ? candidateDev : candidateOut;

        _listener = new TcpListener(IPAddress.Loopback, _port);
    }

    public void Start()
    {
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token);
            }
            catch
            {
                if (token.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;

            try
            {
                using NetworkStream stream = client.GetStream();
                (string method, string path, string body)? parsed = await ReadHttpRequestAsync(stream, token);
                if (parsed is null) return;

                (string reqMethod, string rawPath, string reqBody) = parsed.Value;
                int qIdx = rawPath.IndexOf('?');
                string path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;

                if (reqMethod == "GET" && path == "/api/state")
                {
                    await WriteJsonResponseAsync(stream, 200, "OK", _engine.GetTelemetrySnapshot(), token);
                    return;
                }

                if (reqMethod == "POST" && path == "/api/reset")
                {
                    ResetResult res = await _engine.ExecuteResetAsync("Manual: Dashboard Button", isAuto: false);
                    await WriteJsonResponseAsync(stream, 200, "OK", res, token);
                    return;
                }

                if (reqMethod == "POST" && path == "/api/simulate-touch")
                {
                    _ = Task.Run(async () => await _engine.SimulateTouchAndLiftAsync());
                    await WriteJsonResponseAsync(stream, 200, "OK", new { started = true }, token);
                    return;
                }

                if (reqMethod == "POST" && path == "/api/config")
                {
                    GuardConfig? updated = JsonSerializer.Deserialize<GuardConfig>(reqBody, JsonOpts);
                    if (updated is null)
                    {
                        await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "Invalid JSON payload" }, token);
                        return;
                    }

                    string prevHotkey = _engine.GetConfig().PanicHotkey;
                    _engine.UpdateConfig(updated);
                    if (!string.Equals(prevHotkey, updated.PanicHotkey, StringComparison.OrdinalIgnoreCase))
                    {
                        _onHotkeyChanged(updated.PanicHotkey);
                    }

                    await WriteJsonResponseAsync(stream, 200, "OK", _engine.GetTelemetrySnapshot(), token);
                    return;
                }

                string rel = path == "/" ? "index.html" : path.TrimStart('/');
                if (rel.Contains(".."))
                {
                    await WriteRawResponseAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden"), token);
                    return;
                }

                string fullPath = Path.Combine(_wwwroot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    await WriteRawResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), token);
                    return;
                }

                string contentType = Path.GetExtension(fullPath).ToLowerInvariant() switch
                {
                    ".html" => "text/html; charset=utf-8",
                    ".css" => "text/css; charset=utf-8",
                    ".js" => "application/javascript; charset=utf-8",
                    ".svg" => "image/svg+xml",
                    _ => "application/octet-stream"
                };

                byte[] fileBytes = await File.ReadAllBytesAsync(fullPath, token);
                await WriteRawResponseAsync(stream, 200, "OK", contentType, fileBytes, token);
            }
            catch (Exception ex)
            {
                try
                {
                    using NetworkStream stream = client.GetStream();
                    await WriteJsonResponseAsync(stream, 500, "Internal Server Error", new { error = ex.Message }, token);
                }
                catch
                {
                    // Connection already closed
                }
            }
        }
    }

    private static async Task<(string Method, string Path, string Body)?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var headerBytes = new List<byte>(1024);
        byte[] one = new byte[1];
        int matchState = 0;

        while (headerBytes.Count < 32768)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), token);
            if (n == 0) return null;
            byte b = one[0];
            headerBytes.Add(b);

            if ((matchState == 0 || matchState == 2) && b == (byte)'\r') matchState++;
            else if ((matchState == 1 || matchState == 3) && b == (byte)'\n') matchState++;
            else matchState = b == (byte)'\r' ? 1 : 0;

            if (matchState == 4) break;
        }

        string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2) return null;

        string method = requestLine[0].ToUpperInvariant();
        string path = requestLine[1];

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(lines[i][(colon + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
            }
        }

        string body = "";
        if (contentLength > 0 && contentLength <= 262144)
        {
            byte[] bodyBuf = new byte[contentLength];
            int readTotal = 0;
            while (readTotal < contentLength)
            {
                int r = await stream.ReadAsync(bodyBuf.AsMemory(readTotal, contentLength - readTotal), token);
                if (r == 0) break;
                readTotal += r;
            }
            body = Encoding.UTF8.GetString(bodyBuf, 0, readTotal);
        }

        return (method, path, body);
    }

    private static Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, string statusText, object payload, CancellationToken token)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        return WriteRawResponseAsync(stream, statusCode, statusText, "application/json; charset=utf-8", json, token);
    }

    private static async Task WriteRawResponseAsync(NetworkStream stream, int statusCode, string statusText, string contentType, byte[] body, CancellationToken token)
    {
        string header =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, token);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, token);
        }
        await stream.FlushAsync(token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
