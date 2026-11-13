#!/usr/bin/perl
use strict; use warnings;
$| = 1;
binmode(STDOUT, ':raw'); # values are already raw UTF-8 bytes off the wire - pass through as-is, don't let Perl mangle them via a text-mode layer

my $file = shift @ARGV or die "usage: frpc_decode.pl <file> [--b64]\n";
my $b64 = (shift @ARGV // '') eq '--b64';

open(my $fh, '<:raw', $file) or die $!;
local $/; my $data = <$fh>; close $fh;

if ($b64) {
    $data =~ s/\s+//g;
    require MIME::Base64;
    $data = MIME::Base64::decode_base64($data);
}

my $len = length($data);
my $pos = 0;

sub bytes { my ($n) = @_; die "EOF at pos $pos wanting $n bytes (len=$len)\n" if $pos + $n > $len; my $r = substr($data, $pos, $n); $pos += $n; return $r; }
sub byte { return unpack('C', bytes(1)); }
sub magnitude { my ($n) = @_; my $b = bytes($n); my $v = 0; my @a = unpack('C*', $b);
    for (my $i = $#a; $i >= 0; $i--) { $v = $v*256 + $a[$i]; } return $v; }

sub jsonEscape { my ($s) = @_; my $bs = chr(92); $s =~ s/($bs|")/$bs$1/g; $s =~ s/\n/$bs.'n'/ge; $s =~ s/\r/$bs.'r'/ge; $s =~ s/\t/$bs.'t'/ge; return $s; }

# Returns a Perl data structure: scalar for leaf, [ARRAY] for array, {HASH} (ordered via parallel
# key list) for struct - keeps key ORDER, which a plain hash would lose.
sub readValue {
    my ($depth) = @_;
    die "too deep\n" if $depth > 60;
    my $tag = byte();
    if ($tag == 0x60) { return \"null"; }
    if ($tag == 0x10) { return \"false"; }
    if ($tag == 0x11) { return \"true"; }
    if ($tag == 0x18) { my $b = bytes(8); my $v = unpack('d<', $b); return \"$v"; }
    if ($tag >= 0x20 && $tag <= 0x27) { my $n = ($tag - 0x20) + 1; my $l = magnitude($n); die "bad string len $l\n" if $l > $len; my $s = bytes($l); return ["str", $s]; }
    if ($tag == 0x28) { my $tz = byte(); my $sec = magnitude(4); my $rest = bytes(5); return \"\"datetime(unix=$sec)\""; }
    if ($tag >= 0x30 && $tag <= 0x37) { my $n = ($tag - 0x30) + 1; my $l = magnitude($n); die "bad bin len $l\n" if $l > $len; my $b = bytes($l); return \"\"binary(".length($b)." bytes)\""; }
    if ($tag >= 0x38 && $tag <= 0x3F) { my $n = ($tag - 0x38) + 1; my $v = magnitude($n); return \"$v"; }
    if ($tag >= 0x40 && $tag <= 0x47) { my $n = ($tag - 0x40) + 1; my $v = magnitude($n); return \"-$v"; }
    if ($tag >= 0x50 && $tag <= 0x57) { my $n = ($tag - 0x50) + 1; my $count = magnitude($n); die "bad struct count $count\n" if $count > 10000;
        my @entries;
        for (1..$count) {
            my $klen = byte();
            my $key = bytes($klen);
            my $val = readValue($depth+1);
            push @entries, [$key, $val];
        }
        return ["struct", \@entries];
    }
    if ($tag >= 0x58 && $tag <= 0x5F) { my $n = ($tag - 0x58) + 1; my $count = magnitude($n); die "bad array count $count\n" if $count > 10000;
        my @items;
        for (1..$count) { push @items, readValue($depth+1); }
        return ["array", \@items];
    }
    die "UNKNOWN_TAG(0x" . sprintf("%02x", $tag) . ") at pos " . ($pos-1) . "\n";
}

sub render {
    my ($v, $indent) = @_;
    my $pad = "  " x $indent;
    my $pad1 = "  " x ($indent+1);
    if (ref($v) eq 'SCALAR') { return $$v; }
    if (ref($v) eq 'ARRAY' && $v->[0] eq 'str') { return '"' . jsonEscape($v->[1]) . '"'; }
    if (ref($v) eq 'ARRAY' && $v->[0] eq 'struct') {
        my @entries = @{$v->[1]};
        return "{}" if !@entries;
        my @lines = map { $pad1 . '"' . jsonEscape($_->[0]) . '": ' . render($_->[1], $indent+1) } @entries;
        return "{\n" . join(",\n", @lines) . "\n$pad}";
    }
    if (ref($v) eq 'ARRAY' && $v->[0] eq 'array') {
        my @items = @{$v->[1]};
        return "[]" if !@items;
        my @lines = map { $pad1 . render($_, $indent+1) } @items;
        return "[\n" . join(",\n", @lines) . "\n$pad]";
    }
    return "null";
}

my $m1=byte(); my $m2=byte(); my $m3=byte(); my $m4=byte();
printf STDERR ("magic: %02x %02x %02x %02x\n", $m1,$m2,$m3,$m4);

if (substr($data, 4, 1) eq "\x68") {
    my $callTag = byte();
    my $nameLen = byte();
    my $name = bytes($nameLen);
    print "CALL $name(\n";
    my @params;
    while ($pos < $len) { push @params, readValue(0); }
    print join(",\n", map { "  " . render($_, 1) } @params), "\n";
    print ")\n";
} else {
    my $respTag = byte();
    printf STDERR ("resp tag: 0x%02x\n", $respTag);
    my $v = readValue(0);
    print render($v, 0), "\n";
    print STDERR "-- trailing bytes: ", $len - $pos, "\n" if $pos < $len;
}
