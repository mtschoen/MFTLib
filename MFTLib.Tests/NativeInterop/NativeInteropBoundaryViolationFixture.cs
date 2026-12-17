using MFTLib.Index;

namespace MFTLib.Tests.NativeInterop;

static class NativeInteropBoundaryViolationFixture
{
    internal static VolumeKey ForbiddenReference() => default;
}
