using Jarvis.Service;

namespace Jarvis.Tests;

public class SecurityLabTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-sec-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public SecurityLabTests()
    {
        Directory.CreateDirectory(_dir);
        k = new Kernel(_dir);
    }

    public void Dispose()
    {
        k.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void SecretScan_detects_leaks_and_strictly_redacts_values()
    {
        var file = Path.Combine(_dir, "config.py");
        const string fakeKey = "AIzaSyFAKE1234567890abcdefghijklmnopqr";
        const string fakeGh = "ghp_1234567890abcdefghijklmnopqrstuv";
        File.WriteAllText(file, $"KEY = '{fakeKey}'\nTOKEN = '{fakeGh}'\npassword = \"SuperSecretPass123\"\n");

        // Ignored folder must never be scanned.
        var nm = Path.Combine(_dir, "node_modules");
        Directory.CreateDirectory(nm);
        File.WriteAllText(Path.Combine(nm, "ignore.js"), $"const x = '{fakeKey}';");

        var hits = SecurityLab.SecretScan(_dir);
        Assert.Equal(3, hits.Count);
        Assert.Contains(hits, h => h.Rule == "google-api-key");
        Assert.Contains(hits, h => h.Rule == "github-token");
        Assert.Contains(hits, h => h.Rule == "hardcoded-secret");
        Assert.All(hits, h =>
        {
            Assert.DoesNotContain(fakeKey, h.Snippet);
            Assert.DoesNotContain(fakeGh, h.Snippet);
            Assert.DoesNotContain("SuperSecretPass123", h.Snippet);
            Assert.Contains("REDACTED", h.Snippet);
        });
    }

    [Fact]
    public void CodeAudit_flags_common_vulnerabilities_and_skips_comments()
    {
        var py = Path.Combine(_dir, "app.py");
        File.WriteAllText(py, """
            # eval(user_input) should be ignored because it is a comment
            subprocess.run(cmd, shell=True)
            data = pickle.loads(raw)
            requests.get(url, verify=False)
            """);
        var js = Path.Combine(_dir, "ui.js");
        File.WriteAllText(js, "el.innerHTML = userHtml;");

        var hits = SecurityLab.CodeAudit(_dir);
        Assert.Contains(hits, h => h.Finding.Rule == "python-shell-true");
        Assert.Contains(hits, h => h.Finding.Rule == "pickle-deserialize");
        Assert.Contains(hits, h => h.Finding.Rule == "tls-validation-disabled");
        Assert.Contains(hits, h => h.Finding.Rule == "dom-xss-innerhtml");
        Assert.DoesNotContain(hits, h => h.Finding.Rule == "code-exec-eval");
    }

    [Fact]
    public void ToolsStatus_reports_official_repos_and_all_security_tools_are_registered()
    {
        var status = SecurityLab.ToolsStatus();
        Assert.Contains(status, t => t.Name == "nmap" && t.GitHubRepo.Contains("nmap/nmap"));
        Assert.Contains(status, t => t.Name == "nuclei" && t.GitHubRepo.Contains("projectdiscovery/nuclei"));

        var tools = Tools.For(k, k.Assistant, "test", "en", new Run { Words = "security audit" }, (_, _) => { }, _ => { });
        foreach (var name in new[] { "sec_tools_status", "net_audit", "tls_check", "secret_scan", "code_audit" })
            Assert.Contains(tools, t => t.Name == name);

        // Security sub-agent role automatically gets an isolated workspace directory.
        var job = k.Agents.Spawn("Audit local test folder", role: "security", maxSteps: 1);
        Assert.NotNull(job.WorkspaceDir);
        Assert.True(Directory.Exists(job.WorkspaceDir!));
        k.Agents.Stop(job.Id);
    }

    [Fact]
    public async Task TlsAndHeaders_rejects_invalid_hosts()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SecurityLab.TlsAndHeadersAsync("not a valid host; rm -rf /"));
    }
}
