using System.Text;

namespace Classroom.Agent;

public sealed class AgentStateStore
{
    public string Root { get; }
    public string ConfigPath { get; }
    public string CredentialPath { get; }
    public string IdentityPath { get; }
    public string InboxDirectory { get; }
    public string ExportDirectory { get; }
    public string NotificationsDirectory { get; }
    public string LogsDirectory { get; }

    public AgentStateStore(string? root = null, string? configPath = null, string? exportDirectory = null)
    {
        Root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ClassroomAgent"));
        ConfigPath = configPath is null ? Path.Combine(Root, "agent.json") : Path.GetFullPath(configPath);
        CredentialPath = Path.Combine(Root, "credential.dat");
        IdentityPath = Path.Combine(Root, "identity.json");
        InboxDirectory = Path.Combine(Root, "inbox");
        ExportDirectory = Path.GetFullPath(exportDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Входящие ClassroomAgent"));
        NotificationsDirectory = Path.Combine(Root, "notifications");
        LogsDirectory = Path.Combine(Root, "logs");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(InboxDirectory);
        Directory.CreateDirectory(NotificationsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public async Task<AgentConfig> LoadConfigAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ConfigPath)) return new AgentConfig();
        var config = System.Text.Json.JsonSerializer.Deserialize<AgentConfig>(
            await File.ReadAllTextAsync(ConfigPath, ct), AgentJson.Options) ?? new AgentConfig();
        return config;
    }

    public Task SaveConfigAsync(AgentConfig config, CancellationToken ct = default) =>
        AgentJson.WriteAtomicAsync(ConfigPath, config, ct);

    public async Task<AgentIdentity> LoadOrCreateIdentityAsync(CancellationToken ct = default)
    {
        AgentIdentity identity;
        if (File.Exists(IdentityPath))
            identity = System.Text.Json.JsonSerializer.Deserialize<AgentIdentity>(
                await File.ReadAllTextAsync(IdentityPath, ct), AgentJson.Options) ?? new AgentIdentity();
        else
            identity = new AgentIdentity();
        if (string.IsNullOrWhiteSpace(identity.DeviceId))
        {
            identity = identity with { DeviceId = Guid.NewGuid().ToString("N") };
            await SaveIdentityAsync(identity, ct);
        }
        return identity;
    }

    public Task SaveIdentityAsync(AgentIdentity identity, CancellationToken ct = default) =>
        AgentJson.WriteAtomicAsync(IdentityPath, identity, ct);

    public async Task<string?> LoadCredentialAsync(CancellationToken ct = default)
    {
        if (!File.Exists(CredentialPath)) return null;
        var encrypted = await File.ReadAllBytesAsync(CredentialPath, ct);
        var plain = MachineSecretProtector.Unprotect(encrypted);
        try { return Encoding.UTF8.GetString(plain); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task SaveCredentialAsync(string credential, CancellationToken ct = default)
    {
        var plain = Encoding.UTF8.GetBytes(credential);
        var encrypted = MachineSecretProtector.Protect(plain);
        var temp = CredentialPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, encrypted, ct);
            File.Move(temp, CredentialPath, overwrite: true);
            MachineSecretProtector.RestrictFileToSystemAndAdministrators(CredentialPath);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public async Task ClearCredentialAsync()
    {
        if (File.Exists(CredentialPath)) File.Delete(CredentialPath);
        await Task.CompletedTask;
    }
}
