#!/usr/bin/env bash
#
# Writes one file of every kind the search by contents knows (ThixRescue.Core/Search), with the programs people use. Everything in them is made up here.
#   tests/fixtures/build-types.sh <folder>
#
# A kind whose program is missing is left out.
set -uo pipefail
cd "${1:?the folder to write to}"
export HOME=${HOME:-/tmp} LC_ALL=C.UTF-8
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
make() { echo "-- $1"; shift; "$@" || echo "::warning::could not be made: $*"; }

# ---- Pictures
make jpg convert -size 800x600 -seed 1 plasma:fractal -quality 85 foto.jpg
make exif exiftool -q -overwrite_original -Make=Testkamera -Model="Testkamera X100" -DateTimeOriginal="2019:08:14 12:33:05" -CreateDate="2019:08:14 12:33:05" "-ThumbnailImage<=foto.jpg" foto.jpg
make progressive convert -size 640x480 -seed 2 plasma:fractal -interlace JPEG -quality 80 progressiv.jpg
make restart convert -size 640x480 -seed 3 plasma:fractal -define jpeg:restart-interval=8 -quality 80 abschnitte.jpg
make png convert -size 320x240 -seed 4 plasma:fractal bild.png
make gif convert -size 120x90 -delay 20 -seed 5 plasma:red-blue plasma:green-yellow plasma:blue-white -loop 0 bewegt.gif
make bmp convert -size 200x150 -seed 6 plasma:fractal bmp3:bild.bmp
make tif convert -size 300x200 -seed 7 plasma:fractal -compress lzw bild.tif
make tif convert -size 300x200 -seed 8 plasma:fractal plasma:red-blue -compress zip -endian MSB seiten.tif
make webp convert -size 320x240 -seed 9 plasma:fractal -quality 70 bild.webp
make psd convert -size 200x150 -seed 10 plasma:fractal -compress RLE bild.psd
convert -size 640x480 -seed 11 plasma:fractal "$work/heic.png"
make heic heif-enc -q 50 -o bild.heic "$work/heic.png"
make avif heif-enc -A -q 50 -o bild.avif "$work/heic.png"
make jp2 convert -size 200x150 -seed 12 plasma:fractal bild.jp2

# ---- Films and sound
ffmpeg() { command ffmpeg -hide_banner -loglevel error -nostdin -y "$@"; }
film=(-f lavfi -i testsrc2=size=320x240:rate=25:duration=3)
sound=(-f lavfi -i "sine=frequency=440:duration=3,volume=0.5")
make mp4 ffmpeg "${film[@]}" "${sound[@]}" -c:v libx264 -preset ultrafast -c:a aac -metadata creation_time=2020-05-01T10:20:30Z film.mp4
make mp4-fast ffmpeg "${film[@]}" "${sound[@]}" -c:v libx264 -preset ultrafast -c:a aac -movflags +faststart schnellstart.mp4
make mp4-fragments ffmpeg "${film[@]}" -c:v libx264 -preset ultrafast -movflags frag_keyframe+empty_moov -g 10 stream.mp4
make mov ffmpeg "${film[@]}" "${sound[@]}" -c:v mpeg4 -c:a pcm_s16le film.mov
make m4a ffmpeg "${sound[@]}" -c:a aac ton.m4a
make 3gp ffmpeg "${film[@]}" -s 176x144 -c:v h263 -an handy.3gp
make mkv ffmpeg "${film[@]}" "${sound[@]}" -c:v libx264 -preset ultrafast -c:a aac film.mkv
make webm ffmpeg "${film[@]}" -c:v libvpx -b:v 200k film.webm
make avi ffmpeg "${film[@]}" "${sound[@]}" -c:v mpeg4 -c:a mp3 film.avi
make mts ffmpeg "${film[@]}" -c:v libx264 -preset ultrafast -f mpegts -mpegts_m2ts_mode 1 film.mts
make ts ffmpeg "${film[@]}" -c:v libx264 -preset ultrafast -f mpegts film.ts
make mpg ffmpeg "${film[@]}" "${sound[@]}" -c:v mpeg2video -c:a mp2 -f vob film.mpg
make wmv ffmpeg "${film[@]}" "${sound[@]}" -c:v wmv2 -c:a wmav2 film.wmv
make flv ffmpeg "${film[@]}" "${sound[@]}" -ar 44100 -c:v flv -c:a mp3 film.flv
make mp3 ffmpeg "${sound[@]}" -c:a libmp3lame -b:a 128k -metadata title="Ein Lied" -metadata artist="Die Band" lied.mp3
make mp3-vbr ffmpeg "${sound[@]}" -c:a libmp3lame -q:a 5 -id3v2_version 0 -write_id3v1 1 -metadata title=Altes ohne.mp3
make wav ffmpeg "${sound[@]}" ton.wav
make aiff ffmpeg "${sound[@]}" ton.aiff
make flac ffmpeg "${sound[@]}" -c:a flac ton.flac
make ogg ffmpeg "${sound[@]}" -c:a libvorbis ton.ogg
make opus ffmpeg "${sound[@]}" -c:a libopus ton.opus

