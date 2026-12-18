#!/usr/bin/env bash
#
# Makes small real arrays with the tools of Linux and saves every member as an image, next to what the tools say about it:
#
#   <out>/<array>/<n>.img.gz       the members in the order they were given to the tool
#   <out>/<array>/expected.json    partitions, members with their memberships (read by MetadataTests), checksums of the files inside, raw reports
#
# Needs root, loop devices and the md, dm and btrfs modules: meant for a throw-away machine (ubuntu-latest of GitHub), never for a computer with arrays of
# its own. An array that cannot be made (no zfs module, say) is reported and left out.
#
#   sudo apt-get install -y mdadm lvm2 btrfs-progs zfsutils-linux jq
#   sudo tests/fixtures/build-fixtures.sh [<out>]
#
set -euo pipefail
shopt -s inherit_errexit

readonly self=$(readlink -f "$0")
readonly sections=(md-raid1-090 md-raid1-10 md-raid1-12 md-raid5 md-raid6 md-raid10 ddf-raid5 imsm-raid5 lvm nas zfs-raidz1 btrfs-raid1)
readonly volume_group=fixture_vg
readonly pool=fixture_pool

# Intel RST on loop devices: no platform, and the name of the device in place of a serial number. mdmon must see both, so it is not started by systemd.
export IMSM_NO_PLATFORM=1 IMSM_DEVNAME_AS_SERIAL=1 MDADM_NO_SYSTEMCTL=1
export LC_ALL=C TZ=UTC

# ---- All arrays, each in a process of its own (so that "set -e" holds inside and a failure ends only this one) ----------------------------------------

