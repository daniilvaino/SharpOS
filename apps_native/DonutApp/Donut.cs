// DONUT: a spinning 3D ASCII torus after Andy Sloane's (a1k0n) donut.c, written
// from the maths he explains in "Donut math: how donut.c works"
// (https://www.a1k0n.net/2011/07/20/donut-math.html; donut.c itself:
// https://www.a1k0n.net/2006/09/15/obfuscated-c-donut.html), not translated
// from its code. Its own renderer: dirty-cell diff rendering, pre-cached ANSI
// SGR escapes, wall-clock delta-time rotation, stdout redirection
// (`donut > file`), and a built-in file I/O counter-test (`donut --bench`).
// CC0, like the rest of SharpOS.
//
// Keys: Space pause, c color/mono, arrows spin, +/- speed, 1/2/3 file mirror, r reset, q quit.

using System;
using System.IO;
using System.Runtime;
using System.Text;
using SharpOS.AppSdk;

namespace DonutApp
{
    internal static unsafe class AppEntry
    {
        [RuntimeExport("SharpAppEntry")]
        private static int SharpAppEntry(ulong startupPointer)
        {
            AppRuntime.Initialize((AppStartupBlock*)startupPointer);
            return AppRuntime.Finish(Run(AppHost.Arguments));
        }

        private static int Main() => Run(AppHost.Arguments);

        private const string Shades = ".,-~:;=!*#$@";

        // 12 luminance steps mapped into 6 short 256-color bands (fewer SGR switches = much higher FPS).
        private static readonly byte[] BandOfLum = new byte[]
        {
            0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5,
        };

        private static readonly string[] BandEsc = new[]
        {
            "\u001b[38;5;53m",   // deep plum shadow
            "\u001b[38;5;125m",  // warm magenta-berry
            "\u001b[38;5;166m",  // toasted orange
            "\u001b[38;5;208m",  // bright amber
            "\u001b[38;5;220m",  // golden glaze
            "\u001b[38;5;230m",  // bright highlight
        };

        private const int NTheta = 60;
        private const int NPhi = 140;

        private static int Run(string[] args)
        {
            bool color = true;
            bool bench = false;
            int maxFrames = -1;
            int delayMs = 0;
            string benchPath = "/donut_bench.log";

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h" || a == "-?")
                {
                    Console.WriteLine("usage: donut [--mono] [--frames N] [--delay MS] [--bench] [--file PATH]");
                    Console.WriteLine("  redirect: donut --frames 200 > /donut.log   (raw ANSI bytes to stdout)");
                    Console.WriteLine("  keys: Space pause, c color, arrows spin, +/- speed, 1:Off 2:FileBuf 3:File1B, q quit");
                    return 0;
                }
                if (a == "--mono") { color = false; continue; }
                if (a == "--bench") { bench = true; continue; }
                if (a == "--file" && i + 1 < args.Length) { benchPath = args[++i]; continue; }
                if (a == "--frames" && i + 1 < args.Length && int.TryParse(args[++i], out int f) && f >= 0) { maxFrames = f; continue; }
                if (a == "--delay" && i + 1 < args.Length && int.TryParse(args[++i], out int d) && d >= 0) { delayMs = d; continue; }
                Console.Error.WriteLine("donut: unknown argument: " + a);
                return 2;
            }

            if (bench)
                return RunBenchmark(color, benchPath, maxFrames > 0 ? maxFrames : 200);

            if (Console.IsOutputRedirected)
                return RunRedirected(color, maxFrames >= 0 ? maxFrames : 200);

            return RunInteractive(color, maxFrames, delayMs);
        }

