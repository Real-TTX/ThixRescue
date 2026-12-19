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
# Eight sets: "data" (the metadata of every kind of array), "volumes" (arrays with volume groups, partitions and file systems on them, opened by the tests) and
# "deleted" (file systems from which files were deleted, with their checksums from before), "zfs" (pools with their files), "search" (disks that were formatted over, and one file of every kind), "crypt" (LUKS, with the passphrases), "large" (disks of terabytes, of which only what is written is kept), "layouts" (every arrangement Linux md knows, filled with numbers instead of files: which sector lies where, and what P and Q are).
#
#   sudo apt-get install -y mdadm lvm2 thin-provisioning-tools btrfs-progs xfsprogs ntfs-3g dosfstools exfatprogs zfsutils-linux jq
#   sudo tests/fixtures/build-fixtures.sh <out> [data | volumes | large | layouts | deleted | zfs | search | crypt | <name of one array>]
#
set -euo pipefail
shopt -s inherit_errexit

readonly self=$(readlink -f "$0")
readonly set_volumes=(shr lvm-thin lvm-raid md-raid0-ntfs md-raid5-parts md-raid6-xfs btrfs-packed many-files)
readonly set_large=(large-ext4 large-xfs large-btrfs large-ntfs large-ntfs-raid0 ext4-crash)
readonly set_deleted=(del-ntfs del-ntfs3 del-fat32 del-fat16 del-exfat del-ext4 del-ext3 del-ext2)
readonly set_zfs=(zfs-everything zfs-mirrors zfs-raidz3 zfs-outdated zfs-expanded)
readonly set_crypt=(luks1-xts luks1-cbc luks2 luks2-4k luks-lvm luks-raid luks-btrfs)
readonly set_search=(formatted-ntfs formatted-fat32 formatted-exfat types)
readonly set_layouts=(
  layout-0-original layout-0-alternate layout-4
  layout-5-left-asymmetric layout-5-right-asymmetric layout-5-left-symmetric layout-5-right-symmetric layout-5-parity-first layout-5-parity-last
  layout-6-left-asymmetric layout-6-right-asymmetric layout-6-left-symmetric layout-6-right-symmetric layout-6-parity-first layout-6-parity-last
  layout-6-ddf-zero-restart layout-6-ddf-N-restart layout-6-ddf-N-continue
  layout-6-left-asymmetric-6 layout-6-right-asymmetric-6 layout-6-left-symmetric-6 layout-6-right-symmetric-6 layout-6-parity-first-6
  layout-10-n2 layout-10-n3 layout-10-f2 layout-10-o2 layout-10-f3
)
readonly set_data=(md-raid1-090 md-raid1-10 md-raid1-12 md-raid5 md-raid6 md-raid10 ddf-raid5 imsm-raid5 lvm nas zfs-raidz1 btrfs-raid1)
readonly volume_group=fixture_vg
readonly pool=fixture_pool

# Intel RST on loop devices: no platform, and the name of the device in place of a serial number. mdmon must see both, so it is not started by systemd.
export IMSM_NO_PLATFORM=1 IMSM_DEVNAME_AS_SERIAL=1 MDADM_NO_SYSTEMCTL=1
export LC_ALL=C TZ=UTC

# ---- All arrays, each in a process of its own (so that "set -e" holds inside and a failure ends only this one) ----------------------------------------

build_all() {
  local out=$1 set=$2 name made=() left_out=() sections=()
  case $set in
    data) sections=("${set_data[@]}") ;;
    volumes) sections=("${set_volumes[@]}") ;;
    layouts) sections=("${set_layouts[@]}") ;;
    large) sections=("${set_large[@]}") ;;
    deleted) sections=("${set_deleted[@]}") ;;
    zfs) sections=("${set_zfs[@]}") ;;
    search) sections=("${set_search[@]}") ;;
    crypt) sections=("${set_crypt[@]}") ;;
    *) sections=("$set") ;;
  esac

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
mappers=()  # opened encrypted volumes

# LVM waits for udev, so its volumes go while udev still works.
cleanup() {
  set +e
  udevadm control --start-exec-queue
  mountpoint -q "$work/mnt" && umount "$work/mnt"
  local group
  for group in "$volume_group" vg1; do
    if vgs "${lvm_options[@]}" "$group"; then
      vgchange "${lvm_options[@]}" -an "$group"
    fi
  done
  zpool list "$pool" && zpool export -f "$pool"
  close_mappers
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
  head -c 256K /dev/urandom >"$folder/Photos/random.bin"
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

# fill_small <device> <volume> : a few files with what names and contents can be like, and their checksums under the name of the volume.
fill_small() {
  local folder=$work/mnt index
  mkdir -p "$folder"
  mount -o "${3:-noatime}" "$1" "$folder"
  mkdir -p "$folder/Ordner mit Leerzeichen/Übung/tief/tiefer"
  head -c 300K /dev/urandom >"$folder/random.bin"
  seq 1 150000 >"$folder/Ordner mit Leerzeichen/numbers.txt"
  for ((index = 0; index < 40; index++)); do
    echo "File $index on $2" >"$folder/Ordner mit Leerzeichen/Übung/tief/file $index.txt"
  done
  echo "Grüße" >"$folder/Ordner mit Leerzeichen/Übung/tief/tiefer/Größe.txt"
  python3 - "$folder/archiv.zip" <<'PYTHON'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w") as archive:  # stored, so it is large and still packs well
    for number in range(8):
        archive.writestr(zipfile.ZipInfo(f"{number}.csv"), "".join(f"{number};{line};{line * number}\\n" for line in range(20000)))
PYTHON
  : >"$folder/empty.txt"
  truncate --size 3M "$folder/hole.bin"
  printf 'end' >>"$folder/hole.bin"
  sync
  list_files "$folder" "$2" >>"$work/files.jsonl"
}

# list_files <folder> <volume>
list_files() (
  local file
  cd "$1"
  find . -type f -printf '%P\n' | sort | while read -r file; do
    jq -n --arg volume "$2" --arg name "$file" --arg sha256 "$(sha256sum "$file" | cut -d ' ' -f 1)" --argjson size "$(stat -c %s "$file")" --argjson time "$(stat -c %Y "$file")" \
      '{volume: $volume, name: $name, size: $size, time: $time, sha256: $sha256}'
  done
)

# fill_many <folder> <volume> : a folder with hundreds of long names, a file in many pieces, and links. The folder counts as one entry, "viele/": the number of its files
# and the checksum of the list of their checksums.
fill_many() {
  local folder=$1 index name
  mkdir -p "$folder/viele"
  for ((index = 0; index < 400; index++)); do
    printf -v name '%03d - eine Datei mit einem langen Namen, wie sie in Musiksammlungen und Archiven vorkommt, Teil %d von 400.txt' "$index" "$index"
    echo "content $index" >"$folder/viele/$name"
  done
  # two files that grow in turns lie in pieces
  for ((index = 0; index < 60; index++)); do
    head -c 70000 /dev/zero | tr '\0' "\\$(printf %o $((65 + index % 26)))" >>"$folder/pieces.bin"
    echo "other $index" >>"$folder/other.txt"
    sync "$folder/pieces.bin" "$folder/other.txt"
  done
  ln -s pieces.bin "$folder/link.bin"
  ln -s . "$folder/loop"
  ln -s /somewhere/else/with/a/path/that/is/longer/than/sixty/characters/so/it/has/a/block "$folder/far"
  sync
  list_files "$folder" "$2" | jq -c 'select(.name | startswith("viele/") | not)' >>"$work/files.jsonl"
  jq -n --arg volume "$2" --arg sha256 "$(cd "$folder/viele" && sha256sum -- * | cut -d ' ' -f 1 | sha256sum | cut -d ' ' -f 1)" '{volume: $volume, name: "viele/", size: 400, sha256: $sha256}' >>"$work/files.jsonl"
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
    parity-first) echo 4 ;;
    parity-last) echo 5 ;;
    ddf-zero-restart) echo 8 ;;
    ddf-N-restart) echo 9 ;;
    ddf-N-continue) echo 10 ;;
    left-asymmetric-6) echo 16 ;;
    right-asymmetric-6) echo 17 ;;
    left-symmetric-6) echo 18 ;;
    right-symmetric-6) echo 19 ;;
    parity-first-6) echo 20 ;;
    near=2) echo 258 ;;
    near=3) echo 259 ;;
    far=2) echo 513 ;;
    far=3) echo 769 ;;
    offset=2) echo 66049 ;;
  esac
}

