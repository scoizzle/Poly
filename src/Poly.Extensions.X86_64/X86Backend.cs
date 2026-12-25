namespace Poly.Extensions.X86_64;

/// <summary>The one backend the front end uses. Tests may replace it with another decoder; nothing above it names one.</summary>
internal static class X86Backend {
    public static IX86DecoderBackend Current { get; set; } = new IcedX86Backend();

    /// <summary>The backend in use, or the Iced one after a test restored it.</summary>
    public static IX86DecoderBackend Shared => Current;
}
