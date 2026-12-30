using System;
using System.Runtime;
using SharpOS.AppSdk;
using SharpOS.Std.Pipes;

namespace PipeApps
{
    // SAMPLE_VIEWFILT min — a stage with no class of its own (step197): passes
    // on, untranslated, the messages whose Level is at least min.
    internal static unsafe class AppEntry
    {
        [RuntimeExport("SharpAppEntry")]
        private static int SharpAppEntry(ulong startupPointer)
        {
            AppRuntime.Initialize((AppStartupBlock*)startupPointer);
            return AppRuntime.Finish(Run(StressArgs.Apply(AppHost.Arguments)));
        }

        private static int Main() => Run(AppHost.Arguments);

        private static int Run(string[] args)
        {
            if (!NumberArg.TryFirst(args, "SAMPLE_VIEWFILT", "SAMPLE_VIEWFILT [min] — the messages whose Level is min (0) or more", 0, out long min, out int exit))
                return exit;
            Pipe.Read().Where(v => v["Level"] >= min).WriteTo();
            return 0;
        }
    }
}
