using Microsoft.UI.Xaml;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    /// <summary>
    /// New VM from a cloud image: downloads the image to a storage with the Import content type
    /// (once), creates a VM that imports it as its boot disk, adds a cloud-init drive, grows the disk,
    /// and optionally turns it into a template.
    /// </summary>
    public static async Task CloudImageVmAsync(XamlRoot root)
    {
        if (State.Client is not { } client) return;
        var node = State.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
        if (node is null) { State.Error("Cloud image", "No node is online."); return; }
        int nextId;
        try { nextId = await client.GetNextIdAsync(); } catch { nextId = 100; }
        var imageOpts = CloudInit.Images.Select((i, idx) => (idx.ToString(), i.Name)).Append(("custom", "Other (enter a URL)")).ToList();

        var form = await Form.ShowAsync(root, "New VM from cloud image",
        [
            new Field("image", "Image", FieldKind.Choice) { Options = imageOpts, Default = "0", Group = "IMAGE" },
            new Field("url", "Image URL") { ShowIf = ("image", ["custom"]), Placeholder = "https://…/image.qcow2" },
            new Field("importstorage", "Download to", FieldKind.Choice)
            {
                Required = true, Hint = "A storage with the Import content type. The image is downloaded once and reused.",
                LoadOptions = async () => (await client.GetStoragesAsync(node, "import")).Select(s => (s.Storage, s.Storage)).ToList(),
            },
            new Field("vmid", "VM ID", FieldKind.Number) { Default = nextId.ToString(), Required = true, Group = "VM" },
            new Field("name", "Name") { Required = true, Placeholder = "web1" },
            new Field("storage", "Disk storage", FieldKind.Choice)
            {
                Required = true,
                LoadOptions = async () => (await client.GetStoragesAsync(node, "images")).Select(s => (s.Storage, s.Storage)).ToList(),
            },
            new Field("size", "Disk size (GiB)", FieldKind.Number) { Default = "20", Hint = "Cloud images are 2–3 GiB; the disk is grown to this size and the guest expands its filesystem on first boot." },
            new Field("cores", "Cores", FieldKind.Number) { Default = "2" },
            new Field("memory", "Memory (MiB)", FieldKind.Number) { Default = "2048" },
            new Field("bridge", "Bridge", FieldKind.Choice)
            {
                Default = "vmbr0",
                LoadOptions = async () => (await client.GetBridgesAsync(node)).Select(b => (b, b)).ToList(),
            },
            new Field("ciuser", "User", FieldKind.Text) { Group = "CLOUD-INIT", Placeholder = "the image's default (debian, ubuntu…)" },
            new Field("sshkeys", "SSH public keys", FieldKind.Multiline) { Default = DefaultSshKey() ?? "", Hint = "Your key from ~/.ssh is filled in if you have one." },
            new Field("mode", "IPv4", FieldKind.Choice) { Options = [("dhcp", "DHCP"), ("static", "Static")], Default = "dhcp" },
            new Field("ip", "Address (CIDR)") { ShowIf = ("mode", ["static"]), Placeholder = "192.168.1.50/24" },
            new Field("gw", "Gateway") { ShowIf = ("mode", ["static"]) },
            new Field("template", "Make it a template (clone VMs from it)", FieldKind.Bool) { Default = "0" },
            new Field("start", "Start when done", FieldKind.Bool) { Default = "0" },
        ], null, "Create",
        $"On {node}. Needs a storage with the \"Import\" content type (PVE 8.4 or later); turn it on for a directory storage such as \"local\" on the Datacenter page if the list is empty.",
        validate: f => f.GetValueOrDefault("image") == "custom" && string.IsNullOrWhiteSpace(f.GetValueOrDefault("url")) ? "Enter the image URL." : null);
        if (form is null) return;

        string F(string k, string fallback = "") => form.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : fallback;
        CloudImage image = F("image", "0") == "custom"
            ? new CloudImage("Custom", F("url"), CloudInit.ImportFileName(F("url")))
            : CloudInit.Images[int.Parse(F("image", "0"))];
        var importStorage = F("importstorage");
        var importVolume = $"{importStorage}:import/{image.FileName}";
        var vmid = (int)double.Parse(F("vmid", nextId.ToString()), System.Globalization.CultureInfo.InvariantCulture);
        var name = F("name");

        // 1. Download the image unless it's already there.
        try
        {
            var have = await client.GetStorageContentAsync(node, importStorage, "import");
            if (!have.Any(i => i.VolId == importVolume))
            {
                if (!await State.RunTaskAsync($"Download {image.Name}", c => c.DownloadUrlAsync(node, importStorage, "import", image.Url, image.FileName))) return;
            }
        }
        catch (Exception ex) { State.Error("Cloud image", ex.Message); return; }

        // 2. Create the VM importing it.
        var ip = F("mode", "dhcp") == "static" ? CloudInit.IpConfig(F("ip"), F("gw"), null, null) : "ip=dhcp";
        var create = CloudInit.VmFromImage(vmid, name, importVolume, F("storage"), (int)double.Parse(F("cores", "2"), System.Globalization.CultureInfo.InvariantCulture),
            (int)double.Parse(F("memory", "2048"), System.Globalization.CultureInfo.InvariantCulture), F("bridge", "vmbr0"), F("ciuser"), F("sshkeys"), ip, image.OsType);
        if (!await State.RunTaskAsync($"Create {name} from {image.Name}", c => c.CreateQemuAsync(node, create))) return;

        var g = new Guest { Type = GuestType.Qemu, VmId = vmid, Node = node, Name = name, Status = "stopped" };
        // 3. Grow the disk.
        if (double.TryParse(F("size"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var size) && size > 0)
        {
            try { await client.ResizeDiskAsync(g, "scsi0", $"{(int)size}G"); }
            catch (Exception ex) { State.Error("Grow disk", $"{ex.Message} The VM was created; grow the disk on its Hardware tab."); }
        }
        // 4. Template or start.
        if (F("template") == "1") await State.RunTaskAsync($"Convert {name} to template", c => c.ConvertToTemplateAsync(g));
        else if (F("start") == "1") await State.RunTaskAsync($"Start {name}", c => c.GuestActionAsync(g, "start"));
        await State.RefreshAsync();
    }
}
