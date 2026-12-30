using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SharpOS.AppSdk;
using SharpOS.Std.Pipes;

namespace Shell
{
    // Object-emitting shell builtins (dual channel, matching FETCH and ps):
    //   - FD 1 (output): typed [Message] objects with PipeHints.NotForTerminal
    //     -> pipes / KQL / Inspector table & tree;
    //   - FD 3 (stdtext): human-readable text with PipeHints.DescribesOutput
    //     -> terminal screen & explicit `3>&1 >&- | less`, suppressed when FD 1 is piped/redirected.
    //
    // Intentionally NOT objectified (kept as string/bytes for POSIX & script compatibility):
    //   echo, pwd, cat/type, and control/side-effect builtins (cd, mkdir, rm, ...).
    internal sealed unsafe partial class Executor
    {
        private static bool WritesObjects(string verb, List<string> args)
            => verb == "ls" || verb == "dir" || verb == "df" || verb == "history"
               || verb == "which" || verb == "help" || verb == "buildinfo"
               || (verb == "env" && !EnvStartsProgram(args))
               || (verb == "export" && args.Count == 0);

        private int RunObjectBuiltinStage(string verb, List<string> args, PipeWriteEnd output, PipeWriteEnd textEnd)
        {
            bool outputIsTerminal = output == null || output.IsScreen;
            bool hints = Pipe.HintsHonoured;
            bool textLeftOut = hints && !outputIsTerminal;

            TextWriter text = TextWriter.Null;
            bool ownsText = false;
            bool paintColors = false;

            try
            {
                if (textEnd != null)
                {
                    if (textEnd.IsScreen && textLeftOut)
                    {
                        textEnd.Dispose();
                    }
                    else
                    {
                        paintColors = textEnd.IsScreen;
                        text = textEnd.WriteTerminalText();
                        ownsText = true;
                    }
                }
                else if (output == null && !textLeftOut)
                {
                    // Fallback when screen pipes are unavailable (CanShow == false).
                    paintColors = true;
                    text = new DirectTerminalWriter();
                }

                if (verb == "ls" || verb == "dir") return ListObjects(args, output, text, paintColors);
                if (verb == "df") return DiskFreeObjects(output, text);
                if (verb == "env" || verb == "export") return EnvObjects(args, output, text);
                if (verb == "history") return HistoryObjects(output, text);
                if (verb == "which") return WhichObjects(args, output, text);
                if (verb == "buildinfo") return BuildInfoObjects(args, output, text);
                if (verb == "help") return HelpObjects(output, text);
                return 1;
            }
            catch (PipeException)
            {
                return QuietExitCode;
            }
            finally
            {
                if (ownsText)
                {
                    try { text.Dispose(); }
                    catch (PipeException) { }
                }
            }
        }

        private static PipeWriter<T> OpenObjectOutput<T>(PipeWriteEnd output) where T : class
        {
            if (output != null) return output.Write<T>(PipeHints.NotForTerminal);
            return Pipe.HintsHonoured ? null : PipeWriter<T>.ToScreen();
        }

        private static void WriteTextPainted(TextWriter text, bool paint, string sgr, string value)
        {
            if (paint) { text.Write(sgr); text.Write(value); text.Write("\u001b[0m"); }
            else text.Write(value);
        }

        // Direct fallback writer when CanShow is false (no thread backend).
        private sealed class DirectTerminalWriter : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
            public override void Write(char value) => AppHost.Terminal.Write(value.ToString());
            public override void Write(string value) { if (!string.IsNullOrEmpty(value)) AppHost.Terminal.Write(value); }
        }

        // ---- ls / dir -> DirEntry ----

        private int ListObjects(List<string> args, PipeWriteEnd output, TextWriter text, bool paint)
        {
            bool details = false;
            var paths = new List<string>();
            foreach (string a in args)
            {
                if (a == "-l") details = true;
                else paths.Add(a);
            }
            if (paths.Count == 0) paths.Add(_cwd);

            int code = 0;
            using PipeWriter<DirEntry> writer = OpenObjectOutput<DirEntry>(output);
            for (int i = 0; i < paths.Count; i++)
            {
                string path = Resolve(paths[i]);
                if (paths.Count > 1)
                {
                    if (i > 0) text.Write("\n");
                    text.Write(path);
                    text.Write(":\n");
                }
                int one = ListPathObjects(path, details, writer, text, paint);
                if (one != 0) code = one;
            }
            return code;
        }

