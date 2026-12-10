using System.Text.Json.Serialization;

namespace MobySync.Models;

public class RegistryAuth
{
    /// <summary>Base64 "username:password". Absent when a credential helper keeps the credentials.</summary>
    [JsonPropertyName("auth")]
    public string? Auth { get; set; }

    /// <summary>OAuth refresh token some registries (e.g. Azure Container Registry) store instead of a password.</summary>
    [JsonPropertyName("identitytoken")]
    public string? IdentityToken { get; set; }
}
