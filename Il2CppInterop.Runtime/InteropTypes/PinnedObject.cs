using System;
using System.Threading;
using Il2CppInterop.Common;

namespace Il2CppInterop.Runtime.InteropTypes;

public sealed class PinnedObject<T>(T value) : IDisposable where T : Object?, IIl2CppType<T>
{
    public T Value { get; } = value;
    private bool _disposedValue;
    private readonly nint _gcHandle = value is null ? nint.Zero : IL2CPP.il2cpp_gchandle_new(value.Pointer, true);

    private void Dispose(bool disposing)
    {
        if (!Interlocked.Exchange(ref _disposedValue, true))
        {
            if (_gcHandle != nint.Zero)
            {
                IL2CPP.il2cpp_gchandle_free(_gcHandle);
            }
        }
    }

    ~PinnedObject()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
