using System;
using SharpOS.Std.Pipes;

namespace Shell
{
    /// <summary>What ls / dir sends on stdout: a file or directory as an object.</summary>
    [Message]
    public sealed class DirEntry
    {
        public string Name;
        public string Path;
        public string Directory;
        public bool IsDirectory;
        public long Size;
        public DateTime Modified;
        public string Extension;
    }

    /// <summary>What df sends on stdout: a volume's capacity and usage.</summary>
    [Message]
    public sealed class VolumeInfo
    {
        public string Volume;
        public long SizeBytes;
        public long UsedBytes;
        public long FreeBytes;
        public long UsedPercent;
    }

    /// <summary>What env (without a program) and export (without arguments) send on stdout.</summary>
    [Message]
    public sealed class EnvVar
    {
        public string Name;
        public string Value;
    }

    /// <summary>What history sends on stdout: one command from the prompt's history.</summary>
    [Message]
    public sealed class HistoryEntry
    {
        public int Index;
        public string Command;
    }

    /// <summary>What which sends on stdout: how a command name resolves.</summary>
    [Message]
    public sealed class CommandInfo
    {
        public string Name;
        public string Kind;
        public string Path;
        public string Target;
    }

    /// <summary>What buildinfo sends on stdout: whether programs announce their build line.</summary>
    [Message]
    public sealed class BuildInfoState
    {
        public bool Enabled;
    }

    /// <summary>What help sends on stdout: a structured command or topic summary.</summary>
    [Message]
    public sealed class HelpEntry
    {
        public string Category;
        public string Topic;
        public string Summary;
    }
}