# ---- Documents
python3 - "$work" <<'PYTHON'
import sys
lines = [f"Zeile {number}: Der schnelle braune Fuchs springt über den faulen Hund." for number in range(400)]
open(sys.argv[1] + "/text.txt", "w", encoding="utf-8").write("\n".join(lines))
open(sys.argv[1] + "/tabelle.csv", "w", encoding="utf-8").write("\n".join(f"{number},{number * number},Wert {number % 7}" for number in range(600)))
PYTHON
office() { timeout 120 soffice --headless --norestore "-env:UserInstallation=file://$work/profile" --convert-to "$1" --outdir "$work/out" "$2" >/dev/null 2>&1 && cp "$work/out/$(basename "${2%.*}").${1%%:*}" "$3"; }
for kind in docx:docx doc:doc odt:odt rtf:rtf pdf:pdf; do make "${kind%:*}" office "${kind%:*}" "$work/text.txt" "brief.${kind#*:}"; done
for kind in xlsx xls ods; do make "$kind" office "$kind" "$work/tabelle.csv" "tabelle.$kind"; done
convert -size 300x200 plasma:fractal "$work/folie.png"
for kind in pptx ppt odp; do
  timeout 120 soffice --headless --norestore "-env:UserInstallation=file://$work/profile" --infilter=impress_png_Export --convert-to "$kind" --outdir "$work/out" "$work/folie.png" >/dev/null 2>&1
done
make pdf-linear qpdf --linearize brief.pdf linear.pdf
make pdf-cairo convert foto.jpg bild.pdf
make epub python3 - epub.epub <<'PYTHON'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w") as book:
    book.writestr("mimetype", "application/epub+zip", zipfile.ZIP_STORED)
    book.writestr("META-INF/container.xml", "<container/>", zipfile.ZIP_DEFLATED)
    book.writestr("inhalt.xhtml", "<html><body>" + "Text " * 5000 + "</body></html>", zipfile.ZIP_DEFLATED)
PYTHON

# ---- Archives and databases
make zip python3 -m zipfile -c archiv.zip "$work/text.txt" "$work/tabelle.csv"
make zip-stream bash -c "cat '$work/text.txt' | zip -q - - >stream.zip"
make 7z 7z a -bd archiv.7z "$work/text.txt" "$work/tabelle.csv"
make tar tar --format=gnu -cf archiv.tar -C "$work" text.txt tabelle.csv
make tar.gz tar -czf archiv.tar.gz -C "$work" text.txt tabelle.csv
make gz bash -c "gzip -c '$work/text.txt' >text.txt.gz"
make xz bash -c "xz -c '$work/text.txt' >text.txt.xz"
make bz2 bash -c "bzip2 -c '$work/text.txt' >text.txt.bz2"
make zst bash -c "zstd -q -c '$work/text.txt' >text.txt.zst"
make sqlite sqlite3 daten.sqlite "create table t(a, b); with recursive n(i) as (select 1 union all select i + 1 from n where i < 3000) insert into t select i, 'Zeile ' || i from n;"

# ---- Texts with a beginning of their own
{ echo '<!DOCTYPE html>'; echo '<html><head><title>Seite</title></head><body>'; seq -f '<p>Absatz %g</p>' 1 500; echo '</body></html>'; } >seite.html
{ echo '<?xml version="1.0" encoding="UTF-8"?>'; echo '<liste>'; seq -f '<eintrag nummer="%g">Größe</eintrag>' 1 400; echo '</liste>'; } >liste.xml
{ echo '<?xml version="1.0" encoding="UTF-8"?>'; echo '<svg xmlns="http://www.w3.org/2000/svg" width="100" height="100">'; seq -f '<circle cx="%g" cy="50" r="4"/>' 1 300; echo '</svg>'; } >zeichnung.svg
for index in $(seq 1 30); do printf 'BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Person %s\r\nTEL:+49 000 %05d\r\nEND:VCARD\r\n' "$index" "$index"; done >kontakte.vcf
{ printf 'BEGIN:VCALENDAR\r\nVERSION:2.0\r\n'; for index in $(seq 1 30); do printf 'BEGIN:VEVENT\r\nUID:%s\r\nSUMMARY:Termin %s\r\nEND:VEVENT\r\n' "$index" "$index"; done; printf 'END:VCALENDAR\r\n'; } >termine.ics
{ printf 'Received: from example.org by example.net; Mon, 2 Nov 2020 10:00:00 +0100\r\nFrom: Eine Person <person@example.org>\r\nSubject: Testnachricht\r\nDate: Mon, 2 Nov 2020 10:00:00 +0100\r\n\r\n'; seq -f 'Zeile %g der Nachricht' 1 300; } >nachricht.eml
ls -l
