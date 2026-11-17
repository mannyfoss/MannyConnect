# Test lab automation

Scripts for building MannyConnect's test VMs on Proxmox without clicking through Windows Setup. Nothing here
contains a password: `build-unattend-iso.sh` generates one per VM on the Proxmox host and keeps it only in
`/root/lab-credentials.txt` there.

| File | Purpose |
|---|---|
| `win11/autounattend.xml` | Windows 11 Pro (index 6 of the en-GB ISO): local admin `labadmin`, Remote Desktop with NLA |
| `server/autounattend.xml` | Windows Server evaluation: edition, computer name, virtio driver folder and NLA filled in per VM |
| `lab-setup.ps1` | First logon: guest tools, OpenSSH (key-only, using the lab key), private network profile, no sleep |
| `build-unattend-iso.sh` | Runs on the Proxmox host; builds `<vm>-unattend.iso` in the `backup` storage |

## Building a VM

On the Proxmox host, with these files in `/root/lab/src/` and the lab's public key in `/root/lab/src/authorized_keys`:

```bash
/root/lab/src/build-unattend-iso.sh srv2016 server 2 2k16 SRV2016 0   # name, template, index, drivers, computer name, NLA
qm create 102 ... --ide2 backup:iso/<windows>.iso,media=cdrom --ide0 backup:iso/virtio-win.iso,media=cdrom \
  --sata0 backup:iso/srv2016-unattend.iso,media=cdrom --boot "order=scsi0;ide2"
qm start 102; for i in $(seq 1 14); do sleep 1; qm sendkey 102 ret; done   # "Press any key to boot from CD"
```

Use `wiminfo <mounted iso>/sources/install.wim` (or `.esd`) to find the edition index.

## Lab network

VMs use `vmbr1` (10.99.0.0/24): DHCP and DNS from dnsmasq on the host, NAT to the internet, and no access to other
private networks (`/etc/network/lab-firewall.sh`). The host's spare port is part of `vmbr1`, so a test Mac can be
cabled straight in; a DHCP reservation without a gateway keeps the Mac's normal traffic on Wi‑Fi.

Never use real school accounts, hostnames or connection files in the lab.
