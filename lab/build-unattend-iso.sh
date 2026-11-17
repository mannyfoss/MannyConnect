#!/bin/sh
# Runs on the Proxmox host. Builds a small ISO with a filled-in autounattend.xml, lab-setup.ps1 and the lab SSH key.
# Usage: build-unattend-iso.sh <vm-name> <template: win11|server> [index] [driverdir] [computername] [nla 0|1]
# Passwords are generated here and kept only in /root/lab-credentials.txt (mode 600): "<vm-name> <user> <password>".
set -e
umask 077
NAME=$1 TEMPLATE=$2 INDEX=${3:-6} DRIVERDIR=${4:-w11} COMPUTER=${5:-$(echo "$1" | tr a-z A-Z)} NLA=${6:-1}
SRC=/root/lab/src
USER=Administrator; [ "$TEMPLATE" = win11 ] && USER=labadmin
CREDS=/root/lab-credentials.txt; touch $CREDS
grep -q "^$NAME " $CREDS || echo "$NAME $USER Lab-$(openssl rand -base64 24 | tr -dc A-Za-z0-9 | head -c 16)" >> $CREDS
PW=$(awk -v n="$NAME" '$1 == n {print $3}' $CREDS)
B=$(mktemp -d)
sed -e "s/__PASSWORD__/$PW/g" -e "s/__INDEX__/$INDEX/g" -e "s/__DRIVERDIR__/$DRIVERDIR/g" \
    -e "s/__COMPUTERNAME__/$COMPUTER/g" -e "s/__NLA__/$NLA/g" "$SRC/$TEMPLATE/autounattend.xml" > "$B/autounattend.xml"
cp "$SRC/lab-setup.ps1" "$B/"; cp "$SRC/authorized_keys" "$B/authorized_keys"
genisoimage -quiet -J -r -V UNATTEND -o "/backup/pve/template/iso/$NAME-unattend.iso" "$B"
rm -rf "$B"
echo "built /backup/pve/template/iso/$NAME-unattend.iso for $COMPUTER ($TEMPLATE, index $INDEX, drivers $DRIVERDIR, NLA $NLA)"
