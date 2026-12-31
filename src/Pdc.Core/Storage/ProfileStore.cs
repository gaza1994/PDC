using System.Text.Json;
using System.Text.Json.Serialization;
using Pdc.Core.Models;

namespace Pdc.Core.Storage;

public sealed class AppSettings
{
    public List<ServerProfile> Profiles { get; set; } = [];
    public string? LastProfileId { get; set; }
    /// <summary>Connect to the last used connection on startup when its secret is remembered.</summary>
    public bool AutoConnect { get; set; }
    public string? RemoteViewerPath { get; set; }
    public bool PreferWindowsTerminal { get; set; } = true;
    /// <summary>Default user for SSH into guests (Linux VMs / containers by IP).</summary>
    public string GuestSshUser { get; set; } = "root";
    /// <summary>Where to look for PDC updates (a folder, a web address or a GitHub repo). Empty: the one built in.</summary>
    public string? UpdateSource { get; set; }
    /// <summary>Docker machines PDC made, including one that's still being set up.</summary>
    public List<Docker.DockerMachine> DockerMachines { get; set; } = [];
    /// <summary>Where you're signed in to download private images. The tokens are in Credential Manager.</summary>
    public List<Docker.RegistryAccount> Registries { get; set; } = [];
    /// <summary>Whether AI apps can use PDC, which ones, and what they may do.</summary>
    public Mcp.McpSettings Mcp { get; set; } = new();
    /// <summary>The Claude model Ask PDC uses. Empty: the default one.</summary>
    public string? AskModel { get; set; }
}

/// <summary>Settings as JSON in %LOCALAPPDATA%\PDC\settings.json. Holds no secrets.</summary>
public sealed class ProfileStore(string? directory = null)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Directory { get; } = directory ?? PdcPaths.DataDir;

    public string FilePath => Path.Combine(Directory, "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch (JsonException) { }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
