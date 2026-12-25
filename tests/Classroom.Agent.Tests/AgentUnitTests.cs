using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Classroom.Agent;
using Xunit;

namespace Classroom.Agent.Tests;

public sealed class AgentUnitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "classroom-agent-tests",
        Guid.NewGuid().ToString("N"));

    public AgentUnitTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void PinnedTls_RequiresExactSha256Fingerprint()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=classroom-test", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        var pin = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var formatted = string.Join(":", Enumerable.Range(0, 32).Select(i => pin.Substring(i * 2, 2)));

        Assert.True(PinnedTls.IsWellFormed(formatted));
        Assert.True(PinnedTls.Validate(certificate, formatted));
        Assert.True(PinnedTls.Validate(certificate, pin.ToLowerInvariant()));
        Assert.False(PinnedTls.Validate(certificate, new string('0', 64)));
        Assert.False(PinnedTls.Validate(certificate, "not-a-pin"));
        Assert.False(PinnedTls.Validate(null, pin));
    }

    [Fact]
    public async Task StateStore_CredentialIsEncryptedAndRestrictedToSystemAndAdministrators()
    {
        var store = new AgentStateStore(_root);
        var sampleCredential = "ws_" + new string('a', 32);
        await store.SaveCredentialAsync(sampleCredential);

        var file = new FileInfo(store.CredentialPath);
        var security = file.GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        Assert.Equal(2, rules.Count);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-18");
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-32-544");
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == "S-1-5-32-545");

        // The owner keeps READ_CONTROL/WRITE_DAC. Grant only this test read access, then verify DPAPI round-trip.
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        var raw = await File.ReadAllBytesAsync(store.CredentialPath);
        Assert.False(raw.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sampleCredential)) >= 0);
        Assert.Equal(sampleCredential, await store.LoadCredentialAsync());
    }

    [Fact]
    public async Task StateStore_IdentityKeepsGeneratedDeviceId()
    {
        var store = new AgentStateStore(_root);
        var first = await store.LoadOrCreateIdentityAsync();
        var second = await store.LoadOrCreateIdentityAsync();
        Assert.NotEmpty(first.DeviceId);
        Assert.Equal(first.DeviceId, second.DeviceId);
        Assert.Null(first.WorkstationId);
    }

    [Fact]
    public void CommandJournal_MarksInflightUnknown_ButKeepsTerminalResult()
    {
        var journal = new CommandJournal(Path.Combine(_root, "commands.json"));
        journal.Put(new CommandJournalEntry { CommandId = "a", Module = "power", Action = "shutdown", Status = "acked", UpdatedAt = 1 });
        journal.Put(new CommandJournalEntry { CommandId = "b", Module = "power", Action = "reboot", Status = "running", UpdatedAt = 1 });
        journal.Put(new CommandJournalEntry { CommandId = "c", Module = "power", Action = "shutdown", Status = "succeeded", UpdatedAt = 1 });
        var changed = journal.MarkInflightUnknown(5);
        Assert.Equal(2, changed);
        Assert.Equal("unknown", journal.Get("a")!.Status);
        Assert.Equal("AGENT_RESTART", journal.Get("a")!.ErrorCode);
        Assert.Equal("unknown", journal.Get("b")!.Status);
        Assert.Equal("succeeded", journal.Get("c")!.Status);

        var reopened = new CommandJournal(Path.Combine(_root, "commands.json"));
        Assert.Equal("unknown", reopened.Get("b")!.Status);
        Assert.Equal("succeeded", reopened.Get("c")!.Status);
    }

    [Fact]
    public void Backoff_UsesRequiredSequence_AndJitterBounds()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), AgentBackoff.Delay(0, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(2), AgentBackoff.Delay(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(5), AgentBackoff.Delay(2, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(10), AgentBackoff.Delay(3, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30), AgentBackoff.Delay(4, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(60), AgentBackoff.Delay(5, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(60), AgentBackoff.Delay(99, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(0.8), AgentBackoff.Delay(0, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.2), AgentBackoff.Delay(0, 1));
    }

    private sealed class FakePower : ISystemPower
    {
        public List<(string Action, string? Comment)> Calls { get; } = [];
        public int ExitCode { get; set; }
        public Task<int> RequestAsync(string action, string? comment, CancellationToken ct)
        {
            Calls.Add((action, comment));
            return Task.FromResult(ExitCode);
        }
        public Task<int> AbortAsync(CancellationToken ct) => Task.FromResult(0);
    }

    [Fact]
    public async Task PowerExecutor_InvokesNativePowerAndReportsExitCode()
    {
        var fake = new FakePower();
        var executor = new PowerCommandExecutor(fake, () => 42, "windows");
        var result = await executor.ExecuteAsync("shutdown", "Плановое выключение");
        Assert.Single(fake.Calls);
        Assert.Equal("shutdown", fake.Calls[0].Action);
        Assert.Equal("Плановое выключение", fake.Calls[0].Comment);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(0, json.RootElement.GetProperty("exitCode").GetInt32());
        Assert.True(json.RootElement.GetProperty("scheduled").GetBoolean());
        Assert.Equal(42, json.RootElement.GetProperty("at").GetInt64());
        await Assert.ThrowsAsync<AgentCommandException>(() => executor.ExecuteAsync("logoff", null));
        fake.ExitCode = 5;
        var error = await Assert.ThrowsAsync<AgentCommandException>(() => executor.ExecuteAsync("reboot", null));
        Assert.Equal("POWER_FAILED", error.Code);
        var bad = await Assert.ThrowsAsync<AgentCommandException>(() =>
            executor.ExecuteAsync("reboot", "bad\ncomment"));
        Assert.Equal("VALIDATION_ERROR", bad.Code);
    }

    [Fact]
    public void PowerDelay_IsBoundedAndInteger()
    {
        Assert.Equal(0, PowerCommandExecutor.ReadDelaySeconds(JsonSerializer.SerializeToElement(new { })));
        Assert.Equal(300, PowerCommandExecutor.ReadDelaySeconds(JsonSerializer.SerializeToElement(new { delaySeconds = 300 })));
        Assert.Throws<AgentCommandException>(() =>
            PowerCommandExecutor.ReadDelaySeconds(JsonSerializer.SerializeToElement(new { delaySeconds = -1 })));
        Assert.Throws<AgentCommandException>(() =>
            PowerCommandExecutor.ReadDelaySeconds(JsonSerializer.SerializeToElement(new { delaySeconds = 301 })));
    }

    [Fact]
    public void LanBeaconPayload_ContainsDiscoveryFields_AndNeverSecrets()
    {
        var identity = new AgentIdentity { DeviceId = "device-1", WorkstationId = "ws-1", RegistrationStatus = "pending" };
        var payload = LanBeaconPayload.Build(identity, "PC-101", "0.1.0", "Windows", ["192.168.1.10"], ["AA:BB:CC:DD:EE:FF"]);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = document.RootElement;
        Assert.Equal(LanBeaconProtocol.BeaconType, root.GetProperty("type").GetString());
        Assert.Equal("device-1", root.GetProperty("deviceId").GetString());
        Assert.Equal("ws-1", root.GetProperty("workstationId").GetString());
        Assert.Equal("pending", root.GetProperty("status").GetString());
        Assert.Equal("192.168.1.10", root.GetProperty("ipv4")[0].GetString());
        Assert.Equal("AA:BB:CC:DD:EE:FF", root.GetProperty("mac")[0].GetString());
        var raw = root.GetRawText();
        Assert.DoesNotContain("credential", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("registrationKey", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InventoryCollector_ReturnsRealWindowsInventory()
    {
        var snapshot = new InventoryCollector().Collect();
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Hardware.Cpu));
        Assert.True(snapshot.Hardware.LogicalProcessors > 0);
        Assert.True(snapshot.Hardware.MemoryTotalBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Hardware.Os.Name));
        Assert.NotNull(snapshot.Software);
        Assert.All(snapshot.Software, item => Assert.False(string.IsNullOrWhiteSpace(item.Name)));
    }

    [Fact]
    public void TelemetrySampler_ProducesBoundedMetrics_AndBoundedHistory()
    {
        var now = 10_000L;
        var sampler = new TelemetrySampler(() => now, capacity: 2);
        var first = sampler.Capture();
        now += 1000;
        var second = sampler.Capture();
        now += 1000;
        var third = sampler.Capture();
        foreach (var sample in new[] { first, second, third })
        {
            Assert.InRange(sample.CpuPercent, 0, 100);
            Assert.InRange(sample.MemoryPercent, 0, 100);
            Assert.True(sample.MemoryTotalBytes > 0);
            Assert.True(sample.UptimeSeconds >= 0);
            Assert.False(string.IsNullOrWhiteSpace(sample.User));
        }
        Assert.Equal(2, sampler.History().Count);
        Assert.Equal(second.At, sampler.History()[0].At);
        Assert.Single(sampler.History(third.At, third.At));
    }
}
