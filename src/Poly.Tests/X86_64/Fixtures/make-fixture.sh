#!/bin/sh
set -eu
cd "$(dirname "$0")"
clang -O0 -fno-pic -fno-pie -nostdlib -static \
  -fno-asynchronous-unwind-tables -fno-stack-protector \
  -Wl,-e,add_i32 -o fixture.elf fixture.c extra.s
objdump -d -M intel fixture.elf > fixture.dump.txt