# md_membership <title> <device> <start of the area on the disk>
md_membership() {
  local text short version role place chunk offset layout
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
  [[ $(exported MD_LEVEL "$short") == raid[0-4] ]] && layout= || layout=$(layout_number "$(field Layout "$text")")
  membership kind=LinuxRaid "format=md $version" "arrayId=$(exported MD_UUID "$short")" "name=$(exported MD_NAME "$short")" "memberId=$(exported MD_DEV_UUID "$short")" \
    "level=$(level_name "$(exported MD_LEVEL "$short")")" "layout=$layout" "places=$(exported MD_DEVICES "$short")" "place=$place" "role=$role" \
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
    if [[ $(stat -c %s "${images[index]}") -gt 1000000000 ]]; then
      pack_sparse "${images[index]}" | gzip -9 --no-name --stdout >"$pack/$index.img.gz"
    else
      gzip -9 --no-name --stdout "${images[index]}" >"$pack/$index.img.gz"
    fi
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

# pack_sparse <image> : "SPARSE", the length, then every block of 4 KiB that holds something behind its offset (8 bytes each, little endian).
pack_sparse() {
  python3 - "$1" <<'PYTHON'
import os, struct, sys
image = os.open(sys.argv[1], os.O_RDONLY)
size = os.lseek(image, 0, os.SEEK_END)
out = sys.stdout.buffer
out.write(b"SPARSE\0\0" + struct.pack("<Q", size))
position = 0
while position < size:
    try:
        start = os.lseek(image, position, os.SEEK_DATA)
    except OSError:
        break
    end = os.lseek(image, start, os.SEEK_HOLE)
    start -= start % 4096
    for offset in range(start, end, 4096):
        block = os.pread(image, 4096, offset)
        if block.count(0) != len(block):
            out.write(struct.pack("<Q", offset) + block.ljust(4096, b"\0"))
    position = end
PYTHON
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

# ---- What lies on an array: volume groups, partitions, file systems -----------------------------------------------------------------------------------------------------

lvm_() { "$1" "${lvm_options[@]}" "${@:2}"; }

# Synology Hybrid RAID: two small and two large disks, a RAID 5 over the first partitions and a mirror over the rest of the large ones, one volume group with one
# volume over both (it begins on the mirror), Btrfs with compression.
build_shr() {
  make_images 2 72
  local image index first=() second=() one two large count=2
  for index in 2 3; do
    images+=("$work/$index.img")
    truncate --size 136M "$work/$index.img"
  done
  for image in "${images[@]:0:2}"; do
    printf 'label: gpt\nsize=68MiB, type=A19D880F-05FC-4D3B-A006-743F0F84911E\n' | sfdisk --quiet "$image"
  done
  for image in "${images[@]:2}"; do
    printf 'label: gpt\nsize=68MiB, type=A19D880F-05FC-4D3B-A006-743F0F84911E\ntype=A19D880F-05FC-4D3B-A006-743F0F84911E\n' | sfdisk --quiet "$image"
  done
  large=$(sfdisk --json "${images[2]}" | jq '.partitiontable.partitions | map({start: (.start * 512), length: (.size * 512)})')
  attach
  for index in "${!disks[@]}"; do
    first+=("${disks[index]}p1")
    [[ $index -lt 2 ]] || second+=("${disks[index]}p2")
  done

  create_md 2 1.2 5 --chunk=64 -- "${first[@]}"
  create_md 3 1.2 1 --bitmap=none -- "${second[@]}"
  lvm_ pvcreate --yes /dev/md/2 /dev/md/3
  lvm_ vgcreate vg1 /dev/md/2 /dev/md/3
  lvm_ lvcreate --yes --name volume_1 --extents 100%PVS vg1 /dev/md/3
  lvm_ lvextend --extents +100%FREE vg1/volume_1
  udevadm settle || true
  mkfs.btrfs --quiet --force --label volume1 --data single --metadata dup /dev/vg1/volume_1
  fill_small /dev/vg1/volume_1 volume_1 compress-force=zstd,noatime
  mkdir "$work/mnt/mehr"
  for index in 1 2 3 4 5 6; do head -c 12M /dev/zero | tr '\0' "$index" >"$work/mnt/mehr/$index.bin"; head -c 200K /dev/urandom >>"$work/mnt/mehr/$index.bin"; done
  sync
  list_files "$work/mnt/mehr" volume_1 | jq -c '.name = "mehr/" + .name' >>"$work/files.jsonl"
  umount "$work/mnt"
  lvm_ vgchange --activate n vg1
  stop_md
  for index in "${!disks[@]}"; do
    one=$(md_membership "$index first" "${first[index]}" "$(jq '.[0].start' <<<"$large")")
    if [[ $index -ge $count ]]; then
      two=$(md_membership "$index second" "${second[index - count]}" "$(jq '.[1].start' <<<"$large")")
      member "$index" "" "$one" "$two"
    else
      member "$index" "" "$one"
    fi
  done
  save "$large"
}

# A thin pool over two disks with a volume that is larger than the pool, and a snapshot of an earlier state of it.
build_lvm_thin() {
  make_images 2 96
  attach
  lvm_ pvcreate --yes "${disks[@]}"
  lvm_ vgcreate vg1 "${disks[@]}"
  lvm_ lvcreate --yes --type thin-pool --size 140M --poolmetadatasize 4M --chunksize 64K --name pool vg1
  lvm_ lvcreate --yes --virtualsize 400M --thinpool vg1/pool --name thin
  lvm_ lvcreate --yes --size 20M --name thick vg1
  udevadm settle || true
  mkfs.ext4 -q -F -L thin /dev/vg1/thin
  fill_small /dev/vg1/thin before
  fsfreeze --freeze "$work/mnt"
  lvm_ lvcreate --yes --snapshot --name before vg1/thin
  fsfreeze --unfreeze "$work/mnt"
  rm "$work/mnt/random.bin"
  echo "after the snapshot" >"$work/mnt/after.txt"
  seq 5 250000 >"$work/mnt/Ordner mit Leerzeichen/numbers.txt"
  sync
  list_files "$work/mnt" thin >>"$work/files.jsonl"
  umount "$work/mnt"
  mkfs.vfat -n THICK /dev/vg1/thick
  fill_small /dev/vg1/thick thick utf8,noatime
  umount "$work/mnt"
  lvm_ vgcfgbackup --file "$work/group.txt" vg1
  report "vgcfgbackup" cat "$work/group.txt" >/dev/null
  lvm_ vgchange --activate n vg1
  hold_udev
  member 0 ""
  member 1 ""
  save '[]'
}

# Volumes that LVM stripes and mirrors by itself.
build_lvm_raid() {
  make_images 4 96
  attach
  lvm_ pvcreate --yes "${disks[@]}"
  lvm_ vgcreate vg1 "${disks[@]}"
  lvm_ lvcreate --yes --type raid5 --stripes 3 --stripesize 64 --size 72M --name five vg1
  lvm_ lvcreate --yes --type raid1 --mirrors 1 --size 24M --name one vg1
  lvm_ lvcreate --yes --type striped --stripes 4 --stripesize 32 --size 48M --name zero vg1
  udevadm settle || true
  mkfs.ext4 -q -F /dev/vg1/five
  fill_small /dev/vg1/five five
  umount "$work/mnt"
  mkfs.ext4 -q -F /dev/vg1/one
  fill_small /dev/vg1/one one
  umount "$work/mnt"
  mkfs.ext4 -q -F -O ^metadata_csum,^64bit,^flex_bg /dev/vg1/zero
  fill_small /dev/vg1/zero zero
  umount "$work/mnt"
  lvm_ vgcfgbackup --file "$work/group.txt" vg1
  report "vgcfgbackup" cat "$work/group.txt" >/dev/null
  lvm_ vgchange --activate n vg1
  hold_udev
  local index
  for index in 0 1 2 3; do member "$index" ""; done
  save '[]'
}

# One disk with subvolumes, a snapshot and every way Btrfs packs.
build_btrfs_packed() {
  make_images 1 160
  attach
  mkfs.btrfs --quiet --force --label packed "${disks[0]}"
  mkdir -p "$work/mnt"
  mount -o noatime "${disks[0]}" "$work/mnt"
  btrfs subvolume create "$work/mnt/zlib"
  btrfs subvolume create "$work/mnt/lzo"
  btrfs subvolume create "$work/mnt/plain"
  local kind
  for kind in zlib lzo; do
    mount -o "remount,compress-force=$kind" "$work/mnt"
    seq 1 200000 >"$work/mnt/$kind/numbers.txt"
    head -c 200K /dev/urandom >"$work/mnt/$kind/random.bin"
    echo "a small one, packed inside of the tree, packed inside of the tree, packed inside of the tree" >"$work/mnt/$kind/inline.txt"
    sync
  done
  mount -o remount,compress=no "$work/mnt"
  fill_many "$work/mnt/plain" packed
  : >"$work/files.jsonl"
  btrfs subvolume snapshot -r "$work/mnt/zlib" "$work/mnt/snapshot"
  rm "$work/mnt/zlib/random.bin"
  echo changed >"$work/mnt/zlib/inline.txt"
  btrfs subvolume set-default "$(btrfs subvolume list "$work/mnt" | awk '$NF == "plain" { print $2 }')" "$work/mnt"
  sync
  list_files "$work/mnt" packed | jq -c 'select(.name | test("/viele/") | not)' >>"$work/files.jsonl"
  jq -n --arg sha256 "$(cd "$work/mnt/plain/viele" && sha256sum -- * | cut -d ' ' -f 1 | sha256sum | cut -d ' ' -f 1)" '{volume: "packed", name: "plain/viele/", size: 400, sha256: $sha256}' >>"$work/files.jsonl"
  umount "$work/mnt"
  hold_udev
  member 0 ""
  save '[]'
}

# The older kinds and large folders: ext3 (lists of blocks), ext4 and XFS, the old version of XFS when the kernel still has it, each in a partition of its own.
build_many_files() {
  make_images 1 900
  printf 'label: gpt\nsize=80MiB, name=ext3\nsize=80MiB, name=ext4\nsize=320MiB, name=xfs\nsize=320MiB, name=xfs4\nsize=64MiB, name=ntfs\n' | sfdisk --quiet "${images[0]}"
  attach
  local disk=${disks[0]} part
  mkfs.ext3 -q -F -b 1024 -L ext3 "${disk}p1"
  mkfs.ext4 -q -F -L ext4 "${disk}p2"
  mkfs.xfs -q -f -L xfs "${disk}p3"
  mkfs.xfs -q -f -m crc=0 -L xfs4 "${disk}p4" || true
  mkfs.ntfs --fast --force --label ntfs "${disk}p5"
  for part in ext3:1 ext4:2 xfs:3 xfs4:4 ntfs:5; do
    mkdir -p "$work/mnt"
    if mount -o noatime "${disk}p${part#*:}" "$work/mnt"; then
      fill_many "$work/mnt" "${part%:*}"
      umount "$work/mnt"
    else
      echo "::warning::${part%:*} cannot be mounted here"
    fi
  done
  hold_udev
  member 0 ""
  save '[]'
}

# Windows on a striped pair with a third, larger disk.
build_md_raid0_ntfs() {
  make_images 2 40
  images+=("$work/2.img")
  truncate --size 64M "$work/2.img"
  attach
  create_md fixture 1.2 0 --chunk=64 --layout=alternate -- "${disks[@]}"
  mkfs.ntfs --fast --force --label windows "${arrays[0]}"
  fill_small "${arrays[0]}" ntfs
  umount "$work/mnt"
  stop_md
  save_md
}

# A partition table on the array, as on the volume of a controller: NTFS, FAT32 and exFAT.
build_md_raid5_parts() {
  make_images 3 96
  attach
  create_md fixture 1.2 5 --chunk=128 --layout=right-asymmetric -- "${disks[@]}"
  printf 'label: gpt\nsize=70MiB, name=windows\nsize=48MiB, name=fat\nsize=48MiB, name=exfat\n' | sfdisk --quiet "${arrays[0]}"
  partprobe "${arrays[0]}" || true
  udevadm settle || true
  local array
  array=$(readlink -f "${arrays[0]}")
  mkfs.ntfs --fast --force --label windows "${array}p1"
  fill_small "${array}p1" windows
  umount "$work/mnt"
  mkfs.vfat -F 32 -n FAT "${array}p2"
  fill_small "${array}p2" fat utf8,noatime
  umount "$work/mnt"
  mkfs.exfat -L exfat "${array}p3"
  fill_small "${array}p3" exfat
  umount "$work/mnt"
  stop_md
  save_md
}

build_md_raid6_xfs() {
  make_images 5 128
  attach
  create_md fixture 1.2 6 --chunk=64 -- "${disks[@]}"
  mkfs.xfs -q -f -L data "${arrays[0]}"
  fill_small "${arrays[0]}" xfs
  umount "$work/mnt"
  stop_md
  save_md
}

# ---- Disks as large as real ones -------------------------------------------------------------------------------------------------------------------------------------------

# build_large <count> <size of a disk> <level> <options…> : leaves the array in arrays[0]
build_large() {
  local count=$1 size=$2 level=$3 index
  shift 3
  for ((index = 0; index < count; index++)); do
    images+=("$work/$index.img")
    truncate --size "$size" "$work/$index.img"
  done
  attach
  create_md fixture 1.2 "$level" --bitmap=none "$@" -- "${disks[@]}"
}

build_large_ext4() {
  build_large 4 500107862016 5 --chunk=64
  mkfs.ext4 -q -F -L data "${arrays[0]}"
  fill_small "${arrays[0]}" data
  umount "$work/mnt"
  stop_md
  save_md
}

build_large_xfs() {
  build_large 5 4000787030016 6 --chunk=64
  mkfs.xfs -q -f -L data "${arrays[0]}"
  fill_small "${arrays[0]}" data
  umount "$work/mnt"
  stop_md
  save_md
}

# Like a Synology: a volume group on the RAID 5
build_large_btrfs() {
  build_large 3 4000787030016 5 --chunk=64
  lvm_ pvcreate --yes "${arrays[0]}"
  lvm_ vgcreate vg1 "${arrays[0]}"
  lvm_ lvcreate --yes --name volume_1 --extents 100%FREE vg1
  udevadm settle || true
  mkfs.btrfs --quiet --force --label volume1 /dev/vg1/volume_1
  fill_small /dev/vg1/volume_1 volume1
  umount "$work/mnt"
  lvm_ vgchange --activate n vg1
  stop_md
  save_md
}

# Like the volume of a controller: a partition table and NTFS
build_large_ntfs() {
  build_large 4 2000398934016 5 --chunk=256 --layout=left-asymmetric
  large_ntfs
}

build_large_ntfs_raid0() {
  build_large 2 1000204886016 0 --chunk=128
  large_ntfs
}

large_ntfs() {
  printf 'label: gpt\nsize=128MiB, type=E3C9E316-0B5C-4DB8-817D-F92DF00215AE, name=reserved\nname=data\n' | sfdisk --quiet "${arrays[0]}"
  partprobe "${arrays[0]}" || true
  udevadm settle || true
  local array
  array=$(readlink -f "${arrays[0]}")
  mkfs.ntfs --fast --force --label data "${array}p2"
  fill_small "${array}p2" data
  umount "$work/mnt"
  stop_md
  save_md
}

# The power fails while the file system is in use: the last files are only in the journal, which nobody has replayed yet.
build_ext4_crash() {
  make_images 1 64
  attach
  mkfs.ext4 -q -F -L crash "${disks[0]}"
  fill_small "${disks[0]}" crash
  mkdir "$work/mnt/neu"
  cp "$work/mnt/random.bin" "$work/mnt/neu/kopie.bin"
  rm "$work/mnt/Ordner mit Leerzeichen/numbers.txt"
  echo "last words" >"$work/mnt/neu/last.txt"
  : >"$work/files.jsonl"
  list_files "$work/mnt" crash >>"$work/files.jsonl"
  python3 -c 'import os, sys; handle = os.open(sys.argv[1], os.O_RDONLY); os.fsync(handle)' "$work/mnt/neu/last.txt"
  sync "$work/mnt/neu"
  cp --sparse=always "${images[0]}" "$work/crashed.img" # as the disk is now; the loop device would show what its cache has
  umount "$work/mnt"
  detach
  images=("$work/crashed.img")
  report "dumpe2fs" dumpe2fs -h "$work/crashed.img" >/dev/null
  member 0 ""
  save '[]'
}

# ---- Deleted files ---------------------------------------------------------------------------------------------------------------------------------------------------

# build_deleted <kind> : one disk with files, some of which are deleted in the same session. The files before the deletion are listed as volume "deleted", what is left as "live".
build_deleted() {
  local kind=$1 size=96 type=auto options=noatime folder=$work/mnt index part=()
  [[ $kind == fat16 ]] && size=40
  make_images 1 "$size"
  attach
  case $kind in
    ntfs | ntfs3) mkfs.ntfs --fast --force --label deleted "${disks[0]}" ;;
    fat32) mkfs.vfat -F 32 -n DELETED "${disks[0]}" && options=utf8,noatime ;;
    fat16) mkfs.vfat -F 16 -n DELETED "${disks[0]}" && options=utf8,noatime ;;
    exfat) mkfs.exfat -L deleted "${disks[0]}" ;;
    ext4) mkfs.ext4 -q -F -L deleted "${disks[0]}" ;;
    ext3) mkfs.ext3 -q -F -L deleted "${disks[0]}" ;;
    ext2) mkfs.ext2 -q -F -L deleted "${disks[0]}" ;;
  esac
  mkdir -p "$folder"
  case $kind in
    ntfs) mount -t ntfs-3g -o noatime,compression "${disks[0]}" "$folder" ;;
    ntfs3) mount -t ntfs3 -o "$options" "${disks[0]}" "$folder" ;;
    *) mount -o "$options" "${disks[0]}" "$folder" ;;
  esac

  mkdir -p "$folder/Fotos/Urlaub" "$folder/Dokumente" "$folder/Alt/Unterordner/Tief"
  echo "this file stays" >"$folder/bleibt.txt"
  head -c 300K /dev/urandom >"$folder/Fotos/Urlaub/bild1.bin"
  echo "short" >"$folder/Fotos/Urlaub/Ein langer Dateiname mit Umlauten äöü und Leerzeichen.txt"
  seq 1 3000 >"$folder/Dokumente/brief.txt"
  seq 1 700000 >"$folder/gross.bin"
  seq 5 20000 >"$folder/Alt/liste.txt"
  head -c 100K /dev/urandom >"$folder/Alt/Unterordner/Tief/daten.bin"
  : >"$folder/Dokumente/leer.txt"
  if [[ $kind == ntfs ]]; then
    mkdir "$folder/Gepackt"
    setfattr -h -v 0x00000800 -n system.ntfs_attrib_be "$folder/Gepackt"
    seq 1 90000 >"$folder/Gepackt/packed.txt"
  fi
  # two files that grow in turns lie in pieces
  for ((index = 0; index < 12; index++)); do
    head -c 60000 /dev/urandom >>"$folder/Fotos/stueckweise.bin"
    head -c 30000 /dev/urandom >>"$folder/Fotos/bleibt auch.bin"
    sync "$folder/Fotos/stueckweise.bin" "$folder/Fotos/bleibt auch.bin"
  done
  sync
  sleep 2

  list_files "$folder" deleted | jq -c 'select(.name | test("bleibt") | not)' >>"$work/files.jsonl"
  rm "$folder/Fotos/Urlaub/bild1.bin" "$folder/Fotos/Urlaub/Ein langer"* "$folder/Dokumente/brief.txt" "$folder/Dokumente/leer.txt" "$folder/gross.bin" "$folder/Fotos/stueckweise.bin"
  rm -r "$folder/Alt"
  [[ $kind != ntfs ]] || rm "$folder/Gepackt/packed.txt"
  sync
  list_files "$folder" live >>"$work/files.jsonl"
  umount "$folder"
  hold_udev
  member 0 ""
  save '[]'
}

