using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Jarvis.Core;

namespace Jarvis.Service;

public sealed record SecToolInfo(string Name, bool Installed, string? Path, string Category, string GitHubRepo, string InstallHint);
public sealed record SecFinding(string Severity, string Rule, string File, int Line, string Snippet);

/// <summary>
/// Strictly authorized, defensive &amp; educational Ethical Security Workbench for JARVIS.
/// Capabilities: local PC security posture audit, read-only TLS/header inspection,
/// static secret-leak scanning (always redacted), lightweight offline SAST code audit,
/// and catalog/status checks for trusted open-source security CLIs on GitHub.
/// Never performs unauthorized intrusion, credential theft, or silent binary installation.
/// </summary>
public static partial class SecurityLab
{
    static readonly (string Name, string Category, string Repo, string Install)[] Catalog =
    [
        ("nmap", "network-recon", "https://github.com/nmap/nmap", "winget install Insecure.Nmap"),
        ("openssl", "crypto-tls", "https://github.com/openssl/openssl", "winget install ShiningLight.OpenSSL.Light"),
        ("tshark", "packet-analysis", "https://github.com/wireshark/wireshark", "winget install WiresharkFoundation.Wireshark"),
        ("nuclei", "vuln-scanner", "https://github.com/projectdiscovery/nuclei", "winget install ProjectDiscovery.Nuclei"),
        ("subfinder", "subdomain-enum", "https://github.com/projectdiscovery/subfinder", "winget install ProjectDiscovery.Subfinder"),
        ("ffuf", "web-fuzzer", "https://github.com/ffuf/ffuf", "go install github.com/ffuf/ffuf/v2@latest"),
        ("trivy", "container-sca", "https://github.com/aquasecurity/trivy", "winget install AquaSecurity.Trivy"),
        ("gitleaks", "secret-scanner", "https://github.com/gitleaks/gitleaks", "winget install Gitleaks.Gitleaks"),
        ("bandit", "python-sast", "https://github.com/PyCQA/bandit", "pip install bandit"),
        ("semgrep", "multi-lang-sast", "https://github.com/semgrep/semgrep", "pip install semgrep"),
        ("rg", "fast-search", "https://github.com/BurntSushi/ripgrep", "winget install BurntSushi.ripgrep.MSVC"),
        ("gh", "github-cli", "https://github.com/cli/cli", "winget install GitHub.cli"),
        ("curl.exe", "http-probe", "https://github.com/curl/curl", "built-in on Windows 10/11"),
    ];

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "bin", "obj", "node_modules", "dist", "__pycache__", ".venv", "venv", ".vs", ".nuget", ".dotnet" };

    static readonly HashSet<string> CodeExts = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".py", ".js", ".ts", ".jsx", ".tsx", ".php", ".java", ".go", ".rb", ".ps1", ".sh", ".sql", ".html", ".json", ".yml", ".yaml", ".env", ".config", ".xml", ".ini", ".toml" };

    static readonly (string Rule, string Severity, Regex Rx)[] SecretRules =
    [
        ("google-api-key", "HIGH", new Regex(@"AIza[0-9A-Za-z_\-]{30,}", RegexOptions.Compiled)),
        ("openai-or-sk-key", "HIGH", new Regex(@"\bsk-[0-9A-Za-z_\-]{20,}", RegexOptions.Compiled)),
        ("github-token", "HIGH", new Regex(@"\b(ghp|gho|ghu|ghs|ghr)_[0-9A-Za-z]{25,}|github_pat_[0-9A-Za-z_]{30,}", RegexOptions.Compiled)),
        ("aws-access-key", "HIGH", new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled)),
        ("slack-token", "HIGH", new Regex(@"\bxox[baprs]-[0-9A-Za-z\-]{16,}", RegexOptions.Compiled)),
        ("private-key-header", "CRITICAL", new Regex(@"-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----", RegexOptions.Compiled)),
        ("hardcoded-secret", "MEDIUM", new Regex(@"(?i)\b(password|passwd|api_?key|client_?secret|auth_?token)\s*[:=]\s*[""']([^""'\s]{8,})[""']", RegexOptions.Compiled)),
    ];

    static readonly (string Rule, string Severity, string Advice, Regex Rx)[] SastRules =
    [
        ("code-exec-eval", "HIGH", "Avoid eval()/exec() on dynamic input; use safe parsers.", new Regex(@"\b(eval|exec)\s*\(", RegexOptions.Compiled)),
        ("python-shell-true", "HIGH", "Pass arg list with shell=False to prevent command injection.", new Regex(@"subprocess\.\w+\([^)]*shell\s*=\s*True", RegexOptions.Compiled)),
        ("pickle-deserialize", "HIGH", "pickle.loads on untrusted data allows RCE; prefer json.", new Regex(@"\bpickle\.loads?\s*\(", RegexOptions.Compiled)),
        ("dom-xss-innerhtml", "MEDIUM", "Use textContent or sanitize HTML before innerHTML.", new Regex(@"(\.innerHTML\s*=|dangerouslySetInnerHTML)", RegexOptions.Compiled)),
        ("tls-validation-disabled", "HIGH", "Re-enable TLS certificate validation in production.", new Regex(@"(verify\s*=\s*False|DangerousAcceptAnyServerCertificateValidator|rejectUnauthorized\s*:\s*false)", RegexOptions.Compiled)),
        ("weak-hash-md5-sha1", "LOW", "Avoid MD5/SHA1 for passwords or signatures; use Argon2/bcrypt/SHA-256.", new Regex(@"(hashlib\.(md5|sha1)\s*\(|MD5\.Create\s*\(|SHA1\.Create\s*\()", RegexOptions.Compiled)),
        ("sql-concat", "HIGH", "Use parameterized queries instead of concatenating SQL strings.", new Regex(@"(?i)(SELECT|INSERT|UPDATE|DELETE)\s+[^\n""']*[""']\s*\+\s*\w+", RegexOptions.Compiled)),
        ("powershell-iex", "HIGH", "Avoid Invoke-Expression / IEX on remote or dynamic strings.", new Regex(@"(?i)\b(Invoke-Expression|IEX)\b", RegexOptions.Compiled)),
    ];

    [GeneratedRegex(@"^[a-zA-Z0-9]([a-zA-Z0-9\-\.]{0,251}[a-zA-Z0-9])?$")]
    private static partial Regex ValidHost();

    static string? FindOnPath(string exe)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = exe.Contains('.') ? [""] : new[] { ".exe", ".cmd", ".bat", "" };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    var cand = Path.Combine(dir.Trim(), exe + ext);
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
        }
        return null;
    }

    public static List<SecToolInfo> ToolsStatus() =>
        [.. Catalog.Select(t =>
        {
            var found = FindOnPath(t.Name);
            return new SecToolInfo(t.Name, found != null, found, t.Category, t.Repo, t.Install);
        })];

    /// <summary>Read-only Windows security posture audit (listening ports, firewall profiles, Defender status, Run keys).</summary>
    public static async Task<string> LocalNetAuditAsync(CancellationToken c = default)
    {
        const string ps = """
            $ErrorActionPreference = 'SilentlyContinue'
            Write-Output '=== LISTENING TCP PORTS ==='
            Get-NetTCPConnection -State Listen | Sort-Object LocalPort -Unique | Select-Object -First 30 | ForEach-Object {
                $pn = (Get-Process -Id $_.OwningProcess).ProcessName
                "  $($_.LocalAddress):$($_.LocalPort)  pid=$($_.OwningProcess)  proc=$pn"
            }
            Write-Output '=== FIREWALL PROFILES ==='
            Get-NetFirewallProfile | ForEach-Object { "  $($_.Name): Enabled=$($_.Enabled) DefaultIn=$($_.DefaultInboundAction)" }
            Write-Output '=== WINDOWS DEFENDER ==='
            $mp = Get-MpComputerStatus
            if ($mp) { "  RealTime=$($mp.RealTimeProtectionEnabled) Tamper=$($mp.IsTamperProtected) SigAgeDays=$($mp.AntivirusSignatureAge)" }
            else { "  (Defender status unavailable without permissions)" }
            Write-Output '=== STARTUP RUN KEYS (HKCU) ==='
            $run = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
            if ($run) { $run.PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' } | ForEach-Object { "  $($_.Name) = $($_.Value)" } }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start PowerShell audit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
        await proc.WaitForExitAsync(timeout.Token);
        return string.IsNullOrWhiteSpace(output) ? "Local security audit returned no output." : output.Trim();
    }

    /// <summary>Read-only TLS certificate &amp; HTTP security header check for an authorized hostname.</summary>
    public static async Task<string> TlsAndHeadersAsync(string host, int port = 443, CancellationToken c = default)
    {
        host = (host ?? "").Trim();
        if (Uri.TryCreate(host, UriKind.Absolute, out var u)) { host = u.Host; port = u.IsDefaultPort ? port : u.Port; }
        host = host.TrimEnd('/');
        if (host.Length == 0 || !ValidHost().IsMatch(host))
            throw new ArgumentException("Provide a valid hostname or https:// URL (e.g. example.com).");
        port = Math.Clamp(port, 1, 65535);

        var sb = new StringBuilder();
        sb.AppendLine($"=== TLS CHECK: {host}:{port} ===");
        using (var tcp = new TcpClient())
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(c);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(host, port, cts.Token);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cts.Token);
            sb.AppendLine($"  Protocol: {ssl.SslProtocol}");
            sb.AppendLine($"  Cipher:   {ssl.NegotiatedCipherSuite}");
            if (ssl.RemoteCertificate != null)
            {
                using var cert = new X509Certificate2(ssl.RemoteCertificate);
                var days = (cert.NotAfter - DateTime.Now).TotalDays;
                sb.AppendLine($"  Subject:  {cert.Subject}");
                sb.AppendLine($"  Issuer:   {cert.Issuer}");
                sb.AppendLine($"  Valid:    {cert.NotBefore:yyyy-MM-dd} to {cert.NotAfter:yyyy-MM-dd} ({days:0} days left)");
            }
        }

        sb.AppendLine("=== HTTP SECURITY HEADERS ===");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, $"https://{host}{(port == 443 ? "" : ":" + port)}/");
            using var resp = await http.SendAsync(req, c);
            sb.AppendLine($"  Status: {(int)resp.StatusCode} {resp.ReasonPhrase}");
            string[] headers = ["Strict-Transport-Security", "Content-Security-Policy", "X-Frame-Options", "X-Content-Type-Options", "Referrer-Policy", "Permissions-Policy"];
            foreach (var h in headers)
            {
                var present = resp.Headers.TryGetValues(h, out var vals) || resp.Content.Headers.TryGetValues(h, out vals);
                var val = present ? string.Join("; ", vals!).Trim() : "MISSING";
                if (val.Length > 110) val = val[..108] + "…";
                sb.AppendLine($"  {h}: {val}");
            }
        }
        catch (Exception e) { sb.AppendLine($"  (Header check skipped: {e.Message})"); }
        return sb.ToString().TrimEnd();
    }

    static IEnumerable<string> EnumerateSourceFiles(string root, int maxFiles)
    {
        if (File.Exists(root)) { yield return root; yield break; }
        if (!Directory.Exists(root)) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        int count = 0;
        while (stack.Count > 0 && count < maxFiles)
        {
            var cur = stack.Pop();
            IEnumerable<string> files = [];
            IEnumerable<string> dirs = [];
            try { files = Directory.EnumerateFiles(cur); dirs = Directory.EnumerateDirectories(cur); } catch { }
            foreach (var d in dirs)
            {
                if (!SkipDirs.Contains(Path.GetFileName(d))) stack.Push(d);
            }
            foreach (var f in files)
            {
                if (count >= maxFiles) yield break;
                var ext = Path.GetExtension(f);
                var name = Path.GetFileName(f);
                if (!CodeExts.Contains(ext) && !name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) continue;
                try { if (new FileInfo(f).Length > 1_048_576) continue; } catch { continue; }
                count++;
                yield return f;
            }
        }
    }

    static string RedactMatch(Match m)
    {
        var raw = m.Groups.Count >= 3 && m.Groups[2].Success ? m.Groups[2].Value : m.Value;
        return raw.Length <= 8 ? "****" : raw[..4] + "****[REDACTED]";
    }

    /// <summary>Static secret-leak scanner with automatic value redaction (never leaks raw credentials).</summary>
    public static List<SecFinding> SecretScan(string rootPath, int maxFiles = 500)
    {
        var hits = new List<SecFinding>();
        foreach (var file in EnumerateSourceFiles(rootPath, maxFiles))
        {
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }
            for (int i = 0; i < lines.Length && hits.Count < 60; i++)
            {
                var line = lines[i];
                if (line.Length > 2000) continue;
                foreach (var (rule, sev, rx) in SecretRules)
                {
                    var m = rx.Match(line);
                    if (!m.Success) continue;
                    hits.Add(new SecFinding(sev, rule, file, i + 1, RedactMatch(m)));
                    break;
                }
            }
        }
        return hits;
    }

    /// <summary>Fast offline SAST static security scanner over code files.</summary>
    public static List<(SecFinding Finding, string Advice)> CodeAudit(string rootPath, int maxFiles = 500)
    {
        var hits = new List<(SecFinding, string)>();
        foreach (var file in EnumerateSourceFiles(rootPath, maxFiles))
        {
            var ext = Path.GetExtension(file);
            if (ext is ".json" or ".env" or ".ini" or ".toml" or ".xml") continue;
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }
            for (int i = 0; i < lines.Length && hits.Count < 60; i++)
            {
                var line = lines[i];
                if (line.Length > 1000) continue;
                var trim = line.TrimStart();
                if (trim.StartsWith("//") || trim.StartsWith('#')) continue;
                foreach (var (rule, sev, advice, rx) in SastRules)
                {
                    if (!rx.IsMatch(line)) continue;
                    var snip = trim.Length > 100 ? trim[..98] + "…" : trim;
                    hits.Add((new SecFinding(sev, rule, file, i + 1, snip), advice));
                    break;
                }
            }
        }
        return hits;
    }
}
