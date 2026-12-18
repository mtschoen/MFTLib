using MFTLib;

namespace VolumeAccuracy;

// The accuracy check reads an MFT in this process, with no broker and no watch: the live volume of an elevated run.
// It never caches, so every run scans.
partial class SampleHost
{
    internal int Run(string[] arguments)
    {
        if (!VolumeAccuracyArguments.TryParse(arguments, out var parsed, out var error))
        {
            _output.WriteLine(error);
            _output.WriteLine(VolumeAccuracyArguments.Usage);
            return 2;
        }

        var need = OperatingSystem.IsWindows() ? ElevationNeed.SelfElevate : ElevationNeed.None;
        return RunWithElevation(arguments, need, () => RunSynchronously(cancellationToken =>
        {
            var source = MftIndexSources.FromLocalVolumes(new MftScanOptions { IncludeFreed = parsed.IncludeFreed });
            return RunSourceAsync(parsed, source, parsed.Volume, cancellationToken);
        }));
    }
}
