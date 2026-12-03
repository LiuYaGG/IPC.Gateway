using System.Security.Cryptography;
using System.Text.Json;

namespace IPC.Gateway.WebHost;

internal sealed record AiPluginProbeResult(bool Native, bool Structured)
{
    public bool Verified => Native || Structured;
}

internal sealed class GatewayAiPluginCompatibility(GatewayAiPluginStore store, ILogger<GatewayAiPluginCompatibility> log)
{
    private sealed record Verification(string Fingerprint, AiPluginProbeResult Result, DateTimeOffset CheckedAt);
    private readonly object _sync = new();
    private Dictionary<string, Verification>? _verifications;
    private string StatePath => Path.Combine(store.Root, "model-compatibility.json");

    public IReadOnlyList<AiInstalledPlugin> Installed() => store.List().Where(p => p.Enabled && store.IsIntact(p)).ToArray();

    public IReadOnlyList<AiInstalledPlugin> Match(AiProviderSetting provider, IReadOnlyList<AiInstalledPlugin> installed)
    {
        if (!provider.Enabled || installed.Count == 0) return [];
        Verification? check;
        lock (_sync) GetVerifications().TryGetValue(provider.Id, out check);
        if (check is not { Result.Verified: true } || check.Fingerprint != Fingerprint(provider)) return [];

        return installed.Where(plugin => Matches(plugin.Manifest)).OrderByDescending(plugin =>
                (plugin.Manifest.ProviderPresets?.Length > 0 ? 2 : 0) + (plugin.Manifest.Protocols?.Length > 0 ? 1 : 0))
            .ThenBy(plugin => plugin.Manifest.Id, StringComparer.Ordinal)
            .DistinctBy(plugin => plugin.Manifest.Format, StringComparer.Ordinal).ToArray();

        bool Matches(AiPluginManifest manifest) =>
            (manifest.ProviderPresets is not { Length: > 0 } presets || presets.Contains(provider.PresetId, StringComparer.Ordinal)) &&
            (manifest.Protocols is not { Length: > 0 } protocols || protocols.Contains(provider.Protocol, StringComparer.Ordinal)) &&
            (provider.Capabilities.Tools ? check.Result.Native && manifest.ToolCalling is "native" or "either" :
                check.Result.Structured && manifest.ToolCalling is "structured" or "either");
    }

    public void Record(AiProviderSetting provider, AiPluginProbeResult result)
    {
        lock (_sync)
        {
            var next = new Dictionary<string, Verification>(GetVerifications(), StringComparer.Ordinal)
            {
                [provider.Id] = new(Fingerprint(provider), result, DateTimeOffset.UtcNow)
            };
            foreach (var id in next.OrderByDescending(pair => pair.Value.CheckedAt).Skip(64).Select(pair => pair.Key).ToArray())
                next.Remove(id);
            Directory.CreateDirectory(store.Root);
            string temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next, GatewayAiFileGenerators.Json));
                File.Move(temporary, StatePath, overwrite: true);
                _verifications = next;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private Dictionary<string, Verification> GetVerifications()
    {
        if (_verifications != null) return _verifications;
        try
        {
            if (File.Exists(StatePath))
            {
                using var state = File.OpenRead(StatePath);
                if (state.Length <= 128 * 1024)
                {
                    var entries = JsonSerializer.Deserialize<Dictionary<string, Verification>>(state, GatewayAiFileGenerators.Json);
                    return _verifications = entries?.Where(pair => pair.Value?.Result != null)
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { log.LogWarning(error, "Unable to read the AI tool compatibility results."); }
        return _verifications = new(StringComparer.Ordinal);
    }

    private static string Fingerprint(AiProviderSetting provider) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            provider.Id, provider.PresetId, provider.Protocol, provider.Endpoint, provider.Model, provider.Scope,
            provider.AuthType, provider.Secret, provider.Capabilities,
            options = provider.Options.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        }, GatewayAiFileGenerators.Json)));
}
