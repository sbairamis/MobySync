namespace MobySync.Models;

public class RegistryCredentials
{
    public Dictionary<string, RegistryAuth> Auths { get; set; } = new();

    /// <summary>Credential helper ("docker-credential-&lt;name&gt;") that keeps the credentials of every registry.</summary>
    public string? CredsStore { get; set; }

    /// <summary>Credential helper per registry, taking precedence over <see cref="CredsStore"/>.</summary>
    public Dictionary<string, string> CredHelpers { get; set; } = new();
}