# Every sector of the array begins with its own number (twice, the second time plus one), the rest is empty: 16 rows of chunks on every member.
# build_layout <level> <layout or empty>
build_layout() {
  local level=$1 layout=$2 count=5 options=() index
  case $level in
    0) count=3 ;;
    4) count=4 ;;
    10) [[ $layout == f2 ]] && count=4 ;;
  esac
  [[ -z $layout ]] || options+=("--layout=$layout")
  make_images "$count" 3
  if [[ $level == 0 ]]; then # the members of a RAID 0 may differ
    truncate --size 4M "${images[1]}"
    truncate --size 5M "${images[2]}"
  else
    options+=(--size=1024)
  fi
  attach
  [[ $level == 0 || $level == 4 ]] || options+=(--bitmap=none)
  create_md fixture 1.2 "$level" --chunk=64 --data-offset=1024 "${options[@]}" -- "${disks[@]}"
  python3 - "${arrays[0]}" <<'PYTHON'
import os, struct, sys
handle = os.open(sys.argv[1], os.O_RDWR)
size = os.lseek(handle, 0, os.SEEK_END)
os.lseek(handle, 0, os.SEEK_SET)
for start in range(0, size // 512, 2048):
    sectors = range(start, min(start + 2048, size // 512))
    os.write(handle, b"".join(struct.pack("<QQ", number + 1, number + 2) + bytes(496) for number in sectors))
os.fsync(handle)
os.close(handle)
PYTHON
  echo '{"name": "", "size": 0, "sha256": ""}' >"$work/files.jsonl"
  report size blockdev --getsize64 "${arrays[0]}" >/dev/null
  stop_md
  save_md
}

# ---- A pool with everything in it ------------------------------------------------------------------------------------------------------------------------

# Nothing is mounted by a device here: the pool mounts itself below $work/mnt.
# write_zfs <folder> : what files can be like
write_zfs() {
  local folder=$1 index
  mkdir -p "$folder/Ordner mit Leerzeichen/Übung/tief/tiefer"
  head -c 300K /dev/urandom >"$folder/random.bin"
  seq 1 150000 >"$folder/Ordner mit Leerzeichen/numbers.txt"
  for ((index = 0; index < 12; index++)); do
    echo "File $index in $1" >"$folder/Ordner mit Leerzeichen/Übung/tief/file $index.txt"
  done
  echo "Grüße" >"$folder/Ordner mit Leerzeichen/Übung/tief/tiefer/Größe.txt"
  : >"$folder/empty.txt"
  truncate --size 3M "$folder/hole.bin"
  printf 'end' >>"$folder/hole.bin"
  ln -s random.bin "$folder/link.bin"
  ln -s /somewhere/else/with/a/path/that/is/longer/than/sixty/characters/so/it/has/to/go/somewhere/else "$folder/far"
}

save_zfs() {
  local index
  zpool sync "$pool"
  zpool export "$pool"
  for index in "${!images[@]}"; do
    report "zdb -l $index" zdb -l "${images[index]}" >/dev/null
    member "$index" ""
  done
  save '[]'
}

# A RAID-Z2 with 4K sectors and everything a pool can have: every way to pack and every checksum, snapshots, a clone, the disk of a virtual machine, an encrypted dataset, the old
# kind of file descriptions, large blocks, hundreds of files in a folder.
build_zfs_everything() {
  modprobe zfs
  make_images 5 192
  zpool create -f -o cachefile=none -o ashift=12 -O mountpoint="$work/mnt" -O compression=lz4 -O atime=off "$pool" raidz2 "${images[@]}"
  local kind
  fill_many "$work/mnt" ""
  : >"$work/files.jsonl"
  for kind in off lzjb gzip zle zstd; do
    zfs create -o "compression=$kind" "$pool/$kind"
    write_zfs "$work/mnt/$kind"
  done
  for kind in fletcher2 sha256 sha512 skein edonr blake3; do
    if zfs create -o "checksum=$kind" "$pool/$kind"; then
      seq 7 60000 >"$work/mnt/$kind/numbers.txt"
    fi
  done
  zfs create -o version=4 "$pool/alt"
  write_zfs "$work/mnt/alt"
  zfs create -o recordsize=1M -o dnodesize=auto -o xattr=sa "$pool/gross"
  head -c 5M /dev/zero | tr '\0' 'x' >"$work/mnt/gross/gross.bin"
  head -c 400K /dev/urandom >>"$work/mnt/gross/gross.bin"
  setfattr -n user.note -v "$(seq 1 60 | tr '\n' ' ')" "$work/mnt/gross/gross.bin"
  zfs create "$pool/gross/Kind"
  echo "a dataset in a dataset" >"$work/mnt/gross/Kind/innen.txt"
  echo "geheimes Passwort" | zfs create -o encryption=on -o keyformat=passphrase -o keylocation=prompt "$pool/geheim"
  echo "nobody reads this" >"$work/mnt/geheim/geheim.txt"

  # as it was yesterday, and what became of it
  zpool sync "$pool"
  zfs snapshot "$pool/zstd@gestern"
  zfs clone "$pool/zstd@gestern" "$pool/klon"
  echo "only in the clone" >"$work/mnt/klon/neu.txt"
  rm "$work/mnt/zstd/random.bin"
  echo "after the snapshot" >"$work/mnt/zstd/after.txt"

  zfs create -V 32M -o volblocksize=16K "$pool/vm"
  udevadm settle || true
  mkfs.ext4 -q -F -L vmdisk "/dev/zvol/$pool/vm"
  mkdir -p "$work/vm"
  mount "/dev/zvol/$pool/vm" "$work/vm"
  seq 1 100000 >"$work/vm/in der Maschine.txt"
  sync
  list_files "$work/vm" vm >>"$work/files.jsonl"
  umount "$work/vm"

  zpool sync "$pool"
  list_files "$work/mnt" "" | jq -c 'select((.name | startswith("viele/") | not) and (.name | startswith("geheim/") | not))' >>"$work/files.jsonl"
  jq -n --arg sha256 "$(cd "$work/mnt/viele" && sha256sum -- * | cut -d ' ' -f 1 | sha256sum | cut -d ' ' -f 1)" '{volume: "", name: "viele/", size: 400, sha256: $sha256}' >>"$work/files.jsonl"
  list_files "$work/mnt/zstd/.zfs/snapshot/gestern" "zstd@gestern" >>"$work/files.jsonl"
  report "zfs list" zfs list -t all -o name,type,used,version "$pool" -r >/dev/null
  save_zfs
}

# Two mirrors side by side and a disk for the log.
build_zfs_mirrors() {
  modprobe zfs
  make_images 5 64
  zpool create -f -o cachefile=none -O mountpoint="$work/mnt" "$pool" mirror "${images[@]:0:2}" mirror "${images[@]:2:2}" log "${images[4]}"
  write_zfs "$work/mnt"
  seq 1 900000 >"$work/mnt/many.txt"
  sync
  list_files "$work/mnt" "" >>"$work/files.jsonl"
  save_zfs
}

build_zfs_raidz3() {
  modprobe zfs
  make_images 7 64
  zpool create -f -o cachefile=none -O mountpoint="$work/mnt" "$pool" raidz3 "${images[@]}"
  write_zfs "$work/mnt"
  list_files "$work/mnt" "" >>"$work/files.jsonl"
  save_zfs
}

# The second disk was away while files were written: what it has is old.
build_zfs_outdated() {
  modprobe zfs
  make_images 4 64
  zpool create -f -o cachefile=none -O mountpoint="$work/mnt" "$pool" raidz1 "${images[@]}"
  write_zfs "$work/mnt"
  zpool sync "$pool"
  zpool offline "$pool" "${images[1]}"
  seq 3 300000 >"$work/mnt/later.txt"
  seq 9 120000 >"$work/mnt/Ordner mit Leerzeichen/numbers.txt"
  rm "$work/mnt/random.bin"
  zpool sync "$pool"
  list_files "$work/mnt" "" >>"$work/files.jsonl"
  save_zfs
}

# A RAID-Z1 that got a disk more: the old blocks keep their narrower stripes.
build_zfs_expanded() {
  modprobe zfs
  make_images 4 96
  zpool create -f -o cachefile=none -O mountpoint="$work/mnt" "$pool" raidz1 "${images[@]:0:3}"
  write_zfs "$work/mnt"
  seq 1 500000 >"$work/mnt/before.txt"
  zpool sync "$pool"
  zpool attach -w "$pool" raidz1-0 "${images[3]}"
  seq 2 500000 >"$work/mnt/behind.txt"
  list_files "$work/mnt" "" >>"$work/files.jsonl"
  report "zpool status" zpool status "$pool" >/dev/null
  save_zfs
}

# ---- What was formatted over, and files without any file system ------------------------------------------------------------------------------------------------------

# The programs that format tell the disk to forget everything first (TRIM): as after the format of a hard disk this one must not.
attach_without_trim() {
  attach
  echo 0 >"/sys/block/$(basename "${disks[0]}")/queue/discard_max_bytes"
}

# write_photos <folder> : folders with so many files that they need several clusters, pictures that can be told by their content, a file in pieces
write_photos() {
  local folder=$1 index
  mkdir -p "$folder/DCIM/100KAMERA" "$folder/DCIM/101KAMERA" "$folder/Dokumente/Briefe/Entwürfe"
  for ((index = 1; index <= 60; index++)); do
    convert -size 160x120 -seed "$index" plasma:fractal -quality 60 "$folder/DCIM/100KAMERA/IMG_$(printf %04d "$index").JPG"
  done
  for ((index = 61; index <= 70; index++)); do
    convert -size 640x480 -seed "$index" plasma:fractal -quality 80 "$folder/DCIM/101KAMERA/Urlaub am Meer, Bild $index.jpg"
  done
  echo "Sehr geehrte Damen und Herren," >"$folder/Dokumente/Briefe/Brief 1.txt"
  seq 1 20000 >"$folder/Dokumente/Briefe/Entwürfe/lang.txt"
  convert -size 300x200 plasma:blue-red "$folder/Dokumente/Bild.png"
  (cd "$folder/Dokumente" && 7z a -bd -mx=1 Archiv.zip Briefe >/dev/null)
  for ((index = 0; index < 8; index++)); do
    head -c 60000 /dev/urandom >>"$folder/Dokumente/stueckweise.bin"
    head -c 30000 /dev/urandom >>"$folder/Dokumente/daneben.bin"
    sync "$folder/Dokumente/stueckweise.bin" "$folder/Dokumente/daneben.bin"
  done
  sync
}

# build_formatted <kind> : files, then the quick format of the same kind, then one new file.
build_formatted() {
  local kind=$1 options=noatime folder=$work/mnt
  make_images 1 128
  attach_without_trim
  format() {
    case $kind in
      ntfs) mkfs.ntfs --fast --force --label "$1" "${disks[0]}" ;;
      fat32) mkfs.vfat -F 32 -n "$1" "${disks[0]}" && options=utf8,noatime ;;
      exfat) mkfs.exfat -L "$1" "${disks[0]}" ;;
    esac
  }
  format ALT
  mkdir -p "$folder"
  mount -o "$options" "${disks[0]}" "$folder"
  write_photos "$folder"
  list_files "$folder" before >>"$work/files.jsonl"
  umount "$folder"
  format NEU
  mount -o "$options" "${disks[0]}" "$folder"
  echo "the first file after the format" >"$folder/neu.txt"
  sync
  list_files "$folder" live >>"$work/files.jsonl"
  umount "$folder"
  hold_udev
  member 0 ""
  save '[]'
}

