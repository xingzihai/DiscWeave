# Sourced by the validated Ubuntu casper-premount stage.
/scripts/casper-premount/10driver_updates "$@"
[ -e /conf/param.conf ] && . /conf/param.conf
/scripts/casper-premount/20iso_scan "$@"
[ -e /conf/param.conf ] && . /conf/param.conf

dis_abort() {
    while :; do panic "Disc Image Studio: $1"; done
}
modprobe fuse 2>/dev/null || [ -c /dev/fuse ] || dis_abort "FUSE unavailable"
udevadm settle
[ -b /dev/sr0 ] || dis_abort "No DVD on sr0"
mkdir -m 0700 /run/dis-lazy || dis_abort "Cannot set up ISO view"
/usr/bin/dis-stream --initramfs /dev/sr0 </dev/null >/dev/console 2>&1 &
dis_pid=$!
dis_tries=0
while [ ! -f /run/dis-lazy/ubuntu.iso ]; do
    kill -0 "$dis_pid" 2>/dev/null || dis_abort "Failed to open verified DVD"
    dis_tries=$((dis_tries+1))
    [ "$dis_tries" -lt 90 ] || dis_abort "Timeout opening DVD"
    sleep 1
done
modprobe loop
LIVEMEDIA=$(losetup --find --show --read-only /run/dis-lazy/ubuntu.iso) || dis_abort "No loop device"
export LIVEMEDIA
unset LIVEMEDIA_OFFSET
echo "Disc Image Studio: read-only on-demand Ubuntu ISO ready on $LIVEMEDIA"
