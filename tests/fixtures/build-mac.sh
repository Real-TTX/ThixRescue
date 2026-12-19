#!/usr/bin/env bash
#
# Makes disks with APFS as macOS writes them: on image files that are attached as disks, so only on a throw-away Mac of GitHub (.github/workflows/fixtures.yml, set "apfs").
#   tests/fixtures/build-mac.sh <folder>
#
# apfs-files: two volumes (one tells upper from lower case) with packed files, holes, links and clones; a third one is encrypted. apfs-deleted: files that were deleted.
# apfs-fusion: one container over two disks.
set -euo pipefail
[[ -n ${GITHUB_ACTIONS:-} ]] || { echo "This script attaches disks: it only runs on GitHub." >&2; exit 1; }
mkdir -p "${1:?the folder to write to}"
out=$(cd "$1" && pwd)
work=$(mktemp -d)
export LC_ALL=en_US.UTF-8

attach() { # attach <image> : the device without a partition of its own
  hdiutil attach -nomount -noverify -imagekey diskimage-class=CRawDiskImage "$1" | awk 'NR == 1 { print $1 }'
}

# entry <volume> <name> <path>
entry() {
  jq -nc --arg volume "$1" --arg name "$2" --arg sha256 "$(shasum -a 256 "$3" | cut -d ' ' -f 1)" --argjson size "$(stat -f %z "$3")" --argjson time "$(stat -f %m "$3")" \
    '{volume: $volume, name: $name, size: $size, time: $time, sha256: $sha256}'
}

list_files() { # list_files <folder> <volume>
  (cd "$1" && find . -type f -not -path './.fseventsd/*' -not -path './.Spotlight-V100/*' -not -path './.Trashes/*' -not -name '.DS_Store' | sed 's|^\./||' | LC_ALL=C sort | while read -r file; do entry "$2" "$file" "$file"; done)
}

# As in build-fixtures.sh: "SPARSE", the length, then every block of 4 KiB that holds something behind its offset.
pack_sparse() {
  python3 - "$1" <<'PYTHON'
import os, struct, sys
image = os.open(sys.argv[1], os.O_RDONLY)
size = os.lseek(image, 0, os.SEEK_END)
out = sys.stdout.buffer
out.write(b"SPARSE\0\0" + struct.pack("<Q", size))
position = 0
while position < size:
    block = os.pread(image, 1 << 20, position)
    if block.count(0) != len(block):
        for start in range(0, len(block), 4096):
            part = block[start:start + 4096]
            if part.count(0) != len(part):
                out.write(struct.pack("<Q", position + start) + part.ljust(4096, b"\0"))
    position += len(block)
PYTHON
}

save() { # save <name> <images…>
  local name=$1 index=0 image
  shift
  mkdir -p "$out/$name"
  : >"$work/members.jsonl"
  for image in "$@"; do
    pack_sparse "$image" | gzip -9 -n >"$out/$name/$index.img.gz"
    jq -nc --arg file "$index.img.gz" '{file: $file, serial: "", memberships: []}' >>"$work/members.jsonl"
    index=$((index + 1))
  done
  jq -n --arg array "$name" --arg kernel "macOS $(sw_vers -productVersion)" --slurpfile members "$work/members.jsonl" --slurpfile files "$work/files.jsonl" --rawfile report "$work/report.txt" \
    '{array: $array, kernel: $kernel, partitions: [], members: $members, files: $files, reports: {diskutil: $report}}' >"$out/$name/expected.json"
}

write_text() { # write_text <path> <lines>
  mkdir -p "$(dirname "$1")"
  awk -v lines="$2" 'BEGIN { for (line = 1; line <= lines; line++) print line " Zeile mit etwas Text " line * 7 }' >"$1"
}

write_random() { mkdir -p "$(dirname "$1")"; head -c "$2" /dev/urandom >"$1"; }

# ---- Files of every kind ------------------------------------------------------------------------------------------------------------------

files=$work/files.img
mkfile -n 2g "$files" # a container takes one volume for every 512 MB
disk=$(attach "$files")
diskutil partitionDisk "$disk" 1 GPT APFS Daten 100%
container=$(diskutil info -plist /Volumes/Daten | plutil -extract ParentWholeDisk raw -)
diskutil apfs addVolume "$container" "Case-sensitive APFS" Genau
v=/Volumes/Daten
write_text "$v/Dokumente/brief.txt" 900
write_text "$v/Fotos/Urlaub 2019/Ein langer Dateiname mit Umlauten äöü und Leerzeichen.txt" 2
write_random "$v/Fotos/Urlaub 2019/bild1.bin" 300000
write_text "$v/gross.txt" 60000
: >"$v/leer.txt"
for index in $(seq 1 500); do echo "content $index" >"$v/Fotos/Datei mit einem langen Namen, wie sie in Sammlungen vorkommt, Nummer $index.txt"; done
cp -c "$v/gross.txt" "$v/klon.txt" # shares its blocks
echo "and one line more" >>"$v/klon.txt"
ln -s Dokumente/brief.txt "$v/link.txt"
ln "$v/Dokumente/brief.txt" "$v/Dokumente/zweiter Name.txt"
python3 - "$v/loch.bin" <<'PYTHON'
import sys
with open(sys.argv[1], "wb") as file:
    for place in (0, 3000000, 9000001):
        file.seek(place)
        file.write(b"at %d" % place)
PYTHON
python3 - "$v/stueckweise.bin" "$v/daneben.bin" <<'PYTHON'
import os, sys
for number in range(12):
    for name, size in zip(sys.argv[1:], (60000, 30000)):
        with open(name, "ab") as file:
            file.write(os.urandom(size))
            file.flush()
            os.fsync(file.fileno())
