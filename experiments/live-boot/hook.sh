# Sourced with proc, sysfs and devtmpfs ready. Never fall back to an
# unrelated disk if the protected source cannot be authenticated.
dis_fail() {
    echo "DISLIVE STOP $1" >/dev/console
    while :; do sleep 60; done
}
for dis_mod in loop fuse isofs sr_mod ata_piix ahci; do
    modprobe "$dis_mod" 2>/dev/null || :
done
dis_wait=0
while [ ! -b /dev/sr0 ]; do
    dis_wait=$((dis_wait+1))
    [ "$dis_wait" -lt 40 ] || dis_fail "no disc on sr0"
    sleep 1
done
[ -c /dev/fuse ] || dis_fail "FUSE missing in initramfs"
mkdir -p /run/dis-lazy || dis_fail "cannot create directory"
/dis-live --initramfs /dev/sr0 </dev/null >/dev/console 2>&1 &
dis_pid=$!
dis_wait=0
while [ ! -f /run/dis-lazy/system.iso ]; do
    kill -0 "$dis_pid" 2>/dev/null || dis_fail "reader unavailable"
    dis_wait=$((dis_wait+1))
    [ "$dis_wait" -lt 120 ] || dis_fail "timeout"
    sleep 1
done
dis_iso=/run/dis-lazy/system.iso
case "$(cat /dis-profile)" in
    alpine)
        mount -t iso9660 -o loop,ro "$dis_iso" /media/cdrom || dis_fail "cannot mount Alpine"
        [ -f /media/cdrom/apks/.boot_repository ] || dis_fail "missing APK repository"
        # OpenRC mounts a new /run during sysinit. Move the live mount
        # alongside the media tree before Alpine hands off to switch_root.
        mkdir -p /mnt/dis-live || dis_fail "missing mount point"
        mount -o move /run/dis-lazy /mnt/dis-live || dis_fail "moving ISO view"
        ;;
    debian-live)
        losetup -r /dev/loop0 "$dis_iso" || dis_fail "loop0 unavailable"
        ;;
    casper)
        LIVEMEDIA=$(losetup --find --show --read-only "$dis_iso") || dis_fail "loop unavailable"
        export LIVEMEDIA
        unset LIVEMEDIA_OFFSET
        ;;
    *) dis_fail "unsupported profile" ;;
esac
echo "DISLIVE ready $(cat /dis-profile)" >/dev/console
