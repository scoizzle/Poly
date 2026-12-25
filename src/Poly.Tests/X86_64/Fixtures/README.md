# x86_64 ELF fixture

Tiny statically linked x86-64 SysV ELF executable with function symbols, used by the x86_64 front-end tests.

Source: `fixture.c` and `extra.s`. Exact command (clang 21.1.8, x86-64 Linux):

```sh
clang -O0 -fno-pic -fno-pie -nostdlib -static \
  -fno-asynchronous-unwind-tables -fno-stack-protector \
  -Wl,-e,add_i32 -o fixture.elf fixture.c extra.s
```

Reference decoder listing: `fixture.dump.txt`, produced with:

```sh
objdump -d -M intel fixture.elf
```

`fixture.elf` is checked in (small) so the in-process tests need no compiler or subprocess.