build_all() {
  local out=$1 name made=() left_out=()
  if [[ $EUID -ne 0 ]]; then
    echo "This needs root (loop devices, md, mount)." >&2
    exit 1
  fi

  mkdir -p "$out"
  for name in "${sections[@]}"; do
    echo "== $name"
    if timeout --kill-after=60 300 "$BASH" "$self" --section "$name" "$out"; then
      made+=("$name")
    else
      echo "::warning::fixture $name could not be made"
      left_out+=("$name")
    fi
  done

  echo
  echo "made: ${made[*]:-none}"
  echo "left out: ${left_out[*]:-none}"
  du -sh "$out"
  if [[ -n ${SUDO_UID:-} ]]; then
    chown -R "$SUDO_UID:${SUDO_GID:-$SUDO_UID}" "$out"
  fi

  [[ ${#made[@]} -gt 0 ]]
}

# ---- What is in use, and how it is given back -----------------------------------------------------------------------------------------------------------

work=
disks=()    # the loop devices
images=()   # the files behind them
arrays=()   # md devices, the outermost last

# LVM waits for udev, so its volumes go while udev still works.
cleanup() {
  set +e
  udevadm control --start-exec-queue
  mountpoint -q "$work/mnt" && umount "$work/mnt"
  if vgs "${lvm_options[@]}" "$volume_group"; then
    vgchange "${lvm_options[@]}" -an "$volume_group"
  fi
  zpool list "$pool" && zpool export -f "$pool"
  hold_udev
  stop_arrays
  detach
  udevadm control --start-exec-queue
  systemctl unset-environment IMSM_NO_PLATFORM IMSM_DEVNAME_AS_SERIAL
  rm -rf "$work"
} &>/dev/null

stop_arrays() {
  local index
  for ((index = ${#arrays[@]} - 1; index >= 0; index--)); do
    mdadm --stop "${arrays[index]}"
  done
  arrays=()
}

detach() {
  local disk
  for disk in "${disks[@]}"; do
    losetup --detach "$disk"
  done
  disks=()
}

# From here on nobody but this script touches the disks: udev would put an array together again as soon as it is stopped. No command of LVM that activates
# or deactivates something may follow.
hold_udev() {
  udevadm settle || true
  udevadm control --stop-exec-queue || true
}

# ---- Disks and files ------------------------------------------------------------------------------------------------------------------------------------

# make_images <count> <MiB>
make_images() {
  local index
  for ((index = 0; index < $1; index++)); do
    images+=("$work/$index.img")
    truncate --size "$2M" "$work/$index.img"
  done
}

attach() {
  local image
  for image in "${images[@]}"; do
    disks+=("$(losetup --find --show --partscan "$image")")
  done
  udevadm settle || true
}

# fill <device or empty> : a file system with about 8 MB of files, and their checksums. Little of it is random, so that the images stay small when packed.
fill() {
  local folder=$work/mnt index file
  mkdir -p "$folder"
  if [[ -n $1 ]]; then
    mount -o noatime "$1" "$folder"
  fi

  mkdir -p "$folder/Documents" "$folder/Photos"
  head -c 1M /dev/urandom >"$folder/Photos/random.bin"
  seq 1 400000 >"$folder/Documents/numbers.txt"
  for ((index = 0; index < 70000; index++)); do
    echo "Line $index of a text that ThixRescue will have to find again."
  done >"$folder/Documents/long.txt"
  echo "Hello from $name" >"$folder/hello.txt"
  sync
  (
    cd "$folder"
    find . -type f -printf '%P\n' | sort | while read -r file; do
      jq -n --arg name "$file" --arg sha256 "$(sha256sum "$file" | cut -d ' ' -f 1)" --argjson size "$(stat -c %s "$file")" '{name: $name, size: $size, sha256: $sha256}'
    done
  ) >"$work/files.jsonl"
  if [[ -n $1 ]]; then
    umount "$folder"
  fi
}

# make_ext4 <device>
make_ext4() {
  mkfs.ext4 -q -F -L fixture "$1"
  fill "$1"
}

# ---- What the tools say ------------------------------------------------------------------------------------------------------------------------------------

# report <title> <command…> : runs a command, keeps its output for expected.json and prints it.
report() {
  local title=$1
  shift
  "$@" >"$work/report.txt" 2>"$work/report.err" </dev/null || { cat "$work/report.err" >&2; return 1; }
  jq -n --arg title "$title" --rawfile text "$work/report.txt" '{key: $title, value: $text}' >>"$work/reports.jsonl"
  cat "$work/report.txt"
}

# field <regular expression> <text> : what follows "name : " in the first line with that name.
field() { sed -n "/^ *$1 : */{s///p;q}" <<<"$2"; }

# exported <NAME> <text> : the value of NAME=…
exported() { sed -n "/^$1=/{s///p;q}" <<<"$2"; }

# membership <key>=<value>… : a membership as MetadataTests reads it; what the tool did not say is left out.
membership() {
  local options=() pair
  for pair in "$@"; do
    options+=(--arg "${pair%%=*}" "${pair#*=}")
  done
  jq -n "${options[@]}" '$ARGS.named | with_entries(select(.value != ""))
    | with_entries(if .key | IN("layout", "places", "place", "chunk", "events", "dataStart") then .value |= tonumber else . end)'
}

# member <index> <serial> <memberships…> : one image of the array.
member() {
  local file=$1.img.gz serial=$2
  shift 2
  printf '%s\n' "$@" | jq -s --arg file "$file" --arg serial "$serial" '{file: $file, serial: $serial, memberships: .}' >>"$work/members.jsonl"
}

level_name() {
  case $1 in
    raid0 | 0) echo Raid0 ;;
    raid1 | 1) echo Raid1 ;;
    raid4 | 4) echo Raid4 ;;
    raid5 | 5 | RAID5) echo Raid5 ;;
    raid6 | 6 | RAID6) echo Raid6 ;;
    raid10 | 10) echo Raid10 ;;
    *) echo Unknown ;;
  esac
}

layout_number() {
  case $1 in
    left-asymmetric) echo 0 ;;
    right-asymmetric) echo 1 ;;
    left-symmetric) echo 2 ;;
    right-symmetric) echo 3 ;;
    near=2) echo 258 ;;
  esac
}

