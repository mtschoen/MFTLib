using SampleProgram.Direct;

var host = new SampleHost(Console.Out, ConsoleKeyReader.Create(), AppContext.BaseDirectory, TimeProvider.System);
return host.RunAndPause(args, SampleHost.OwnsConsoleWindowNative());