        private int ListPathObjects(string path, bool details, PipeWriter<DirEntry> writer, TextWriter text, bool paint)
        {
            if (!Directory.Exists(path))
            {
                if (File.Exists(path))
                {
                    EmitFileEntry(new FileInfo(path), Directory.ParentOf(path), details, writer, text, paint);
                    return 0;
                }
                Write("sh: cannot list ");
                Write(path);
                Write("\n");
                return 1;
            }

            string[] dirs = Directory.GetDirectories(path);
            string[] files = Directory.GetFiles(path);
            Array.Sort(dirs, string.CompareOrdinal);
            Array.Sort(files, string.CompareOrdinal);

            foreach (string d in dirs)
            {
                var info = new DirectoryInfo(d);
                writer?.Copy(new DirEntry
                {
                    Name = info.Name,
                    Path = info.FullName,
                    Directory = path,
                    IsDirectory = true,
                    Size = 0,
                    Modified = info.LastWriteTime,
                    Extension = "",
                });
                if (details)
                {
                    text.Write("   <DIR>  ");
                    text.Write(Stamp(info.LastWriteTime));
                    text.Write("  ");
                }
                WriteTextPainted(text, paint, "\u001b[1;34m", info.Name + "/");
                text.Write("\n");
            }

            foreach (string f in files)
                EmitFileEntry(new FileInfo(f), path, details, writer, text, paint);

            return 0;
        }

        private static void EmitFileEntry(FileInfo info, string directory, bool details,
                                          PipeWriter<DirEntry> writer, TextWriter text, bool paint)
        {
            writer?.Copy(new DirEntry
            {
                Name = info.Name,
                Path = info.FullName,
                Directory = directory ?? "",
                IsDirectory = false,
                Size = info.Length,
                Modified = info.LastWriteTime,
                Extension = info.Extension ?? "",
            });
            if (details)
            {
                string size = info.Length.ToString();
                for (int pad = size.Length; pad < 8; pad++) text.Write(" ");
                text.Write(size);
                text.Write("  ");
                text.Write(Stamp(info.LastWriteTime));
                text.Write("  ");
            }
            if (EndsWith(info.Name, ".EXE")) WriteTextPainted(text, paint, "\u001b[32m", info.Name);
            else text.Write(info.Name);
            text.Write("\n");
        }

        // ---- df -> VolumeInfo ----

        private int DiskFreeObjects(PipeWriteEnd output, TextWriter text)
        {
            var drive = new DriveInfo("/");
            try
            {
                long total = drive.TotalSize, free = drive.TotalFreeSpace;
                long used = total - free;
                long percent = total == 0 ? 0 : used * 100 / total;

                using (PipeWriter<VolumeInfo> writer = OpenObjectOutput<VolumeInfo>(output))
                {
                    writer?.Copy(new VolumeInfo
                    {
                        Volume = "/",
                        SizeBytes = total,
                        UsedBytes = used,
                        FreeBytes = free,
                        UsedPercent = percent,
                    });
                }

                text.Write("volume     size      used      free  use%\n");
                text.Write("/    ");
                text.Write(Size(total));
                text.Write(Size(used));
                text.Write(Size(free));
                string pct = percent.ToString() + "%";
                for (int pad = pct.Length; pad < 6; pad++) text.Write(" ");
                text.Write(pct);
                text.Write("\n");
                return 0;
            }
            catch (IOException e)
            {
                Write("sh: df: ");
                Write(e.Message);
                Write("\n");
                return 1;
            }
        }

        // ---- env / export (without args) -> EnvVar ----

        private int EnvObjects(List<string> args, PipeWriteEnd output, TextWriter text)
        {
            int code = ParseEnv(args, out string program, out _, out string[] environment);
            if (code != 0) return code;
            if (program != null)
            {
                Write("sh: env starts a program only as a command of its own\n");
                return 2;
            }
            using PipeWriter<EnvVar> writer = OpenObjectOutput<EnvVar>(output);
            foreach (string entry in environment)
            {
                int eq = entry.IndexOf('=');
                string name = eq >= 0 ? entry.Substring(0, eq) : entry;
                string value = eq >= 0 ? entry.Substring(eq + 1) : "";
                writer?.Copy(new EnvVar { Name = name, Value = value });
                text.Write(entry);
                text.Write("\n");
            }
            return 0;
        }

        // ---- history -> HistoryEntry ----

        private int HistoryObjects(PipeWriteEnd output, TextWriter text)
        {
            using PipeWriter<HistoryEntry> writer = OpenObjectOutput<HistoryEntry>(output);
            if (History == null) return 0;
            for (int i = 0; i < History.Count; i++)
            {
                int num = i + 1;
                string cmd = History[i];
                writer?.Copy(new HistoryEntry { Index = num, Command = cmd });
                string number = num.ToString();
                for (int pad = number.Length; pad < 5; pad++) text.Write(" ");
                text.Write(number);
                text.Write("  ");
                text.Write(cmd);
                text.Write("\n");
            }
            return 0;
        }

