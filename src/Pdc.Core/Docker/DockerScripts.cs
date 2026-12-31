namespace Pdc.Core.Docker;

/// <summary>What PDC runs inside the Docker machine. All of it is safe to run more than once.</summary>
public static class DockerScripts
{
    /// <summary>Raise this when <see cref="Helpers"/> changes: PDC then updates machines it connects to.</summary>
    public const string HelpersVersion = "2";

    /// <summary>
    /// Runs a script from standard input as root. It's saved first, so nothing in it (apt, say) can
    /// swallow the rest of the script by reading standard input.
    /// </summary>
    public const string RunAsRoot = "sudo sh -c 'f=$(mktemp) && cat > $f && sh $f < /dev/null 2>&1; r=$?; rm -f $f; exit $r'";

    public static string Install(bool dataDisk) => $$"""
        set -e
        export DEBIAN_FRONTEND=noninteractive
        # An earlier try may have been cut off part-way.
        dpkg --configure -a
        apt-get -o DPkg::Lock::Timeout=300 update -q
        apt-get -o DPkg::Lock::Timeout=300 install -y -q ca-certificates curl qemu-guest-agent cloud-guest-utils
        systemctl start qemu-guest-agent || true
        install -m 0755 -d /etc/apt/keyrings
        curl -fsSL --retry 3 https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc
        chmod a+r /etc/apt/keyrings/docker.asc
        . /etc/os-release
        echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian $VERSION_CODENAME stable" > /etc/apt/sources.list.d/docker.list
        apt-get update -q
        apt-get install -y -q docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
        usermod -aG docker {{DockerMachine.UserName}}
        install -d -o {{DockerMachine.UserName}} -g {{DockerMachine.UserName}} /opt/stacks
        {{(dataDisk ? DataDisk : "")}}
        {{Helpers}}
        echo "Docker is installed."
        """;

    private const string DataDisk = """
        # The second disk, at /data. Only ever formatted when it's completely empty.
        disk=/dev/disk/by-id/scsi-0QEMU_QEMU_HARDDISK_drive-scsi1
        if [ -e $disk ]; then
          [ -n "$(blkid -o value -s TYPE $disk)" ] || mkfs.ext4 -q -L data $disk
          mkdir -p /data
          grep -q ' /data ' /etc/fstab || echo "UUID=$(blkid -o value -s UUID $disk) /data ext4 defaults,nofail,discard 0 2" >> /etc/fstab
          systemctl daemon-reload
          mountpoint -q /data || mount /data
        fi
        """;

    /// <summary>Small helpers PDC uses: a shell opener, a disk grower, and a week of usage figures.</summary>
    public static readonly string Helpers = $$"""
        # New cores arrive switched off on Debian: switch them on by themselves.
        cat > /etc/udev/rules.d/80-pdc-cores.rules <<'PDC'
        SUBSYSTEM=="cpu", ACTION=="add", TEST=="online", ATTR{online}=="0", ATTR{online}="1"
        PDC
        udevadm control --reload || true

        {{Tools("/usr/local/bin")}}

        cat > /usr/local/sbin/pdc-grow-disk <<'PDC'
        #!/bin/sh
        # Makes the system disk's partition and files use all of a disk that was just enlarged.
        set -e
        part=$(findmnt -no SOURCE /)
        name=$(basename "$(readlink -f "$part")")
        disk=$(lsblk -no PKNAME "$part" | head -1)
        growpart "/dev/$disk" "$(cat /sys/class/block/$name/partition)" || [ $? -eq 1 ]
        resize2fs "$part"
        PDC

        cat > /usr/local/sbin/pdc-usage <<'PDC'
        #!/bin/sh
        # Once a minute: time, busy cores x100, cores, memory used and total, disk used and total (kB).
        # Kept for a week, so PDC can give advice even though it isn't always open.
        log=/var/lib/pdc/usage; mkdir -p /var/lib/pdc
        cpu() { awk '/^cpu /{t=0; for(n=2;n<=9;n++) t+=$n; print t, $5+$6}' /proc/stat; }
        set -- $(cpu)
        while sleep 60; do
          t=$1; i=$2; set -- $(cpu); n=$(nproc)
          b=$(awk -v t=$(($1-t)) -v i=$(($2-i)) -v n=$n 'BEGIN{print (t>0 ? int((t-i)*n*100/t) : 0)}')
          m=$(awk '/^MemTotal/{t=$2} /^MemAvailable/{a=$2} END{print t-a, t}' /proc/meminfo)
          d=$(df -kP / | awk 'NR==2{print $3, $3+$4}')
          echo "$(date +%s) $b $n $m $d" >> $log
          [ $(wc -l < $log) -lt 11500 ] || { tail -n 10080 $log > $log.new && mv $log.new $log; }
        done
        PDC

        cat > /etc/systemd/system/pdc-usage.service <<'PDC'
        [Unit]
        Description=Usage figures for PDC
        [Service]
        ExecStart=/usr/local/sbin/pdc-usage
        Restart=always
        Nice=19
        [Install]
        WantedBy=multi-user.target
        PDC
        chmod 755 /usr/local/bin/pdc-shell /usr/local/bin/pdc-logs /usr/local/sbin/pdc-grow-disk /usr/local/sbin/pdc-usage
        # Version 1 lost the CPU figure into files called "0". Clear those up, and the lines without it.
        if [ "$(cat /etc/pdc-docker 2>/dev/null)" = 1 ]; then
          systemctl stop pdc-usage || true
          rm -f /0 /home/pdc/0
          if [ -f /var/lib/pdc/usage ]; then awk 'NF==7' /var/lib/pdc/usage > /var/lib/pdc/usage.new && mv /var/lib/pdc/usage.new /var/lib/pdc/usage; fi
        fi
        systemctl daemon-reload
        systemctl enable -q pdc-usage
        systemctl restart pdc-usage
        echo 2 > /etc/pdc-docker
        """;

