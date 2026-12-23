# Sourced by Ubuntu Server 26.04.1's casper-premount ORDER.
# Preserve the original hooks, then supply a verified read-only loop device.
/scripts/casper-premount/10driver_updates "$@"
[ -e /conf/param.conf ] && . /conf/param.conf
/scripts/casper-premount/20iso_scan "$@"
[ -e /conf/param.conf ] && . /conf/param.conf

dis_stop() {
    while :; do panic "Disc Image Studio: $1"; done
}
echo 'Disc Image Studio: restoring Ubuntu Server from the optical disc to RAM.'
while read -r dis_key dis_amount dis_unit; do
    if [ "$dis_key" = MemTotal: ] && [ "$dis_amount" -lt 4500000 ]; then
        dis_stop "Use at least 5 GiB RAM for this DVD"
    fi
done < /proc/meminfo
modprobe loop
udevadm settle
mkdir -p /run/dis-ram || dis_stop "No RAM directory"
mount -t tmpfs -o size=2820m,mode=0700,nosuid,nodev,noexec tmpfs /run/dis-ram || dis_stop "Cannot mount tmpfs"
dis_iso=/run/dis-ram/ubuntu.iso
dis_ok=
for dis_dev in /dev/sr*; do
    [ -b "$dis_dev" ] || continue
    if /usr/bin/dis-restore "$dis_dev" > "$dis_iso"; then
        dis_ok=yes
        break
    fi
done
[ "$dis_ok" = yes ] || dis_stop "No verified disc image. Check the DVD and free RAM."
LIVEMEDIA=$(losetup --find --show --read-only "$dis_iso") || dis_stop "No loop device"
[ -b "$LIVEMEDIA" ] || dis_stop "Loop setup failed"
export LIVEMEDIA
unset LIVEMEDIA_OFFSET
echo "Disc Image Studio: verified Ubuntu DVD on $LIVEMEDIA"
