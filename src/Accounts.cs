using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexSwitch;

record Account(string Id, string Email, string Workspace)
{
    public string ShortWorkspace => Workspace.Length > 8 ? Workspace[..8] : Workspace;
    public string? WorkspaceHint { get; init; }
    public bool IsCurrent { get; init; }
    public bool CanRemove { get; init; } = true;
}
record CliRuntime(string State, string? Email);
record AccountStatus(Account? Current, Account[] Accounts, string? AuthPath = null, CliRuntime? Runtime = null);
record LoginPrompt(string? Url, string? Code);
record Target(string Kind, string Name)
{
    public string Label => $"{Kind} · {Name}";
}

static partial class Runtime
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Find(string executable) => FindOnPath(executable)
        ?? throw new InvalidOperationException($"找不到 {executable}。请安装后将其加入 PATH。");

    static string? FindOnPath(string executable)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            var path = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static async Task<string> FindWindowsCodexAsync(CancellationToken token)
    {
        // The Store app keeps its Codex engine in the currently registered package.
        const string query = """
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Get-AppxPackage -Name 'OpenAI.*' |
                Where-Object { $_.PublisherId -eq '2p2nqsd0c76g0' -and $_.InstallLocation } |
                Sort-Object -Property Version -Descending |
                ForEach-Object {
                    foreach ($relativePath in @('app\resources\codex.exe', 'resources\codex.exe')) {
                        $candidate = Join-Path $_.InstallLocation $relativePath
                        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                            [Console]::WriteLine($candidate)
                        }
                    }
                }
            """;
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(powershell))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var process = Process.Start(ProcessInfo(powershell, "-NoLogo", "-NoProfile", "-NonInteractive",
                    "-Command", query))!;
                try
                {
                    process.StandardInput.Close();
                    var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                    var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token);
                    await errors;
                    if (process.ExitCode == 0)
                    {
                        var bundled = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path));
                        if (bundled is not null) return bundled;
                    }
                }
                finally { Stop(process); }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        token.ThrowIfCancellationRequested();
        return FindOnPath("codex.exe") ?? throw new InvalidOperationException(
            "找不到 ChatGPT Desktop 安装包内的 Codex 引擎，也未发现独立的 Codex CLI。请检查 Desktop 安装。");
    }

    public static ProcessStartInfo ProcessInfo(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static async Task<Target[]> DiscoverAsync(CancellationToken token)
    {
        var targets = new List<Target>();
        try
        {
            var info = ProcessInfo(Find("wsl.exe"), "--list", "--quiet");
            info.StandardOutputEncoding = Encoding.Unicode;
            using var process = Process.Start(info)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                var names = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                await errors;
                if (process.ExitCode == 0)
                    targets.AddRange(names.Replace("\0", "").Split('\n', StringSplitOptions.TrimEntries |
                        StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(name => new Target("WSL", name)));
            }
            finally { Stop(process); }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        targets.AddRange(DiscoverSshAliases(root).Select(alias => new Target("SSH", alias)));
        return [.. targets];
    }

    internal static string[] DiscoverSshAliases(string root)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadSshConfig(Path.Combine(root, "config"), root, aliases, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        return aliases.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static void ReadSshConfig(string path, string root, HashSet<string> hosts, HashSet<string> visited, int depth)
    {
        if (depth > 16 || !visited.Add(path) || !File.Exists(path)) return;
        foreach (var line in File.ReadLines(path))
        {
            var tokens = Regex.Matches(line, """(?:^|\G)\s*(?:=\s*)?("[^"]*"|'[^']*'|[^\s#=]+)""")
                .Select(match => match.Groups[1].Value.Trim('"', '\'')).ToArray();
            if (tokens.Length == 0) continue;
            if (tokens[0].Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var argument in tokens.Skip(1))
                    if (HostAlias().IsMatch(argument)) hosts.Add(argument);
            }
            else if (tokens[0].Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var argument in tokens.Skip(1))
                {
                    var homeRelative = argument.StartsWith("~/") || argument.StartsWith("~\\");
                    var include = homeRelative
                        ? Path.GetFullPath(argument[2..], Path.GetDirectoryName(root)!)
                        : Path.GetFullPath(argument, root);
                    var parent = Path.GetDirectoryName(include);
                    if (parent is null || !Directory.Exists(parent)) continue;
                    foreach (var match in Directory.EnumerateFiles(parent, Path.GetFileName(include)))
                        ReadSshConfig(match, root, hosts, visited, depth + 1);
                }
            }
        }
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_][a-zA-Z0-9_.-]*$")]
    public static partial Regex HostAlias();

    public static LoginPrompt? ParseDeviceLoginPrompt(string line)
    {
        var value = TerminalFormatting().Replace(line, "").Trim();
        if (value == "https://auth.openai.com/codex/device") return new LoginPrompt(value, null);
        return DeviceCode().IsMatch(value) ? new LoginPrompt(null, value) : null;
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex TerminalFormatting();
    [GeneratedRegex(@"^[A-Z0-9]{4,8}-[A-Z0-9]{4,8}$")]
    private static partial Regex DeviceCode();
}

sealed class WindowsVault(string home, string vault)
{
    static readonly Regex FileModeSetting = new("""^\s*(?:"cli_auth_credentials_store"|'cli_auth_credentials_store'|cli_auth_credentials_store)\s*=\s*['"]file['"]\s*(?:#.*)?$""");
    static readonly Regex StorageSetting = new("""^\s*["']?cli_auth_credentials_store["']?\s*=""");
    string Live => Path.Combine(home, "auth.json");

    public static WindowsVault Default()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        home = Path.GetFullPath(home);
        var homeId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(home.ToUpperInvariant())))[..16];
        return new WindowsVault(home, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodexSwitch", "profiles", homeId));
    }

    public static Account Identity(byte[] raw)
    {
        try
        {
            using var json = JsonDocument.Parse(raw);
            var data = json.RootElement;
            if (Get(data, "auth_mode") is { } mode && mode != "chatgpt") throw new FormatException();
            var tokens = data.GetProperty("tokens");
            if (new[] { "access_token", "refresh_token", "id_token" }.Any(key => Get(tokens, key) is null))
                throw new FormatException();
            var payload = Get(tokens, "id_token")!.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var jwt = JsonDocument.Parse(Convert.FromBase64String(payload));
            var claims = jwt.RootElement;
            claims.TryGetProperty("https://api.openai.com/auth", out var auth);
            var email = Get(claims, "email");
            var user = Get(auth, "chatgpt_user_id") ?? Get(auth, "user_id") ??
                Get(claims, "sub") ?? email?.ToLowerInvariant();
            var workspace = Get(tokens, "account_id") ?? Get(auth, "chatgpt_account_id");
            if (user is null || workspace is null) throw new FormatException();
            var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user + "\n" + workspace)));
            return new Account(id, email ?? "ChatGPT", workspace);
        }
        catch (Exception error) when (error is FormatException or JsonException or KeyNotFoundException
            or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("此登录文件不是可识别的 ChatGPT 账号凭据。");
        }
    }

    static string? Get(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString()) ? value.GetString() : null;

    void CheckConfig()
    {
        foreach (var path in new[] { Path.Combine(home, "config.toml"), Path.Combine(home, "requirements.toml"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenAI", "Codex", "requirements.toml") })
        {
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadLines(path))
            {
                if (StorageSetting.IsMatch(line) && !FileModeSetting.IsMatch(line))
                    throw new InvalidOperationException("Windows 账号未使用文件存储（file），无法切换。");
                if (Regex.IsMatch(line, """^\s*forced_login_method\s*=\s*["']api["']"""))
                    throw new InvalidOperationException("Windows 端配置仅允许 API 登录。");
            }
        }
    }

    string Profile(string id)
    {
        if (!Regex.IsMatch(id, "^[0-9a-f]{64}$")) throw new InvalidOperationException("请选择目标账号。");
        return Path.Combine(vault, id + ".bin");
    }

    static byte[]? Read(string path)
    {
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("凭据文件为链接，请确认实际 Codex 目录。");
        return File.ReadAllBytes(path);
    }

    static byte[]? Load(string path)
    {
        var encrypted = Read(path);
        return encrypted is null ? null : ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
    }

    static void Write(string path, byte[] raw)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, ".codexswitch-" + Guid.NewGuid().ToString("N"));
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var user = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using (var handle = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.WriteThrough, security))
            {
                handle.Write(raw);
                handle.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
    FileStream Lock()
    {
        Directory.CreateDirectory(vault);
        return new FileStream(Path.Combine(vault, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    static DateTimeOffset? Refreshed(byte[] raw)
    {
        using var json = JsonDocument.Parse(raw);
        return DateTimeOffset.TryParse(Get(json.RootElement, "last_refresh"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var value) ? value : null;
    }

    Account Save(byte[] raw)
    {
        var account = Identity(raw);
        var path = Profile(account.Id);
        var previous = Load(path);
        if (previous is not null && Refreshed(previous) > Refreshed(raw)) return account;
        Write(path, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
        return account;
    }

    byte[] Stored(string id)
    {
        var raw = Load(Profile(id));
        return raw is not null && Identity(raw).Id == id ? raw :
            throw new InvalidOperationException("Windows 端没有保存这个账号，请先登录或保存当前账号。");
    }

    public AccountStatus Status()
    {
        CheckConfig();
        var current = Read(Live);
        var accounts = Directory.Exists(vault) ? Directory.EnumerateFiles(vault, "*.bin").Select(path =>
        {
            var account = Identity(Load(path) ?? throw new IOException("账号档案不存在。"));
            return Path.GetFileNameWithoutExtension(path) == account.Id ? account :
                throw new InvalidOperationException("Windows 账号档案与身份不匹配。");
        }).OrderBy(account => account.Email, StringComparer.OrdinalIgnoreCase).ToArray() : [];
        return new AccountStatus(current is null ? null : Identity(current), accounts, Live);
    }

    public void Prepare(string id)
    {
        CheckConfig();
        Stored(id);
        if (Read(Live) is { } active) Identity(active);
    }

    public Account Capture()
    {
        CheckConfig();
        using var transaction = Lock();
        return Save(Read(Live) ?? throw new InvalidOperationException("Windows 端没有当前登录。"));
    }

    public void Remove(string id)
    {
        using var transaction = Lock();
        Stored(id);
        File.Delete(Profile(id));
    }

    public void Activate(string id)
    {
        CheckConfig();
        using var transaction = Lock();
        Stored(id);
        var current = Read(Live);
        if (current is not null) Save(current);
        var target = Stored(id);
        Directory.CreateDirectory(home);
        if (current is null || !target.AsSpan().SequenceEqual(current)) Write(Live, target);
        if (Identity(Read(Live)!).Id != id)
            throw new InvalidOperationException("写入后无法核验 Windows 账号。");
    }

    public async Task LoginAsync(IProgress<LoginPrompt> progress, CancellationToken token)
    {
        CheckConfig();
        Directory.CreateDirectory(vault);
        var executable = await Runtime.FindWindowsCodexAsync(token);
        var staging = Directory.CreateTempSubdirectory("codexswitch-");
        var info = Runtime.ProcessInfo(executable, "login", "--device-auth", "-c", "cli_auth_credentials_store=\"file\"");
        info.WorkingDirectory = staging.FullName;
        info.Environment["CODEX_HOME"] = staging.FullName;
        info.Environment["NO_COLOR"] = "1";
        foreach (var key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN" })
            info.Environment.Remove(key);
        try
        {
            using var process = Process.Start(info)!;
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEndAsync(token);
            try
            {
                while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    if (Runtime.ParseDeviceLoginPrompt(line) is { } prompt)
                        progress.Report(prompt);
                }
                await process.WaitForExitAsync(token);
                var errorText = await stderr;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(errorText.Contains("device", StringComparison.OrdinalIgnoreCase)
                        ? "Windows 设备码登录失败。请确认该账号已启用设备码登录。" : "Windows Codex 登录失败。");
                using var transaction = Lock();
                Save(Read(Path.Combine(staging.FullName, "auth.json")) ??
                    throw new InvalidOperationException("Windows Codex 没有生成文件凭据。"));
            }
            finally
            {
                Runtime.Stop(process);
                await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(3)));
            }
        }
        finally { staging.Delete(recursive: true); }
    }
}
