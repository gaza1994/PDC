namespace Pdc.Core.Docker;

/// <summary>What the setup screen asked for.</summary>
public sealed class DockerSetupOptions
{
    public string Name { get; set; } = "docker";
    public string Node { get; set; } = "";
    public int Cores { get; set; } = 2;
    public int MemoryGb { get; set; } = 4;
    public int DiskGb { get; set; } = 40;
    public string Storage { get; set; } = "";
    /// <summary>Optional second disk, mounted at /data.</summary>
    public string? DataStorage { get; set; }
    public int DataGb { get; set; }
    public bool BackUpData { get; set; }
    public string Bridge { get; set; } = "vmbr0";
    public bool StartOnBoot { get; set; } = true;
    /// <summary>"192.168.1.45/24", or empty for DHCP.</summary>
    public string? StaticAddress { get; set; }
    public string? Gateway { get; set; }
    /// <summary>Where the Debian image is kept.</summary>
    public string ImageStorage { get; set; } = "local";
    /// <summary>The user agreed to let <see cref="ImageStorage"/> hold importable images.</summary>
    public bool EnableImport { get; set; }
    /// <summary>"" for none, "job:ID" to use an existing job, "new:STORAGE" to make a nightly one.</summary>
    public string Backup { get; set; } = "";
}

/// <summary>
/// A Docker machine PDC manages, saved in settings.json. Setup progress is part of it, so a setup
/// that was interrupted can carry on. The private key is in Windows Credential Manager, not here.
/// </summary>
public sealed class DockerMachine
{
    public const string UserName = "pdc";
    public const string Marker = "PDC Docker machine ";

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ProfileId { get; set; } = "";
    public string Name { get; set; } = "docker";
    public string Node { get; set; } = "";
    public int VmId { get; set; }
    public string? Address { get; set; }
    public string PublicKey { get; set; } = "";
    /// <summary>"type key" lines for the VM's SSH identity, read from its own boot output.</summary>
    public List<string> HostKeys { get; set; } = [];
    public bool Ready { get; set; }
    /// <summary>How many setup steps have finished.</summary>
    public int StepsDone { get; set; }
    /// <summary>A PVE task that was running when this was saved.</summary>
    public string? PendingTask { get; set; }
    /// <summary>The boot output was already watched once without finding an address.</summary>
    public bool AddressMissed { get; set; }
    public string? BackupNote { get; set; }
    /// <summary>One you already had, which PDC only signs in to. It never changes that VM or installs services on it.</summary>
    public bool Added { get; set; }
    /// <summary>Who PDC signs in as, and on which port.</summary>
    public string User { get; set; } = UserName;
    public int Port { get; set; } = 22;
    /// <summary>The one being shown, when a host has several.</summary>
    public bool Current { get; set; }
    /// <summary>What the registries said about each image, so they're only asked now and then.</summary>
    public Dictionary<string, ImageCheck> ImageChecks { get; set; } = [];
    public DockerSetupOptions Setup { get; set; } = new();

    /// <summary>In the VM's notes. PDC only ever deletes a VM that carries it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Note => Marker + Id;
}
