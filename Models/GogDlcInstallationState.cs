using System.Text.Json.Serialization;

namespace Retromind.Models;

/// <summary>
/// Persisted state for an installed or incomplete GOG DLC.
/// The available DLC catalog remains remote data and is not stored here.
/// </summary>
public sealed class GogDlcInstallationState
{
    public string ProductId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incomplete { get; set; }
    public string? InstalledVersion { get; set; }
    public string? InstalledInstallerSignature { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstalledProviderSignature { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstalledLocalRevision { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalInstallPathHash { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallationReceipt { get; set; }
}
