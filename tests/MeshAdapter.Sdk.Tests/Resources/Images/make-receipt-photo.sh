#!/usr/bin/env bash
# Generates receipt-photo-3072x4096.jpg: a synthetic photo of a till receipt, 3072x4096 like a 12 MP
# phone photo, with sensor-like noise so its size (about 4 MB) matches a real one. Every name, number and date on
# it is made up; there is no personal data. Needs ImageMagick 7 (`magick`) and the Courier New font of macOS.
# The committed JPEG is the fixture; re-running this script gives a similar, not byte-identical, file.
set -euo pipefail
cd "$(dirname "$0")"
font="/System/Library/Fonts/Supplemental/Courier New Bold.ttf"
receipt=$(cat <<'EOF'
     DEMOMARKT MUSTERSTADT
     Beispielgasse 1, 0000 Musterstadt
     UID ATU00000000

  Brot Vollkorn            3,49
  Milch 1l                 1,29
  Aepfel 1kg               2,99
  Kaffee 500g              7,99
  Kaese Bergbauer          4,59
  Wasser 6x1,5l            3,12

  SUMME EUR               23,47
  Bar                     30,00
  Rueckgeld                6,53

  USt 10%  Netto 21,34  USt 2,13

  Datum 14.11.2026   Zeit 17:42
  Bon 4711   Kasse 02
     Vielen Dank fuer Ihren Einkauf
EOF
)
magick -size 3072x4096 xc:'#6b6f73' -attenuate 0.6 +noise Gaussian -blur 0x1 \
  \( -size 2000x3500 xc:'#f4f1ea' -font "$font" -pointsize 74 -fill '#222222' \
     -annotate +60+140 "$receipt" -attenuate 0.35 +noise Gaussian -background none -rotate -3 \) \
  -gravity center -composite -attenuate 0.5 +noise Gaussian -quality 92 -sampling-factor 4:2:0 \
  -strip receipt-photo-3072x4096.jpg
magick identify receipt-photo-3072x4096.jpg