        private static void InitTrig(out float[] cosT, out float[] sinT, out float[] cosP, out float[] sinP)
        {
            cosT = new float[NTheta]; sinT = new float[NTheta];
            cosP = new float[NPhi]; sinP = new float[NPhi];
            for (int j = 0; j < NTheta; j++)
            {
                double t = j * (2.0 * Math.PI / NTheta);
                cosT[j] = (float)Math.Cos(t);
                sinT[j] = (float)Math.Sin(t);
            }
            for (int i = 0; i < NPhi; i++)
            {
                double p = i * (2.0 * Math.PI / NPhi);
                cosP[i] = (float)Math.Cos(p);
                sinP[i] = (float)Math.Sin(p);
            }
        }

        private static void BuildFrame(
            int w, int h, int size, byte[] lum, byte[] prevLum, float[] zbuf,
            float[] cosT, float[] sinT, float[] cosP, float[] sinP,
            float A, float B, float k2, float k1x, float k1y, float halfW, float halfH,
            bool color, ref bool forceFull, ref int prevMinY, ref int prevMaxY, StringBuilder sb)
        {
            Array.Clear(lum, 0, size);
            Array.Clear(zbuf, 0, size);

            float cosA = (float)Math.Cos(A), sinA = (float)Math.Sin(A);
            float cosB = (float)Math.Cos(B), sinB = (float)Math.Sin(B);
            int minY = h, maxY = -1;

            for (int j = 0; j < NTheta; j++)
            {
                float ct = cosT[j], st = sinT[j];
                float circleX = ct + 2.0f;
                float stSinA = st * sinA;
                float stCosA = st * cosA;
                for (int i = 0; i < NPhi; i++)
                {
                    float cp = cosP[i], sp = sinP[i];
                    float spCircle = sp * circleX;
                    float ooz = 1.0f / (spCircle * sinA + stCosA + k2);
                    float t = spCircle * cosA - stSinA;

                    int x = (int)(halfW + k1x * ooz * (cp * circleX * cosB - t * sinB));
                    int y = (int)(halfH + k1y * ooz * (cp * circleX * sinB + t * cosB));
                    if ((uint)x >= (uint)w || (uint)y >= (uint)h) continue;

                    int idx = y * w + x;
                    if (ooz > zbuf[idx])
                    {
                        zbuf[idx] = ooz;
                        float spCt = sp * ct;
                        float L = (stSinA - spCt * cosA) * cosB - spCt * sinA - stCosA - cp * ct * sinB;
                        int li = (int)(L * 8.0f);
                        if (li < 0) li = 0;
                        else if (li >= 12) li = 11;
                        lum[idx] = (byte)(li + 1);
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            int scanMinY = forceFull ? 0 : Math.Min(minY, prevMinY);
            int scanMaxY = forceFull ? h - 1 : Math.Max(maxY, prevMaxY);
            if (scanMinY < 0) scanMinY = 0;
            if (scanMaxY >= h) scanMaxY = h - 1;

            sb.Clear();
            int lastBand = -1, curX = -1, curY = -1;
            for (int y = scanMinY; y <= scanMaxY; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    byte l = lum[idx];
                    if (!forceFull && l == prevLum[idx]) continue;
                    prevLum[idx] = l;

                    if (y != curY || x != curX)
                    {
                        sb.Append("\u001b[").Append(y + 1).Append(';').Append(x + 1).Append('H');
                        curY = y; curX = x;
                    }
                    if (l == 0) sb.Append(' ');
                    else
                    {
                        if (color)
                        {
                            int band = BandOfLum[l - 1];
                            if (band != lastBand) { sb.Append(BandEsc[band]); lastBand = band; }
                        }
                        sb.Append(Shades[l - 1]);
                    }
                    curX++;
                }
            }
            prevMinY = minY; prevMaxY = maxY; forceFull = false;
        }

        // Redirected stdout (`donut --frames 200 > /donut.log`): emit raw ANSI bytes via Pipe.WriteBytes
        // so WRITE keeps all escape codes intact (text streams strip escapes on InputIsConsoleText).
        private static int RunRedirected(bool color, int maxFrames)
        {
            int w = 158, h = 47, size = w * h;
            byte[] lum = new byte[size], prevLum = new byte[size];
            float[] zbuf = new float[size];
            InitTrig(out float[] cosT, out float[] sinT, out float[] cosP, out float[] sinP);

            float k2 = 5.0f, k1y = h * k2 * 0.125f, k1x = k1y * 2.0f;
            if (k1x * 3.0f / k2 > w * 0.45f) { k1x = w * 0.45f * k2 / 3.0f; k1y = k1x * 0.5f; }
            float halfW = w * 0.5f, halfH = h * 0.5f;

            var sb = new StringBuilder(size * 2);
            byte[] utf8 = new byte[size * 8];
            bool forceFull = true;
            int prevMinY = 0, prevMaxY = h - 1;
            float A = 0.0f, B = 0.0f;

            long t0 = DateTime.UtcNow.Ticks;
            long totalBytes = 0;

            using Stream stdout = Console.OpenStandardOutput();
            byte[] header = Encoding.UTF8.GetBytes("\u001b[?25l\u001b[0m\u001b[2J\u001b[H");
            stdout.Write(header, 0, header.Length);
            totalBytes += header.Length;

            for (int f = 0; f < maxFrames; f++)
            {
                BuildFrame(w, h, size, lum, prevLum, zbuf, cosT, sinT, cosP, sinP,
                    A, B, k2, k1x, k1y, halfW, halfH, color, ref forceFull, ref prevMinY, ref prevMaxY, sb);
                int n = Encoding.UTF8.GetBytes(sb.ToString(), 0, sb.Length, utf8, 0);
                if (n > 0)
                {
                    stdout.Write(utf8, 0, n);
                    totalBytes += n;
                }
                A += 0.04f; B += 0.02f;
            }

            byte[] trailer = Encoding.UTF8.GetBytes("\u001b[0m\u001b[?25h\u001b[" + (h + 1).ToString() + ";1H\n");
            stdout.Write(trailer, 0, trailer.Length);
            stdout.Flush();
            totalBytes += trailer.Length;

            long elapsedTicks = DateTime.UtcNow.Ticks - t0;
            double sec = elapsedTicks / (double)TimeSpan.TicksPerSecond;
            if (sec <= 0.0001) sec = 0.0001;
            double fps = maxFrames / sec;
            Console.Error.WriteLine("donut redirect: " + maxFrames.ToString() + " frames, "
                + (totalBytes / 1024).ToString() + " KB in " + ((long)(sec * 1000)).ToString()
                + " ms (" + ((long)fps).ToString() + " fps)");
            return 0;
        }

        // SharpOS-side counter-test matching DonutWin --bench:
        // 1:NO-FILE  2:FILE-BUF (AppFile frame write, 64KB FAT32 staging)
        // 3:FILE-1B  (AppFile 1-byte write per kernel call)
        // 4:FILE-SYNC (Open/Write/Close per frame -> FAT32 FlushRun + dir update)
        // 5:TERM-UI  (real OutputChannel.Ui altscreen write per fixed-step frame)
        private static int RunBenchmark(bool color, string path, int maxFrames)
        {
            const int w = 158, h = 47, size = w * h;
            byte[] lum = new byte[size], prevLum = new byte[size];
            float[] zbuf = new float[size];
            InitTrig(out float[] cosT, out float[] sinT, out float[] cosP, out float[] sinP);

            float k2 = 5.0f, k1y = h * k2 * 0.125f, k1x = k1y * 2.0f;
            if (k1x * 3.0f / k2 > w * 0.45f) { k1x = w * 0.45f * k2 / 3.0f; k1y = k1x * 0.5f; }
            float halfW = w * 0.5f, halfH = h * 0.5f;

            var sb = new StringBuilder(size * 2);
            byte[] utf8 = new byte[size * 8];
            byte[] one = new byte[1];

            Console.WriteLine("SharpOS Donut file counter-test (158x47, fixed step, path=" + path + "):");
            Console.WriteLine("Mode              | Frames |     FPS |  KB/s | Total KB |  ms/fr");
            Console.WriteLine("------------------+--------+---------+-------+----------+-------");

            for (int mode = 1; mode <= 6; mode++)
            {
                Array.Clear(prevLum, 0, size);
                bool forceFull = true;
                int prevMinY = 0, prevMaxY = h - 1;
                float A = 0.0f, B = 0.0f;
                int targetFrames = mode == 4 ? Math.Min(maxFrames, 60) : maxFrames;
                long maxTicks = 2L * TimeSpan.TicksPerSecond;

                string label = mode == 1 ? "1:NO-FILE        "
                             : mode == 2 ? "2:FILE-BUF (64K) "
                             : mode == 3 ? "3:FILE-1BYTE     "
                             : mode == 4 ? "4:FILE-CLOSE/FR  "
                             : mode == 5 ? "5:TERM-UI (alt)  "
                             :             "6:TERM-COM3 (app)";

                AppFile file = null;
                long totalBytes = 0;
                int done = 0;

                if (mode == 2 || mode == 3)
                    file = AppFile.Open(path, AppFile.ModeWrite);
                else if (mode == 4)
                    using (var init = AppFile.Open(path, AppFile.ModeWrite)) { }
                else if (mode == 5)
                {
                    AppHost.Terminal.Write("\u001b[?1049h\u001b[?25l\u001b[0m\u001b[2J\u001b[H");
                }
                else if (mode == 6)
                {
                    AppHost.Terminal.Write("\u001b[?25l\u001b[0m\u001b[2J\u001b[H");
                }

                long t0 = DateTime.UtcNow.Ticks;
                try
                {
                    while (done < targetFrames && (DateTime.UtcNow.Ticks - t0) < maxTicks)
                    {
                        BuildFrame(w, h, size, lum, prevLum, zbuf, cosT, sinT, cosP, sinP,
                            A, B, k2, k1x, k1y, halfW, halfH, color, ref forceFull, ref prevMinY, ref prevMaxY, sb);
                        string s = sb.ToString();
                        int n = Encoding.UTF8.GetBytes(s, 0, s.Length, utf8, 0);
                        totalBytes += n;

                        if (mode == 2 && n > 0)
                        {
                            file.Write(new ReadOnlySpan<byte>(utf8, 0, n));
                        }
                        else if (mode == 3 && n > 0)
                        {
                            for (int k = 0; k < n; k++)
                            {
                                one[0] = utf8[k];
                                file.Write(new ReadOnlySpan<byte>(one, 0, 1));
                            }
                        }
                        else if (mode == 4 && n > 0)
                        {
                            using var f = AppFile.Open(path, AppFile.ModeAppend);
                            f.Write(new ReadOnlySpan<byte>(utf8, 0, n));
                        }
                        else if ((mode == 5 || mode == 6) && s.Length > 0)
                        {
                            AppHost.Terminal.Write(s);
                        }

                        done++;
                        A += 0.04f; B += 0.02f;
                    }
                }
                finally
                {
                    if (file != null) file.Dispose();
                    if (mode == 5) AppHost.Terminal.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
                    if (mode == 6) AppHost.Terminal.Write("\u001b[0m\u001b[?25h\u001b[2J\u001b[H");
                }

                long dt = DateTime.UtcNow.Ticks - t0;
                double sec = dt / (double)TimeSpan.TicksPerSecond;
                if (sec <= 0.0001) sec = 0.0001;
                double fps = done / sec;
                double kbps = (totalBytes / 1024.0) / sec;
                double msPerFr = (sec * 1000.0) / (done > 0 ? done : 1);

                if (mode >= 2 && mode <= 4)
                {
                    try { File.Delete(path); } catch { }
                }

                Console.WriteLine(
                    label + " | " + PadL(done.ToString(), 6)
                    + " | " + PadL(Fmt1(fps), 7)
                    + " | " + PadL(((long)kbps).ToString(), 5)
                    + " | " + PadL((totalBytes / 1024).ToString(), 8)
                    + " | " + PadL(Fmt2(msPerFr), 6));
            }
            return 0;
        }

        private static string PadL(string s, int width)
        {
            if (s.Length >= width) return s;
            return new string(' ', width - s.Length) + s;
        }

        private static string Fmt1(double v)
        {
            long t = (long)(v * 10.0 + 0.5);
            return (t / 10).ToString() + "." + (t % 10).ToString();
        }

        private static string Fmt2(double v)
        {
            long t = (long)(v * 100.0 + 0.5);
            long frac = t % 100;
            return (t / 100).ToString() + "." + (frac < 10 ? "0" : "") + frac.ToString();
        }

        private static int RunInteractive(bool color, int maxFrames, int delayMs)
        {
            int cols = Console.WindowWidth;
            int rows = Console.WindowHeight;
            if (cols < 20) cols = 80;
            if (rows < 10) rows = 25;

            int w = cols - 1;
            int h = rows - 1;
            int size = w * h;

            byte[] lum = new byte[size], prevLum = new byte[size];
            float[] zbuf = new float[size];
            InitTrig(out float[] cosT, out float[] sinT, out float[] cosP, out float[] sinP);

            float A = 0.0f, B = 0.0f;
            float speedA = 2.1f, speedB = 1.05f;
            bool paused = false;
            bool forceFull = true;
            long frame = 0;
            int fps = 0, fpsFrames = 0;
            long lastTicks = DateTime.UtcNow.Ticks;
            long fpsTicks = lastTicks;

            float k2 = 5.0f;
            float k1y = h * k2 * 0.125f;
            float k1x = k1y * 2.0f;
            if (k1x * 3.0f / k2 > w * 0.45f)
            {
                k1x = w * 0.45f * k2 / 3.0f;
                k1y = k1x * 0.5f;
            }
            float halfW = w * 0.5f;
            float halfH = h * 0.5f;

            int prevMinY = 0, prevMaxY = h - 1;
            var sb = new StringBuilder(size * 2);
            var statusSb = new StringBuilder(160);
            byte[] utf8 = new byte[size * 8];
            byte[] one = new byte[1];

            int fileMode = 1; // 1:Off, 2:Buf, 3:1Byte
            AppFile mirrorFile = null;
            long mirrorBytes = 0;
            const string MirrorPath = "/donut_mirror.log";
            const long MirrorCapBytes = 4L * 1024 * 1024;

            bool prevCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            AppHost.Terminal.Write("\u001b[?1049h\u001b[?25l\u001b[0m\u001b[2J\u001b[H");

            try
            {
                while (true)
                {
                    BuildFrame(w, h, size, lum, prevLum, zbuf, cosT, sinT, cosP, sinP,
                        A, B, k2, k1x, k1y, halfW, halfH, color, ref forceFull, ref prevMinY, ref prevMaxY, sb);

                    if ((frame & 3) == 0 || fileMode == 3)
                    {
                        sb.Append("\u001b[").Append(h + 1).Append(";1H\u001b[0;30;47m");
                        statusSb.Clear();
                        string mName = fileMode == 1 ? "Off" : fileMode == 2 ? "FileBuf" : "File1B";
                        statusSb.Append(" DONUT.C (SharpOS)  ").Append(fps.ToString()).Append(" fps  [")
                                .Append(mName).Append(" ").Append((mirrorBytes / 1024).ToString()).Append("KB]  ")
                                .Append(color ? "Color" : "Mono")
                                .Append(paused ? " PAUSED" : "")
                                .Append(" | 1:Off 2:Buf 3:1B  c color  Space pause  q quit");
                        string status = statusSb.ToString();
                        if (status.Length > w) status = status.Substring(0, w);
                        sb.Append(status);
                        for (int i = status.Length; i < w; i++) sb.Append(' ');
                        sb.Append("\u001b[0m");
                    }

                    if (sb.Length > 0)
                    {
                        fpsFrames++;
                        string outStr = sb.ToString();
                        AppHost.Terminal.Write(outStr);
                        if (mirrorFile != null)
                        {
                            int n = Encoding.UTF8.GetBytes(outStr, 0, outStr.Length, utf8, 0);
                            if (mirrorBytes + n > MirrorCapBytes)
                            {
                                mirrorFile.Dispose();
                                mirrorFile = AppFile.Open(MirrorPath, AppFile.ModeWrite);
                                mirrorBytes = 0;
                            }
                            if (fileMode == 2)
                            {
                                mirrorFile.Write(new ReadOnlySpan<byte>(utf8, 0, n));
                            }
                            else if (fileMode == 3)
                            {
                                for (int k = 0; k < n; k++)
                                {
                                    one[0] = utf8[k];
                                    mirrorFile.Write(new ReadOnlySpan<byte>(one, 0, 1));
                                }
                            }
                            mirrorBytes += n;
                        }
                    }

                    frame++;
                    long now = DateTime.UtcNow.Ticks;
                    float dt = (float)((now - lastTicks) / (double)TimeSpan.TicksPerSecond);
                    lastTicks = now;
                    if (dt <= 0.0f || dt > 0.25f) dt = 0.033f;
                    if (now - fpsTicks >= TimeSpan.TicksPerSecond)
                    {
                        fps = (int)(fpsFrames * TimeSpan.TicksPerSecond / (now - fpsTicks));
                        fpsFrames = 0;
                        fpsTicks = now;
                    }

                    if (maxFrames >= 0 && frame >= maxFrames) break;

                    while (Console.KeyAvailable)
                    {
                        ConsoleKeyInfo k = Console.ReadKey(true);
                        if (k.Key == ConsoleKey.Escape || k.KeyChar == 'q' || k.KeyChar == 'Q' || k.KeyChar == '\x03')
                            goto Done;
                        if (k.KeyChar == ' ') { paused = !paused; frame &= ~3L; }
                        else if (k.KeyChar == 'c' || k.KeyChar == 'C')
                        {
                            color = !color;
                            forceFull = true;
                            AppHost.Terminal.Write("\u001b[0m\u001b[2J\u001b[H");
                            Array.Clear(prevLum, 0, size);
                        }
                        else if (k.KeyChar == '1' || k.KeyChar == '2' || k.KeyChar == '3')
                        {
                            if (mirrorFile != null) { mirrorFile.Dispose(); mirrorFile = null; }
                            fileMode = k.KeyChar - '0';
                            mirrorBytes = 0;
                            if (fileMode == 2 || fileMode == 3)
                                mirrorFile = AppFile.Open(MirrorPath, AppFile.ModeWrite);
                            fpsFrames = 0; fpsTicks = DateTime.UtcNow.Ticks;
                        }
                        else if (k.KeyChar == 'r' || k.KeyChar == 'R') { A = 0; B = 0; speedA = 2.1f; speedB = 1.05f; delayMs = 0; }
                        else if (k.KeyChar == '+' || k.KeyChar == '=') { speedA *= 1.25f; speedB *= 1.25f; }
                        else if (k.KeyChar == '-' || k.KeyChar == '_') { speedA *= 0.8f; speedB *= 0.8f; }
                        else if (k.Key == ConsoleKey.UpArrow) speedA += 0.5f;
                        else if (k.Key == ConsoleKey.DownArrow) speedA -= 0.5f;
                        else if (k.Key == ConsoleKey.RightArrow) speedB += 0.5f;
                        else if (k.Key == ConsoleKey.LeftArrow) speedB -= 0.5f;
                    }

                    if (!paused)
                    {
                        A += speedA * dt;
                        B += speedB * dt;
                    }
                    if (delayMs > 0) AppThreads.Sleep((uint)delayMs);
                }
            Done:;
            }
            finally
            {
                if (mirrorFile != null) mirrorFile.Dispose();
                try { File.Delete(MirrorPath); } catch { }
                AppHost.Terminal.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
                Console.TreatControlCAsInput = prevCtrlC;
            }
            return 0;
        }
    }
}