# md_membership <title> <device> <start of the area on the disk>
md_membership() {
  local text short version role place chunk offset
  text=$(report "mdadm --examine $1" mdadm --examine "$2")
  short=$(report "mdadm --examine --export $1" mdadm --examine --export "$2")
  version=$(field Version "$text")
  if [[ $version == 0.90* ]]; then
    version=0.90
    place=$(awk '$1 == "this" { print $5; exit }' <<<"$text") # this, number, major, minor, place
    role=Active
    offset=0
  else
    role=$(field 'Device Role' "$text")
    place=${role#Active device }
    [[ $role == "Active device "* ]] && role=Active || { role=Spare; place=-1; }
    offset=$(field 'Data Offset' "$text")
    offset=${offset%% *}
  fi
  chunk=$(field 'Chunk Size' "$text")
  chunk=${chunk%%K*}
  membership kind=LinuxRaid "format=md $version" "arrayId=$(exported MD_UUID "$short")" "name=$(exported MD_NAME "$short")" "memberId=$(exported MD_DEV_UUID "$short")" \
    "level=$(level_name "$(exported MD_LEVEL "$short")")" "layout=$(layout_number "$(field Layout "$text")")" "places=$(exported MD_DEVICES "$short")" "place=$place" "role=$role" \
    "chunk=${chunk:+$((chunk * 1024))}" "events=$(exported MD_EVENTS "$short")" "dataStart=$(($3 + ${offset:-0} * 512))"
}

# ---- Saving ------------------------------------------------------------------------------------------------------------------------------------------------

# save <partitions as JSON> : gives the disks back, packs the images and writes expected.json. The folder only appears when everything is there.
save() {
  local pack=$work/pack index
  mkdir "$pack"
  sync
  detach
  for index in "${!images[@]}"; do
    gzip -9 --no-name --stdout "${images[index]}" >"$pack/$index.img.gz"
  done

  touch "$work/reports.jsonl"
  jq -n --arg array "$name" --arg kernel "$(uname -r)" --argjson partitions "$1" \
    --slurpfile members "$work/members.jsonl" --slurpfile files "$work/files.jsonl" --slurpfile reports "$work/reports.jsonl" \
    '{array: $array, kernel: $kernel, partitions: $partitions, members: $members, files: $files, reports: ($reports | from_entries)}' >"$pack/expected.json"
  rm -rf "${out:?}/$name"
  mv "$pack" "$out/$name"
  chmod 755 "$out/$name"
  du -sh "$out/$name"
}

# ---- Linux md ------------------------------------------------------------------------------------------------------------------------------------------------

# create_md <name> <metadata> <level> <further options…> -- <members…>
create_md() {
  local title=$1 metadata=$2 level=$3 options=() array=/dev/md/$1
  shift 3
  while [[ $1 != -- ]]; do
    options+=("$1")
    shift
  done
  shift
  if [[ $metadata == 1.* ]]; then
    options+=(--homehost=fixture "--name=$title")
  fi

  mdadm --create "$array" --run --assume-clean --metadata="$metadata" --level="$level" --raid-devices=$# "${options[@]}" "$@" </dev/null
  arrays+=("$array")
  udevadm settle || true
}

# stop_md : waits until the array is clean, so that all members have seen the last event.
stop_md() {
  local array
  for array in "${arrays[@]}"; do
    timeout 60 mdadm --wait "$array" || true
    timeout 30 mdadm --wait-clean "$array" || true
  done
  hold_udev
  stop_arrays
}

save_md() {
  local index entry
  for index in "${!disks[@]}"; do
    entry=$(md_membership "$index" "${disks[index]}" 0)
    member "$index" "" "$entry"
  done
  save '[]'
}

# build_md <metadata> <level> <members> <options…>
build_md() {
  local metadata=$1 level=$2 count=$3
  shift 3
  make_images "$count" 48
  attach
  create_md fixture "$metadata" "$level" "$@" -- "${disks[@]}"
  make_ext4 "${arrays[0]}"
  report "mdadm --detail --export" mdadm --detail --export "${arrays[0]}" >/dev/null
  stop_md
  save_md
}

# The third disk fails and stays behind, then the array goes on without it: its events are older.
build_md_raid5() {
  make_images 4 48
  attach
  create_md fixture 1.2 5 --chunk=64 -- "${disks[@]}"
  make_ext4 "${arrays[0]}"
  mdadm "${arrays[0]}" --fail "${disks[2]}"
  sleep 1
  mdadm "${arrays[0]}" --remove "${disks[2]}"
  fill "${arrays[0]}"
  fill "${arrays[0]}"
  report "mdadm --detail --export" mdadm --detail --export "${arrays[0]}" >/dev/null
  stop_md
  save_md
}

# ---- Containers: DDF and Intel ---------------------------------------------------------------------------------------------------------------------------------

# build_container <ddf or imsm> <name of the volume>
build_container() {
  make_images 4 64
  attach
  systemctl set-environment IMSM_NO_PLATFORM=1 IMSM_DEVNAME_AS_SERIAL=1 || true
  mdadm --create "/dev/md/container" --run --metadata="$1" --raid-devices=4 "${disks[@]}" </dev/null
  arrays+=(/dev/md/container)
  udevadm settle || true
  mdadm --create "/dev/md/$2" --run --level=5 --chunk=64 --raid-devices=4 /dev/md/container </dev/null
  arrays+=("/dev/md/$2")
  udevadm settle || true
  timeout 60 mdadm --wait "/dev/md/$2" || true
  make_ext4 "/dev/md/$2"
  report "mdadm --detail --export" mdadm --detail --export "/dev/md/$2" >/dev/null
  stop_md
}

build_ddf() {
  build_container ddf data
  local index text number reference place sectors guid sequence entry
  for index in "${!disks[@]}"; do
    text=$(report "mdadm --examine $index" mdadm --examine "${disks[index]}")
    # the table of the physical disks: number, reference, size, device, type/state
    read -r number reference < <(awk -v device="${disks[index]}" '$4 == device { print $1, $2; exit }' <<<"$text")
    # "Raid Devices[0] : 4 (0@32768K 1@32768K …)": the numbers of the physical disks in the order of their places
    place=$(field 'Raid Devices\[0\]' "$text" | sed 's/^[^(]*(//; s/).*//' | tr ' ' '\n' | sed 's/@.*//' | awk -v number="$number" '$1 == number { print NR - 1 }')
    sectors=$(field 'Chunk Size\[0\]' "$text")
    sectors=${sectors%% *}
    guid=$(field 'VD GUID\[0\]' "$text")
    sequence=$(field Seq "$text")
    entry=$(membership kind=Ddf "arrayId=${guid%% *}" "name=$(field 'Name\[0\]' "$text" | sed 's/ *$//')" "memberId=$reference" \
      "level=$(level_name "$(field 'Raid Level\[0\]' "$text")")" places=4 "place=$place" role=Active "chunk=$((sectors * 512))" "events=$((16#${sequence%% *}))")
    member "$index" "" "$entry"
  done
  save '[]'
}

build_imsm() {
  build_container imsm Volume1
  local index text volume generation chunk slot offset entry
  for index in "${!disks[@]}"; do
    text=$(report "mdadm --examine $index" mdadm --examine "${disks[index]}")
    volume=$(sed '1,/^\[/d' <<<"$text") # the lines behind "[Volume1]:"; before them stands the container
    generation=$(field Generation "$text")
    chunk=$(field 'Chunk Size' "$volume")
    slot=$(field 'This Slot' "$volume")
    offset=$(field 'Sector Offset' "$volume")
    entry=$(membership kind=IntelRst "arrayId=$(field UUID "$volume")" name=Volume1 "memberId=${disks[index]}" \
      "level=$(level_name "$(field 'RAID Level' "$volume")")" "places=$(field Members "$volume")" "place=${slot%% *}" role=Active "chunk=$((${chunk%% *} * 1024))" \
      "events=$((16#$generation))" "dataStart=$((offset * 512))")
    member "$index" "${disks[index]}" "$entry"
  done
  save '[]'
}

# ---- LVM ---------------------------------------------------------------------------------------------------------------------------------------------------------

# The disks of this script are not in the file of known devices that newer systems keep.
readonly lvm_options=(--config 'devices { use_devicesfile = 0 }')

build_lvm() {
  make_images 2 48
  attach
  pvcreate "${lvm_options[@]}" --yes "${disks[@]}"
  vgcreate "${lvm_options[@]}" "$volume_group" "${disks[@]}"
  lvcreate "${lvm_options[@]}" --yes --name data --extents 60%FREE "$volume_group"
  lvcreate "${lvm_options[@]}" --yes --name more --extents 50%FREE "$volume_group"
  udevadm settle || true
  make_ext4 "/dev/$volume_group/data"

  vgchange "${lvm_options[@]}" --activate n "$volume_group"
  hold_udev

  local index uuid start place group group_uuid sequence count entry
  group=$(report "vgs" vgs "${lvm_options[@]}" --noheadings --options vg_uuid,vg_seqno,pv_count "$volume_group")
  read -r group_uuid sequence count <<<"$group"
  vgcfgbackup "${lvm_options[@]}" --file "$work/group.txt" "$volume_group"
  report "vgcfgbackup" cat "$work/group.txt" >/dev/null
  for index in "${!disks[@]}"; do
    read -r uuid start < <(report "pvs $index" pvs "${lvm_options[@]}" --noheadings --nosuffix --units b --options pv_uuid,pe_start "${disks[index]}")
    place=$(awk -v uuid="$uuid" '/^[ \t]*pv[0-9]+ \{/ { number++ } index($0, uuid) { print number - 1; exit }' "$work/group.txt")
    entry=$(membership kind=Lvm format=LVM2 "arrayId=$group_uuid" "name=$volume_group" "memberId=$uuid" level=Pool "places=$count" "place=$place" role=Active \
      "events=$sequence" "dataStart=$start")
    member "$index" "" "$entry"
  done
  save '[]'
}

# ---- Like a NAS ----------------------------------------------------------------------------------------------------------------------------------------------------

# Three disks with three partitions: the system mirrored over all of them with the old superblock, swap, and a RAID 5 with LVM and ext4 on it.
build_nas() {
  make_images 3 64
  local image partitions index system=() data=() mirror stripes
  for image in "${images[@]}"; do
    sfdisk --quiet "$image" <<'TABLE'
label: gpt
size=10MiB, type=A19D880F-05FC-4D3B-A006-743F0F84911E, name=system
size=4MiB, type=A19D880F-05FC-4D3B-A006-743F0F84911E, name=swap
type=A19D880F-05FC-4D3B-A006-743F0F84911E, name=data
TABLE
  done
  partitions=$(sfdisk --json "${images[0]}" | jq '.partitiontable.partitions | map({start: (.start * 512), length: (.size * 512)})')
  attach
  for index in "${!disks[@]}"; do
    system+=("${disks[index]}p1")
    data+=("${disks[index]}p3")
  done

  create_md system 0.90 1 -- "${system[@]}"
  create_md volume1 1.2 5 --chunk=64 -- "${data[@]}"
  pvcreate "${lvm_options[@]}" --yes /dev/md/volume1
  vgcreate "${lvm_options[@]}" "$volume_group" /dev/md/volume1
  lvcreate "${lvm_options[@]}" --yes --name volume_1 --extents 100%FREE "$volume_group"
  udevadm settle || true
  mkfs.ext4 -q -F -L system /dev/md/system
  make_ext4 "/dev/$volume_group/volume_1"
  report "vgs" vgs "${lvm_options[@]}" --noheadings --options vg_uuid,vg_name,vg_seqno,pv_name,pv_uuid "$volume_group" >/dev/null
  vgchange "${lvm_options[@]}" --activate n "$volume_group"
  stop_md
  for index in "${!disks[@]}"; do
    mirror=$(md_membership "$index system" "${system[index]}" "$(jq '.[0].start' <<<"$partitions")")
    stripes=$(md_membership "$index data" "${data[index]}" "$(jq '.[2].start' <<<"$partitions")")
    member "$index" "" "$mirror" "$stripes"
  done
  save "$partitions"
}

# ---- ZFS and Btrfs -------------------------------------------------------------------------------------------------------------------------------------------------

build_zfs() {
  modprobe zfs
  make_images 3 64 # ZFS takes no smaller ones, but it takes files
  zpool create -f -o cachefile=none -O mountpoint="$work/mnt" "$pool" raidz1 "${images[@]}"
  fill ""
  zpool sync "$pool"
  zpool export "$pool"

  local index text guid place entry
  for index in "${!images[@]}"; do
    text=$(report "zdb -l $index" zdb -l "${images[index]}")
    top() { sed -n "/^    $1: /{s///p;q}" <<<"$text" | tr -d "'"; } # only the outermost level of the first label
    guid=$(top guid)
    place=$(awk -v guid="$guid" '/children\[[0-9]+\]:/ { gsub(/[^0-9]/, ""); child = $0 } $1 == "guid:" && $2 == guid && child != "" { print child; exit }' <<<"$text")
    entry=$(membership kind=Zfs "arrayId=$(top pool_guid):$(top top_guid)" "name=$(top name)" "memberId=$guid" level=RaidZ1 places=3 "place=$place" role=Active "events=$(top txg)")
    member "$index" "" "$entry"
  done
  save '[]'
}

build_btrfs() {
  make_images 3 48
  attach
  # mixed block groups are the only way to get below 110 MiB for each device
  mkfs.btrfs --quiet --force --mixed --nodesize 4096 --label fixture --data raid1 --metadata raid1 "${disks[@]}"
  udevadm settle || true
  btrfs device scan "${disks[@]}"
  fill "${disks[0]}"

  local index text device entry
  # "name   value", the name with a dot for what belongs to this device
  super() { awk -v name="$1" '$1 == name { print $2; exit }' <<<"$text"; }
  for index in "${!disks[@]}"; do
    text=$(report "btrfs inspect-internal dump-super $index" btrfs inspect-internal dump-super "${disks[index]}")
    device=$(super dev_item.devid)
    entry=$(membership kind=Btrfs format=Btrfs "arrayId=$(super fsid)" "name=$(super label)" "memberId=$device" level=Raid1 "places=$(super num_devices)" "place=$((device - 1))" role=Active \
      "events=$(super generation)")
    member "$index" "" "$entry"
  done
  save '[]'
}

# -----------------------------------------------------------------------------------------------------------------------------------------------------------------------

build_section() {
  name=$1
  out=$2
  work=$(mktemp -d)
  trap cleanup EXIT
  trap 'exit 130' INT TERM
  case $name in
    md-raid1-090) build_md 0.90 1 2 ;;
    md-raid1-10) build_md 1.0 1 2 ;;
    md-raid1-12) build_md 1.2 1 2 ;;
    md-raid5) build_md_raid5 ;;
    md-raid6) build_md 1.2 6 5 --chunk=64 ;;
    md-raid10) build_md 1.2 10 4 --chunk=64 --layout=n2 ;;
    ddf-raid5) build_ddf ;;
    imsm-raid5) build_imsm ;;
    lvm) build_lvm ;;
    nas) build_nas ;;
    zfs-raidz1) build_zfs ;;
    btrfs-raid1) build_btrfs ;;
    *) echo "unknown array: $name" >&2 && return 1 ;;
  esac
}

if [[ ${1:-} == --section ]]; then
  build_section "$2" "$3"
else
  build_all "$(readlink -m "${1:-$(dirname "$self")/data}")"
fi
