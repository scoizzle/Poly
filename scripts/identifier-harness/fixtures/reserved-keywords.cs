namespace Fixture.Reserved;

abstract class ReservedWords {
    public delegate void Handler();
    public event Handler? Changed;

    extern void External();
    unsafe void Unsafe() {
        fixed (int* pointer = null) { }
        stackalloc int[1];
        _ = sizeof(int);
    }

    public static explicit operator int(ReservedWords value) => 0;
    public static implicit operator ReservedWords(int value) => new ReservedWords();
    public virtual void Virtual() {
        lock (this) {
            checked { }
            unchecked { }
        }
    }

    public void Params(params int[] values) { }
    public void Ref(ref int value) { value++; }
    void Locals() {
        Handler handler = () => { };
        var checkedValue = checked(1 + 2);
        var uncheckedValue = unchecked(1 + 2);
        _ = handler;
        _ = checkedValue + uncheckedValue;
    }
}
