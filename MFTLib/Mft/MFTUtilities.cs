using MFTLib.Index;

namespace MFTLib;

static class MFTUtilities
{
    public static string GetVolumePath(VolumeKey volume) => @$"\\.\{volume.Letter}:";
}
