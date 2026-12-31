namespace Fixture.Utf8;

class Utf8Strings {
    void Use() {
        ReadOnlySpan<byte> plain = "hello"u8;
        ReadOnlySpan<byte> verbatim = @"raw\path"u8;
        ReadOnlySpan<byte> raw = """
            content
            """u8;
        _ = plain;
        _ = verbatim;
        _ = raw;
    }
}
