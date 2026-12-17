using System.Runtime.InteropServices;

namespace MFTLib.NativeInterop;

/// <summary>Owns a stable native control block until cancellation and allowance writes have drained.</summary>
sealed unsafe class NativeParseControlScope : IDisposable
{
    readonly ParseThreadAllowance? _allowance;
    readonly CancellationTokenRegistration _registration;

    internal NativeParseControlScope(CancellationToken cancellationToken, ParseThreadAllowance? allowance = null)
    {
        var control = (MftParseControl*)NativeMemory.AllocZeroed((nuint)sizeof(MftParseControl));
        Address = (IntPtr)control;
        try
        {
            _registration = cancellationToken.Register(RequestCancel);
            allowance?.Attach(&control->ParseThreadAllowance);
            _allowance = allowance;
        }
        catch
        {
            _registration.Dispose();
            NativeMemory.Free(control);
            throw;
        }
    }

    internal IntPtr Address { get; private set; }

    void RequestCancel()
    {
        Volatile.Write(ref ((MftParseControl*)Address)->CancelRequested, 1);
    }

    public void Dispose()
    {
        if (Address == IntPtr.Zero)
        {
            return;
        }

        _registration.Dispose();
        _allowance?.Detach();
        NativeMemory.Free((void*)Address);
        Address = IntPtr.Zero;
    }
}