        // ---- which -> CommandInfo ----

        private int WhichObjects(List<string> args, PipeWriteEnd output, TextWriter text)
        {
            int code = 0;
            using PipeWriter<CommandInfo> writer = OpenObjectOutput<CommandInfo>(output);
            foreach (string name in args)
            {
                if (IsBuiltinName(name))
                {
                    writer?.Copy(new CommandInfo
                    {
                        Name = name,
                        Kind = "builtin",
                        Path = "",
                        Target = "shell builtin",
                    });
                    text.Write(name);
                    text.Write(": shell builtin\n");
                    continue;
                }
                string[] alias = AliasOf(name);
                if (alias != null)
                {
                    var target = new StringBuilder();
                    for (int i = 1; i < alias.Length; i++)
                    {
                        if (i > 1) target.Append(' ');
                        target.Append(alias[i]);
                    }
                    string targetStr = target.ToString();
                    writer?.Copy(new CommandInfo
                    {
                        Name = name,
                        Kind = "alias",
                        Path = Process.FindProgram(alias[1]) ?? "",
                        Target = targetStr,
                    });
                    text.Write(name);
                    text.Write(": alias for ");
                    text.Write(targetStr);
                    text.Write("\n");
                    continue;
                }
                string path = LooksLikePath(name) ? Resolve(name) : Process.FindProgram(name);
                if (path != null && LooksLikePath(name) && AppHost.FileExistsEx(path) != AppServiceStatus.Ok) path = null;
                if (path == null)
                {
                    Write("sh: which: no ");
                    Write(name);
                    Write(LooksLikePath(name) ? "\n" : " along PATH\n");
                    code = 1;
                    continue;
                }
                writer?.Copy(new CommandInfo
                {
                    Name = name,
                    Kind = "program",
                    Path = path,
                    Target = path,
                });
                text.Write(path);
                text.Write("\n");
            }
            return code;
        }

        // ---- buildinfo -> BuildInfoState ----

        private int BuildInfoObjects(List<string> args, PipeWriteEnd output, TextWriter text)
        {
            if (args.Count > 0)
            {
                if (args[0] != "on" && args[0] != "off")
                {
                    Write("sh: usage: buildinfo [on|off]\n");
                    return 2;
                }
                Process.AnnounceBuild = args[0] == "on";
            }
            using (PipeWriter<BuildInfoState> writer = OpenObjectOutput<BuildInfoState>(output))
                writer?.Copy(new BuildInfoState { Enabled = Process.AnnounceBuild });

            text.Write("buildinfo ");
            text.Write(Process.AnnounceBuild ? "on" : "off");
            text.Write("\n");
            return 0;
        }

        // ---- help -> HelpEntry ----

        private int HelpObjects(PipeWriteEnd output, TextWriter text)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            var entries = new[]
            {
                new HelpEntry { Category = "builtins", Topic = "ls / dir", Summary = "list files & directories (DirEntry objects; -l for details; 3>&1 >&- for text)" },
                new HelpEntry { Category = "builtins", Topic = "df", Summary = "volume capacity & free space (VolumeInfo object)" },
                new HelpEntry { Category = "builtins", Topic = "env / export", Summary = "environment variables (EnvVar objects); env K=V PROG runs with them" },
                new HelpEntry { Category = "builtins", Topic = "history", Summary = "prompt command history (HistoryEntry objects)" },
                new HelpEntry { Category = "builtins", Topic = "which", Summary = "resolve builtin, alias, or program path (CommandInfo objects)" },
                new HelpEntry { Category = "builtins", Topic = "buildinfo", Summary = "toggle program build banners on|off (BuildInfoState object)" },
                new HelpEntry { Category = "builtins", Topic = "help", Summary = "command and shell reference (HelpEntry objects)" },
                new HelpEntry { Category = "builtins", Topic = "echo / pwd / cat", Summary = "plain text output (stays string/bytes for scripts & $(...))" },
                new HelpEntry { Category = "files", Topic = "cd / mkdir / rm / rmdir / mv / cp", Summary = "navigate and modify files and directories" },
                new HelpEntry { Category = "pipes", Topic = "LINES / BYTES / CONVERT / READ / WRITE", Summary = "convert between bytes, lines, JSON, CBOR, and typed externalpipe files" },
                new HelpEntry { Category = "pipes", Topic = "head / tail / grep / wc / sort / uniq / tee", Summary = "stream filters over objects (-k FIELD) or text lines" },
                new HelpEntry { Category = "system", Topic = "ps / fetch / find / kill / sleep / date / xxd", Summary = "processes (ProcessRow), system info (SystemInfo), file search, utilities" },
                new HelpEntry { Category = "operators", Topic = "| && || ; > >> n>&m n>&- <", Summary = "pipelines and redirects (1=data, 2=errors, 3=stdtext; 3>&1 >&- sends text)" },
                new HelpEntry { Category = "language", Topic = "if while until for case $(...) $((...))", Summary = "POSIX control flow, substitutions, globs, test / [" },
                new HelpEntry { Category = "inspector", Topic = "F12 / Ctrl+Tab / inspect [N|off]", Summary = "side panel for inspecting object tables, trees, text, and bytes" },
            };

