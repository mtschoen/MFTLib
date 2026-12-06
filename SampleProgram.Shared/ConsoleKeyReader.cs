#if SAMPLE_WATCH
namespace SampleProgram.Watch;
#elif VOLUME_ACCURACY
namespace VolumeAccuracy;
#else
namespace SampleProgram.Direct;
#endif

sealed class ConsoleKeyReader : TextReader
{
    internal static TextReader Create() => Console.IsInputRedirected ? Console.In : new ConsoleKeyReader();
    public override int Read() => Console.ReadKey(intercept: true).KeyChar;
}
