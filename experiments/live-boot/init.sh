#!/bin/sh
# Register after the distro's existing hooks. Do not replace their ORDER.
case "$(cat /dis-profile)" in
    debian-live) dir=/scripts/init-premount ;;
    casper) dir=/scripts/casper-premount ;;
    *) exit 1 ;;
esac
mkdir -p "$dir" || exit 1
printf '\n. /dis-hook\n' >> "$dir/ORDER" || exit 1
exec /init "$@"
