using System.Text.Json;

namespace Cortex.Contained.Bridge.Security;

/// <summary>On-disk format of <see cref="SecretManager"/>'s DPAPI-encrypted secrets.</summary>
internal sealed class EncryptedSecrets
{
    public string? HubToken { get; set; }
    public Dictionary<string, string>? ApiKeys { get; set; }
    /// <summary>DPAPI-encrypted OAuth refresh tokens, keyed by provider name.</summary>
    public Dictionary<string, string>? RefreshTokens { get; set; }
    /// <summary>OAuth access-token expiry timestamps (Unix ms), keyed by provider name.</summary>
    public Dictionary<string, long>? TokenExpiries { get; set; }
    /// <summary>DPAPI-encrypted database encryption key (Base64-encoded 256-bit key).</summary>
    public string? DatabaseKey { get; set; }
    /// <summary>DPAPI-encrypted bcrypt password hash for Bridge web UI authentication.</summary>
    public string? PasswordHash { get; set; }
    /// <summary>DPAPI-encrypted Discord bot token.</summary>
    public string? DiscordBotToken { get; set; }
    /// <summary>DPAPI-encrypted per-tenant storage master keys (Base64-encoded 256-bit), keyed by tenant ID.</summary>
    public Dictionary<string, string>? TenantStorageKeys { get; set; }
    /// <summary>When each tenant's recovery kit was last exported (not secret), keyed by tenant ID.</summary>
    public Dictionary<string, DateTimeOffset>? TenantStorageKeyExports { get; set; }
    /// <summary>DPAPI-encrypted API key of the cortex-reranker sidecar (hex, 256-bit).</summary>
    public string? RerankerKey { get; set; }
    /// <summary>DPAPI-encrypted secret shared with the cortex-dialog sidecar (hex, 256-bit).</summary>
    public string? DialogKey { get; set; }

    /// <summary>Fields written by a newer Bridge; kept so a downgrade-and-save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