# One file of every kind ThixRescue knows by its content, written by the programs people use; then another file system over it.
build_types() {
  local folder=$work/mnt
  make_images 1 160
  attach_without_trim
  mkfs.ext4 -q -F -E lazy_itable_init=0 "${disks[0]}"
  mkdir -p "$folder" "$work/made"
  bash "$(dirname "$self")/build-types.sh" "$work/made"
  mount -o noatime "${disks[0]}" "$folder"
  local file
  for file in "$work/made"/*; do
    cp "$file" "$folder/"
    sync "$folder/$(basename "$file")"
  done
  sync
  (cd "$folder" && filefrag -- * || true)
  list_files "$folder" types | jq -c 'select(.name | startswith("lost+found") | not)' >>"$work/files.jsonl"
  umount "$folder"
  mkfs.exfat -L NEU "${disks[0]}"
  hold_udev
  member 0 ""
  save '[]'
}

# ---- Encrypted disks --------------------------------------------------------------------------------------------------------------------------------------------

# The passphrases stand in expected.json: these disks hold nothing but what is written here.
readonly passphrase='Ein Passwort mit Ümlaut 7'

# luks_format <device> <options…> : LUKS with the passphrase above. Little memory and few rounds, so that the tests do not take minutes.
luks_format() {
  local device=$1
  shift
  # LUKS 2 keeps 16 MB for its keys, filled with random bytes
  [[ " $* " != *" luks2 "* ]] || set -- "$@" --luks2-keyslots-size 1024k --offset 4096
  printf '%s' "$passphrase" | cryptsetup luksFormat --batch-mode --key-file - "$@" "$device"
}

luks_open() { printf '%s' "$passphrase" | cryptsetup open --key-file - "$1" "$2"; mappers+=("$2"); }

close_mappers() {
  local index
  udevadm settle || true
  for ((index = ${#mappers[@]} - 1; index >= 0; index--)); do cryptsetup close "${mappers[index]}" || true; done
  mappers=()
}

# save_crypt : the passphrase and the key file belong to the reports
save_crypt() {
  local index
  printf '%s' "$passphrase" >"$work/pass.txt"
  report passphrase cat "$work/pass.txt" >/dev/null
  if [[ -f $work/key.bin ]]; then report keyfile base64 -w 0 "$work/key.bin" >/dev/null; fi
  report cryptsetup cryptsetup --version >/dev/null
  for index in "${!images[@]}"; do member "$index" ""; done
  save '[]'
}

# fill_tiny <device> <volume> : little, because nothing that is encrypted can be packed
fill_tiny() {
  local folder=$work/mnt
  mkdir -p "$folder"
  mount -o noatime "$1" "$folder"
  mkdir -p "$folder/Dokumente/Größe"
  head -c 60K /dev/urandom >"$folder/random.bin"
  seq 1 20000 >"$folder/Dokumente/numbers.txt"
  echo "Grüße aus $2" >"$folder/Dokumente/Größe/Übung.txt"
  : >"$folder/empty.txt"
  sync
  list_files "$folder" "$2" | jq -c 'select(.name | startswith("lost+found") | not)' >>"$work/files.jsonl"
}

# build_luks <1 | 2> <MiB> <options…> : one disk with LUKS and ext4 in it, opened by the passphrase or by a key file in another slot
build_luks() {
  local version=$1 size=$2
  shift 2
  make_images 1 "$size"
  attach
  luks_format "${disks[0]}" --type "luks$version" "$@"
  head -c 4096 /dev/urandom >"$work/key.bin"
  if [[ $version == 2 ]]; then
    printf '%s' "$passphrase" | cryptsetup luksAddKey --batch-mode --key-file - --pbkdf argon2i --pbkdf-memory 32768 --pbkdf-parallel 2 --pbkdf-force-iterations 4 "${disks[0]}" "$work/key.bin"
  else
    printf '%s' "$passphrase" | cryptsetup luksAddKey --batch-mode --key-file - --iter-time 100 "${disks[0]}" "$work/key.bin"
  fi
  luks_open "${disks[0]}" fixture_crypt
  mkfs.ext4 -q -F -O ^has_journal -N 128 -L geheim /dev/mapper/fixture_crypt
  fill_tiny /dev/mapper/fixture_crypt geheim
  umount "$work/mnt"
  close_mappers
  report luksDump cryptsetup luksDump "${disks[0]}" >/dev/null
  save_crypt
}

# As an installed Linux has it: a partition, LUKS in it, a volume group in that.
build_luks_lvm() {
  make_images 1 160
  printf 'label: gpt\nsize=20MiB, name=boot\nname=crypt\n' | sfdisk --quiet "${images[0]}"
  attach
  mkfs.ext4 -q -F -L boot "${disks[0]}p1"
  luks_format "${disks[0]}p2" --type luks2 --pbkdf argon2id --pbkdf-memory 65536 --pbkdf-parallel 4 --pbkdf-force-iterations 4
  luks_open "${disks[0]}p2" fixture_crypt
  lvm_ pvcreate --yes /dev/mapper/fixture_crypt
  lvm_ vgcreate vg1 /dev/mapper/fixture_crypt
  lvm_ lvcreate --yes --size 40M --name root vg1
  lvm_ lvcreate --yes --extents 100%FREE --name home vg1
  udevadm settle || true
  mkfs.ext4 -q -F -O ^has_journal -N 128 -L root /dev/vg1/root
  fill_tiny /dev/vg1/root root
  umount "$work/mnt"
  mkfs.btrfs --quiet --force --mixed --label home /dev/vg1/home
  fill_tiny /dev/vg1/home home
  umount "$work/mnt"
  lvm_ vgchange --activate n vg1
  close_mappers
  save_crypt
}

# As a NAS has it: LUKS on a RAID 5.
build_luks_raid() {
  make_images 3 64
  attach
  create_md fixture 1.2 5 --chunk=64 -- "${disks[@]}"
  luks_format "${arrays[0]}" --type luks1 --iter-time 100
  luks_open "${arrays[0]}" fixture_crypt
  mkfs.ext4 -q -F -O ^has_journal -N 128 -L geheim /dev/mapper/fixture_crypt
  fill_tiny /dev/mapper/fixture_crypt geheim
  umount "$work/mnt"
  close_mappers
  stop_md
  save_crypt
}

# Two disks, each encrypted by itself, with one Btrfs over both.
build_luks_btrfs() {
  make_images 2 160
  attach
  luks_format "${disks[0]}" --type luks2 --pbkdf pbkdf2 --pbkdf-force-iterations 1000
  luks_format "${disks[1]}" --type luks2 --pbkdf pbkdf2 --pbkdf-force-iterations 1000
  luks_open "${disks[0]}" fixture_crypt
  luks_open "${disks[1]}" fixture_crypt2
  mkfs.btrfs --quiet --force --label beide --data raid1 --metadata raid1 /dev/mapper/fixture_crypt /dev/mapper/fixture_crypt2
  btrfs device scan /dev/mapper/fixture_crypt /dev/mapper/fixture_crypt2
  fill_tiny /dev/mapper/fixture_crypt beide
  umount "$work/mnt"
  close_mappers
  save_crypt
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
  make_images 3 160 # the least mkfs.btrfs takes for a mirror is 110 MiB for each device
  attach
  mkfs.btrfs --quiet --force --label fixture --data raid1 --metadata raid1 "${disks[@]}"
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
    zfs-*) "build_zfs_${name#zfs-}" ;;
    formatted-*) build_formatted "${name#formatted-}" ;;
    types) build_types ;;
    luks1-xts) build_luks 1 40 --cipher aes-xts-plain64 --key-size 512 --hash sha256 --iter-time 100 ;;
    luks1-cbc) build_luks 1 40 --cipher aes-cbc-essiv:sha256 --key-size 256 --hash sha1 --iter-time 100 ;;
    luks2) build_luks 2 64 --pbkdf argon2id --pbkdf-memory 65536 --pbkdf-parallel 4 --pbkdf-force-iterations 4 ;;
    luks2-4k) build_luks 2 64 --sector-size 4096 --cipher aes-xts-plain64 --key-size 256 --hash sha512 --pbkdf pbkdf2 --pbkdf-force-iterations 1000 ;;
    luks-*) "build_luks_${name#luks-}" ;;
    btrfs-raid1) build_btrfs ;;
    shr) build_shr ;;
    lvm-thin) build_lvm_thin ;;
    lvm-raid) build_lvm_raid ;;
    btrfs-packed) build_btrfs_packed ;;
    many-files) build_many_files ;;
    md-raid0-ntfs) build_md_raid0_ntfs ;;
    md-raid5-parts) build_md_raid5_parts ;;
    md-raid6-xfs) build_md_raid6_xfs ;;
    large-ext4) build_large_ext4 ;;
    large-xfs) build_large_xfs ;;
    large-btrfs) build_large_btrfs ;;
    large-ntfs) build_large_ntfs ;;
    large-ntfs-raid0) build_large_ntfs_raid0 ;;
    ext4-crash) build_ext4_crash ;;
    del-*) build_deleted "${name#del-}" ;;
    layout-*) IFS=- read -r _ level layout <<<"$name" && build_layout "$level" "$layout" ;;
    *) echo "unknown array: $name" >&2 && return 1 ;;
  esac
}

if [[ ${1:-} == --section ]]; then
  build_section "$2" "$3"
else
  build_all "$(readlink -m "${1:?the folder to write to}")" "${2:-data}"
fi