PYTHON
# packed by the file system, in every way there is
for kind in ZLIB LZVN LZFSE; do
  write_text "$v/Gepackt/$kind gross.txt" 12000
  write_text "$v/Gepackt/$kind klein.txt" 12
  write_random "$v/Gepackt/$kind zufall.bin" 200000
  cat "$v/Gepackt/$kind gross.txt" "$v/Gepackt/$kind zufall.bin" >"$v/Gepackt/$kind gemischt.bin"
  afsctool -c -T "$kind" "$v/Gepackt/$kind gross.txt" "$v/Gepackt/$kind klein.txt" "$v/Gepackt/$kind gemischt.bin" || true
done
write_text "$v/Gepackt/ditto/eins.txt" 8000
ditto --hfsCompression "$v/Gepackt/ditto" "$v/Gepackt/ditto2"
ls -lOR "$v/Gepackt"
xattr -w info.test "a note" "$v/Dokumente/brief.txt"
write_text /Volumes/Genau/Name.txt 5
write_text /Volumes/Genau/NAME.txt 6
write_text "/Volumes/Genau/Größe/ä.txt" 7
# a snapshot needs a right only Apple's programs have: Time Machine makes one
sudo tmutil localsnapshot "$v" || true
diskutil apfs listSnapshots "$v" || true
sync
list_files "$v" Daten >"$work/files.jsonl"
list_files /Volumes/Genau Genau >>"$work/files.jsonl"
echo "written behind the snapshot" >"$v/spaeter.txt"
entry Daten spaeter.txt "$v/spaeter.txt" >>"$work/files.jsonl"
diskutil apfs addVolume "$container" APFS Geheim -passphrase "ein geheimes Passwort"
echo "nobody reads this" >/Volumes/Geheim/geheim.txt
sync
diskutil apfs list "$container" | tee "$work/report.txt"
diskutil eject "$disk" || hdiutil detach "$disk" -force
save apfs-files "$files"

# ---- Deleted files ---------------------------------------------------------------------------------------------------------------------------

deleted=$work/deleted.img
mkfile -n 160m "$deleted"
disk=$(attach "$deleted")
diskutil partitionDisk "$disk" 1 GPT APFS Loeschen 100%
v=/Volumes/Loeschen
write_text "$v/bleibt.txt" 3
write_random "$v/Fotos/Urlaub/bild1.bin" 300000
write_text "$v/Fotos/Urlaub/Ein langer Name äöü.txt" 4
write_text "$v/Dokumente/brief.txt" 900
write_text "$v/gross.txt" 60000
write_text "$v/Alt/Unterordner/liste.txt" 3000
sync
sleep 12 # so that the state is written as one of its own
list_files "$v" deleted | jq -c 'select(.name != "bleibt.txt")' >"$work/files.jsonl"
rm -r "$v/Fotos/Urlaub" "$v/Dokumente/brief.txt" "$v/gross.txt" "$v/Alt"
sync
sleep 5
list_files "$v" live >>"$work/files.jsonl"
diskutil apfs list | tee "$work/report.txt" >/dev/null
diskutil eject "$disk" || hdiutil detach "$disk" -force
save apfs-deleted "$deleted"

# ---- One container over two disks --------------------------------------------------------------------------------------------------------------

mkfile -n 100m "$work/fast.img"
mkfile -n 160m "$work/slow.img"
fast=$(attach "$work/fast.img")
slow=$(attach "$work/slow.img")
diskutil partitionDisk "$fast" 1 GPT free leer 100% || true
diskutil partitionDisk "$slow" 1 GPT free leer 100% || true
if container=$(sudo diskutil apfs createContainer -main "$fast" -secondary "$slow" | tee /dev/stderr | awk '/Disk from APFS operation|Created new APFS Container/ { print $NF }' | tail -1) && [[ -n $container ]]; then
  diskutil apfs addVolume "$container" APFS Fusion
  write_text /Volumes/Fusion/Dokumente/brief.txt 900
  write_random /Volumes/Fusion/zufall.bin 60000000
  write_text /Volumes/Fusion/gross.txt 90000
  sync
  list_files /Volumes/Fusion Fusion >"$work/files.jsonl"
  diskutil apfs list "$container" | tee "$work/report.txt"
  diskutil eject "$container" || true
  hdiutil detach "$fast" -force || true
  hdiutil detach "$slow" -force || true
  save apfs-fusion "$work/fast.img" "$work/slow.img"
else
  echo "::warning::no container over two disks"
fi

# ---- HFS+ ---------------------------------------------------------------------------------------------------------------------------------------

mkfile -n 100m "$work/hfs.img"
disk=$(attach "$work/hfs.img")
diskutil partitionDisk "$disk" 1 GPT JHFS+ Alt 100%
v=/Volumes/Alt
write_text "$v/Dokumente/brief.txt" 900
write_text "$v/Größe/Übung.txt" 3
write_random "$v/Fotos/bild1.bin" 300000
for index in $(seq 1 300); do echo "content $index" >"$v/Fotos/Datei mit einem langen Namen, wie sie in Sammlungen vorkommt, Nummer $index.txt"; done
ditto --hfsCompression "$v/Dokumente" "$v/Gepackt"
sync
list_files "$v" Alt >"$work/files.jsonl"
diskutil info "$v" | tee "$work/report.txt" >/dev/null
diskutil eject "$disk" || hdiutil detach "$disk" -force
save hfs-files "$work/hfs.img"
du -sh "$out"/*
