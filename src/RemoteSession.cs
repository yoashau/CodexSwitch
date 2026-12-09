using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace CodexSwitch;

sealed class RemoteSession : IDisposable
{
    const string FramePrefix = "CODEXSWITCH ";
    static readonly byte[] Helper = ReadHelper();
    readonly Process process;
    readonly Task<string> stderr;

    RemoteSession(Process process)
    {
        this.process = process;
        stderr = process.StandardError.ReadToEndAsync();
    }

    public static async Task<RemoteSession> ConnectAsync(Target target, CancellationToken token)
    {
        var loader = "import sys; exec(compile(sys.stdin.buffer.read(" + Helper.Length +
            "), '<codexswitch>', 'exec'))";
        var command = "exec python3 -u -c " + Quote(loader);
        var info = target.Kind switch
        {
            "WSL" => Runtime.ProcessInfo(Runtime.Find("wsl.exe"), "--distribution", target.Name,
                "--exec", "/bin/sh", "-lc", command),
            "SSH" when Runtime.HostAlias().IsMatch(target.Name) => Runtime.ProcessInfo(Runtime.Find("ssh.exe"),
                "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=8",
                "-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=3", "--", target.Name,
                "exec /bin/sh -c " + Quote("exec \"${SHELL:-/bin/sh}\" -lc " + Quote(command))),
            _ => throw new InvalidOperationException("无效的远端目标。")
        };

        var session = new RemoteSession(Process.Start(info)!);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            await session.process.StandardInput.BaseStream.WriteAsync(Helper, limit.Token);
            await session.process.StandardInput.BaseStream.FlushAsync(limit.Token);
            var hello = await session.ReadFrameAsync(limit.Token);
            if (hello.GetProperty("kind").GetString() != "ready")
                throw new IOException("远端助手未就绪。");
            return session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            session.Dispose();
            throw new IOException("建立远端连接超时。");
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public bool Connected => !process.HasExited;

    public async Task<JsonElement> SendAsync(string action, string? id, IProgress<LoginPrompt>? progress,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(action switch
        {
            "login" => TimeSpan.FromMinutes(15),
            "restart-daemon" => TimeSpan.FromSeconds(420),
            _ => TimeSpan.FromSeconds(15)
        });
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { action, id }, Runtime.Json)
                .AsMemory(), limit.Token);
            await process.StandardInput.FlushAsync(limit.Token);
            while (true)
            {
                var frame = await ReadFrameAsync(limit.Token);
                switch (frame.GetProperty("kind").GetString())
                {
                    case "prompt":
                        progress?.Report(frame.Deserialize<LoginPrompt>(Runtime.Json)!);
                        break;
                    case "ok":
                        return frame.GetProperty("value").Clone();
                    case "error":
                        throw new InvalidOperationException(frame.GetProperty("message").GetString());
                    default:
                        throw new IOException("收到无法识别的远端响应。");
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("等待远端操作超时。请重新读取账号，确认是否已完成。");
        }
    }

    async Task<JsonElement> ReadFrameAsync(CancellationToken token)
    {
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith(FramePrefix, StringComparison.Ordinal)) continue;
            using var document = JsonDocument.Parse(line[FramePrefix.Length..]);
            return document.RootElement.Clone();
        }
        var errors = await stderr.WaitAsync(token);
        if (errors.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
            || errors.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            throw new IOException("SSH 主机校验或认证未通过。请先在终端确认该别名可以登录。");
        if (errors.Contains("tomllib", StringComparison.OrdinalIgnoreCase)
            || errors.Contains("python3", StringComparison.OrdinalIgnoreCase))
            throw new IOException("远端助手需要 Python 3.11 或更新版本。");
        throw new IOException("远端连接已断开。请检查 SSH 别名或 WSL 发行版。");
    }

    static byte[] ReadHelper()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("CodexSwitch.remote.py")!;
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    public void Dispose()
    {
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        Runtime.Stop(process);
        process.Dispose();
    }
}