    /// <summary>What opens a container's shell and logs in a terminal.</summary>
    private static string Tools(string folder) => $$"""
        cat > {{folder}}/pdc-shell <<'PDC'
        #!/bin/sh
        # pdc-shell CONTAINER: the best shell the container has.
        if docker exec "$1" bash -c true 2>/dev/null; then exec docker exec -it "$1" bash; fi
        if docker exec "$1" sh -c true 2>/dev/null; then exec docker exec -it "$1" sh; fi
        echo "This container has no shell. Some images leave it out on purpose."
        printf 'Press Enter to close. '; read x
        PDC

        cat > {{folder}}/pdc-logs <<'PDC'
        #!/bin/sh
        # pdc-logs CONTAINER: recent output, then live.
        docker logs -f --tail 500 "$1"
        printf '\n[The container has stopped. Press Enter to close.] '; read x
        PDC
        """;

    // ---------------------------------------------------------------- machines you already had

    /// <summary>Where PDC's two little tools go on a machine it didn't make: in its own folder, and nothing else.</summary>
    public const string OwnFolder = ".pdc";
    public const string OwnVersion = "1";

    public static readonly string OwnHelpers = $$"""
        set -e
        mkdir -p "$HOME/{{OwnFolder}}"
        cd "$HOME/{{OwnFolder}}"
        {{Tools(".")}}
        chmod 755 pdc-shell pdc-logs
        echo {{OwnVersion}} > version
        """;

    private const string NeedsDocker = """
        command -v docker > /dev/null || { echo "Docker isn't installed on that machine."; exit 1; }
        docker info > /dev/null 2>&1 || { echo "Docker is installed there, but isn't running."; exit 1; }
        docker compose version > /dev/null 2>&1 || { echo "That machine needs Docker's Compose plugin. It's usually called docker-compose-plugin."; exit 1; }
        """;

    /// <summary>Whether PDC can use this machine. Changes nothing.</summary>
    public const string Check = NeedsDocker + "\necho ok\n";

    /// <summary>What a machine prints once PDC's key is in, followed by its SSH identity.</summary>
    public const string LetIn = "PDC can sign in now.";

