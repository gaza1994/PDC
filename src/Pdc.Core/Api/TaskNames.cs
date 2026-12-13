namespace Pdc.Core.Api;

/// <summary>Plain-English names for PVE task types, as the web UI's task list would describe them.</summary>
public static class TaskNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["qmstart"] = "Start VM", ["qmstop"] = "Stop VM", ["qmshutdown"] = "Shut down VM", ["qmreboot"] = "Reboot VM",
        ["qmreset"] = "Reset VM", ["qmsuspend"] = "Suspend VM", ["qmresume"] = "Resume VM", ["qmpause"] = "Pause VM",
        ["qmcreate"] = "Create VM", ["qmclone"] = "Clone VM", ["qmdestroy"] = "Delete VM", ["qmconfig"] = "Change VM settings",
        ["qmsnapshot"] = "Snapshot VM", ["qmrollback"] = "Roll back VM", ["qmdelsnapshot"] = "Delete VM snapshot",
        ["qmigrate"] = "Migrate VM", ["qmtemplate"] = "Convert VM to template", ["qmmove"] = "Move VM disk",
        ["vzstart"] = "Start CT", ["vzstop"] = "Stop CT", ["vzshutdown"] = "Shut down CT", ["vzreboot"] = "Reboot CT",
        ["vzsuspend"] = "Suspend CT", ["vzresume"] = "Resume CT",
        ["vzcreate"] = "Create CT", ["vzclone"] = "Clone CT", ["vzdestroy"] = "Delete CT",
        ["vzsnapshot"] = "Snapshot CT", ["vzrollback"] = "Roll back CT", ["vzdelsnapshot"] = "Delete CT snapshot",
        ["vzmigrate"] = "Migrate CT", ["vztemplate"] = "Convert CT to template", ["move_volume"] = "Move CT volume",
        ["resize"] = "Resize disk", ["vzdump"] = "Backup", ["qmrestore"] = "Restore VM", ["vzrestore"] = "Restore CT",
        ["vncproxy"] = "Console", ["vncshell"] = "Host shell", ["termproxy"] = "Terminal", ["spiceproxy"] = "SPICE console",
        ["spiceshell"] = "Host shell (SPICE)",
        ["startall"] = "Start all guests", ["stopall"] = "Stop all guests", ["migrateall"] = "Migrate all guests",
        ["aptupdate"] = "Update package database", ["download"] = "Download", ["imgdel"] = "Delete image",
        ["imgcopy"] = "Copy image", ["srvreload"] = "Reload service", ["srvrestart"] = "Restart service",
        ["srvstart"] = "Start service", ["srvstop"] = "Stop service", ["zfscreate"] = "Create ZFS pool",
        ["cephcreateosd"] = "Create Ceph OSD", ["reboot"] = "Reboot node", ["shutdown"] = "Shut down node",
    };

    /// <summary>"Start VM 101", "Host shell", "Download debian-12.tar.zst"...</summary>
    public static string Describe(string type, string id)
    {
        var name = Names.TryGetValue(type, out var n) ? n : type;
        return string.IsNullOrEmpty(id) ? name : $"{name} {id}";
    }

    /// <summary>The guest a task is about, if its id is a VMID.</summary>
    public static int? GuestId(string id) => int.TryParse(id, out var v) && v >= 100 ? v : null;

    /// <summary>Type and id from a UPID: "UPID:node:pid:pstart:starttime:type:id:user:".</summary>
    public static (string Type, string Id) FromUpid(string upid)
    {
        var p = upid.Split(':');
        return p.Length > 7 ? (p[5], p[6]) : ("", "");
    }
}
