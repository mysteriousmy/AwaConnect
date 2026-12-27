#!/usr/bin/env bash
# Convert our vector mark into platform containers with no external assets.
set -euo pipefail
cd "$(dirname "$0")/.."
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
for size in 16 20 24 32 40 48 64 128 256 512 1024; do
  rsvg-convert -w "$size" -h "$size" assets/awaconnect.svg >"$tmp/$size.png"
done
magick "$tmp"/{16,20,24,32,40,48,64,128,256}.png -strip assets/awaconnect.ico
# A .icns is a sequence of tagged PNG blocks with big endian lengths.
# The same 32px representation serves a 16pt retina and a 32pt standard slot.
perl -e '
  use strict; use warnings;
  my $folder=shift; my $content="";
  for (["icp4",16],["icp5",32],["icp6",64],["ic07",128],["ic08",256],
       ["ic09",512],["ic10",1024],["ic11",32],["ic12",64],["ic13",256],["ic14",512]) {
    my ($code,$size)=@$_;
    open my $file,"<:raw","$folder/$size.png" or die $!;
    local $/;
    my $png=<$file>;
    $content .= $code.pack("N",length($png)+8).$png;
  }
  print "icns",pack("N",length($content)+8),$content;
' "$tmp" >assets/awaconnect.icns