            using (PipeWriter<HelpEntry> writer = OpenObjectOutput<HelpEntry>(output))
            {
                if (writer != null)
                    foreach (HelpEntry e in entries) writer.Copy(e);
            }

            text.Write("builtins: cd pwd ls cat echo clear history buildinfo expect exit help export unset env which\n");
            text.Write("objects: ls/dir (DirEntry), df (VolumeInfo), env/export (EnvVar), history (HistoryEntry),\n");
            text.Write("         which (CommandInfo), buildinfo (BuildInfoState), help (HelpEntry), ps (ProcessRow), fetch (SystemInfo)\n");
            text.Write("         all send data on 1 (pipes/Inspector) and text on 3 (screen; `CMD 3>&1 >&- | less`)\n");
            text.Write("files: mkdir [-p] DIR, rm [-r] [-f] PATH, rmdir DIR, mv SRC DST (or into DIR),\n");
            text.Write("       cp [-r] SRC DST (or into DIR), ls -l (size, last write), df (the volume's room)\n");
            text.Write("environment: export NAME=value, unset NAME, env lists; env NAME=value PROGRAM args runs it with them;\n");
            text.Write("             $NAME and ${NAME} in words and in \"...\", not in '...'; ~ is HOME\n");
            text.Write("             ENV names a script the prompt runs first\n");
            text.Write("buildinfo on|off — programs print their build line at start (on in an autorun battery)\n");
            text.Write("programs: NAME.EXE by its name, looked for along PATH (" + pathEnv + ")\n");
            text.Write("expect CODE COMMAND — run it, succeed only on that exit code\n");
            text.Write("LINES — bytes into lines (CONVERT --from lines); BYTES [--chunk N] — lines into bytes (CONVERT --to bytes)\n");
            text.Write("over messages of any type, or lines of a file: head tail grep wc sort uniq tee; sort -k FIELD, grep -k FIELD\n");
            text.Write("find, xxd; ps, kill ID, sleep N, date; each takes --help\n");
            text.Write("a path runs too: .EXE as a program, .DLL on the hosted runtime\n");
            text.Write("operators: && || ; a | b | c ; n> file, n>> file, n>&m, n>&- on any program or object builtin, in order:\n");
            text.Write("           1 the output (left out: > file), 2 errors, 3 stdtext (reports, panels);\n");
            text.Write("           fetch 3>&1 1>&- | less — the panel down the pipe, the data nowhere;\n");
            text.Write("           hints leave out what is not for the screen; env PIPEHINTS=off shows all\n");
            text.Write("language: if/elif/else, while, until, for, case, break, continue, { }, ( ), ! ; x=1, X=1 prog, $?, $#, $1,\n");
            text.Write("          ${x:-word}, $(...), $((...)), globs (* ? [a-z]), test and [, < file\n");
            text.Write("not here: functions, here-documents, [[ ]], arrays, background jobs (&); read is READ.EXE, not a builtin\n");
            text.Write("keys: Up/Down history, Tab completes, Home/End, Ctrl+A/E/U/K/W, Ctrl+L clears,\n");
            text.Write("      Ctrl+C drops the line, Ctrl+D on an empty line leaves\n");
            text.Write("inspector (the panel at the right): what the last commands showed — objects open it, text and bytes\n");
            text.Write("      wait in it; F12 shows and hides it, Ctrl+Tab gives it the keys, Esc gives them back;\n");
            text.Write("      in it: Up/Down, PgUp/PgDn, Home/End move, Right/Enter open, Left closes, t table or tree,\n");
            text.Write("      p/n the command before or after, q hides it; inspect [N|off] — show it (command N, the mark\n");
            text.Write("      after a summary line such as '▸ 1000 × T  #3'), or hide it;\n");
            text.Write("      settings (system.env, or export at once): INSPECTOR=auto|on|off, INSPECTOR_WIDTH=40 (percent),\n");
            text.Write("      INSPECTOR_KEEP=16, INSPECTOR_DEPTH=auto|N, INSPECTOR_SUMMARY=on|off\n");
            text.Write("paths: /bin/NAME.EXE; a backslash escapes the next character, as in bash\n");
            return 0;
        }
    }
}
