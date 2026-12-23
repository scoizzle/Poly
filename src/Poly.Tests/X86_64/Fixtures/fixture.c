typedef unsigned long u64;
typedef long i64;

int add_i32(int a, int b) {
    int s = a + b;
    return s;
}

i64 widen_u32(unsigned int x) {
    return (i64)x;
}

i64 sign_extend_i32(int x) {
    return (i64)x;
}

i64 narrow_i64(i64 x) {
    volatile int y = (int)x;
    return (i64)y;
}

unsigned char partial_byte(int x) {
    volatile unsigned char c = (unsigned char)x;
    return c;
}

i64 address_index(i64 *p, unsigned int i) {
    return p[i];
}

int divide_i32(int a, int b) {
    return a / b;
}

i64 divide_i64(i64 a, i64 b) {
    return a / b;
}

i64 branchy(i64 a, i64 b) {
    if (a < b)
        return a + 1;
    return b - 1;
}