    /// <summary>Run as root on a machine you already have: checks it can be used, then allows PDC's key.</summary>
    public static string LetInScript(string publicKey) => $$"""
        [ "$(id -u)" = 0 ] || { echo "This has to be run as root."; exit 1; }
        {{NeedsDocker}}
        PATH="$PATH:/usr/sbin:/sbin"
        command -v sshd > /dev/null || { echo "That machine has no SSH server. Install openssh-server on it first."; exit 1; }
        if sshd -T 2>/dev/null | grep -qi '^permitrootlogin no'; then echo "Its SSH server doesn't let root sign in. Set PermitRootLogin to prohibit-password in /etc/ssh/sshd_config, then restart ssh."; exit 1; fi
        umask 077
        d=$(eval echo ~root)/.ssh
        f=$d/authorized_keys
        mkdir -p "$d"
        if ! grep -qF '{{publicKey}}' "$f" 2>/dev/null; then
          # A last line without its line ending would swallow the new one.
          if [ -s "$f" ] && [ -n "$(tail -c 1 "$f")" ]; then echo >> "$f"; fi
          echo '{{publicKey}}' >> "$f"
        fi
        if command -v restorecon > /dev/null; then restorecon -R "$d" > /dev/null 2>&1 || true; fi
        echo "{{LetIn}}"
        cat /etc/ssh/ssh_host_*_key.pub 2>/dev/null || true
        """;

    /// <summary>The same as one line to paste into any shell on the machine.</summary>
    public static string LetInCommand(string publicKey) =>
        $"echo {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(LetInScript(publicKey).ReplaceLineEndings("\n")))} | base64 -d | $(command -v sudo) sh";

    /// <summary>Takes PDC's key and folder away again, leaving everything else.</summary>
    public static string LeaveScript(string publicKey) => $$"""
        f=$HOME/.ssh/authorized_keys
        if [ -n '{{publicKey}}' ] && [ -e "$f" ]; then
          # Next to the file, so there's sure to be room to write it back. 1 only means no other keys are left.
          t=$(umask 077; mktemp "$f.XXXXXX") || exit 1
          grep -vF '{{publicKey}}' "$f" > "$t"
          if [ $? -gt 1 ]; then rm -f "$t"; echo "Its list of keys couldn't be read or copied, so it was left as it is."; exit 1; fi
          # Written into the same file, so its owner and permissions stay.
          if ! cat "$t" > "$f"; then echo "Its list of keys couldn't be saved. The whole list is in $t."; exit 1; fi
          rm -f "$t"
        fi
        rm -rf "$HOME/{{OwnFolder}}"
        """;

    /// <summary>How full the disk with Docker's files is, in percent.</summary>
    public const string DiskFull = "df -kP \"$(docker info -f '{{.DockerRootDir}}' 2>/dev/null)\" 2>/dev/null | awk 'NR==2{print int($3*100/($3+$4))}'";

    /// <summary>The week's figures, in blocks of ten minutes: highest memory, average CPU, latest disk.</summary>
    public const string ReadUsage =
        "awk '{b=int($1/600); if(b!=p){if(p)print p*600,c/k,n,m,mt,d,dt; p=b;c=0;k=0;m=0} c+=$2;k++;n=$3;if($4>m)m=$4;mt=$5;d=$6;dt=$7} END{if(k)print p*600,c/k,n,m,mt,d,dt}' /var/lib/pdc/usage 2>/dev/null; true";

    /// <summary>
    /// Prints figures every few seconds until the connection closes: a "c" line per running container,
    /// an "h" line for the machine, then ".".
    /// </summary>
    public const string Watch = """
        cpu() { awk '/^cpu /{t=0; for(n=2;n<=9;n++) t+=$n; print t, $5+$6}' /proc/stat; }
        set -- $(cpu)
        while :; do
          docker stats --no-stream --no-trunc --format 'c {{.ID}} {{.CPUPerc}} {{.MemUsage}}' < /dev/null 2>/dev/null
          t=$1; i=$2; sleep 1; set -- $(cpu); n=$(nproc)
          b=$(awk -v t=$(($1-t)) -v i=$(($2-i)) -v n=$n 'BEGIN{print (t>0 ? int((t-i)*n*100/t) : 0)}')
          echo "h $(date +%s) $b $n $(awk '/^MemTotal/{t=$2} /^MemAvailable/{a=$2} END{print t-a, t}' /proc/meminfo) $(df -kP / | awk 'NR==2{print $3, $3+$4}')" || exit
          echo . || exit
          sleep 2
        done
        """;

    /// <summary>Switches on memory and cores that have arrived but are waiting.</summary>
    public const string OnlineEverything = """
        for f in /sys/devices/system/memory/memory*/state; do grep -q offline $f 2>/dev/null && echo online > $f; done
        for f in /sys/devices/system/cpu/cpu*/online; do [ "$(cat $f)" = 1 ] || echo 1 > $f; done
        true
        """;
}
