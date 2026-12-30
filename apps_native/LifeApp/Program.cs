// LIFE: Conway's Game of Life in the terminal (half-block 2x vertical
// resolution with age-based TrueColor gradient, or classic ASCII).
//
// Keys: 1-5 presets (Gosper Glider Gun, R-Pentomino, Acorn, Pulsar, Random),
//       Space pause/resume, s step, r random, c clear, a color/ascii,
//       +/- speed, q / Esc / Ctrl+C quit.

using System;
using System.Runtime;
using System.Text;
using SharpOS.AppSdk;
using SharpOS.Std.Pipes;

namespace LifeApp
{
    [Message]
    public sealed class LifeStats
    {
        public string Preset;
        public int Width;
        public int Height;
        public long Generation;
        public int Alive;
        public int PeakAlive;
    }

    internal static unsafe class AppEntry
    {
        [RuntimeExport("SharpAppEntry")]
        private static int SharpAppEntry(ulong startupPointer)
        {
            AppRuntime.Initialize((AppStartupBlock*)startupPointer);
            return AppRuntime.Finish(Run(AppHost.Arguments));
        }

        private static int Main() => Run(AppHost.Arguments);

        private static ulong s_rng = 0x9E3779B97F4A7C15UL;

        private static uint NextRand()
        {
            ulong x = s_rng;
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            s_rng = x;
            return (uint)(x >> 32);
        }

        private static int Run(string[] args)
        {
            int preset = 1;
            int maxSteps = -1;
            bool ascii = false;
            int delayMs = 45;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h" || a == "-?")
                {
                    Console.WriteLine("usage: life [--preset 1..5] [--steps N] [--delay MS] [--ascii]");
                    Console.WriteLine("  presets: 1 Gosper Gun, 2 R-Pentomino, 3 Acorn, 4 Pulsar, 5 Random");
                    Console.WriteLine("  keys: 1-5 preset, Space pause, s step, r random, c clear, a mode, +/- speed, q quit");
                    return 0;
                }
                if (a == "--ascii") { ascii = true; continue; }
                if (a == "--preset" && i + 1 < args.Length && int.TryParse(args[++i], out int p) && p >= 1 && p <= 5) { preset = p; continue; }
                if (a == "--steps" && i + 1 < args.Length && int.TryParse(args[++i], out int st) && st >= 0) { maxSteps = st; continue; }
                if (a == "--delay" && i + 1 < args.Length && int.TryParse(args[++i], out int d) && d >= 0) { delayMs = d; continue; }
                Console.Error.WriteLine("life: unknown argument: " + a);
                return 2;
            }

            long seed = DateTime.UtcNow.Ticks;
            if (seed != 0) s_rng ^= (ulong)seed;

            int cols = Console.WindowWidth;
            int rows = Console.WindowHeight;
            if (cols < 20) cols = 80;
            if (rows < 10) rows = 25;

            int viewW = cols - 1;
            int viewH = rows - 1;
            int gridW = viewW;
            int gridH = ascii ? viewH : viewH * 2;

            byte[] cur = new byte[gridW * gridH];
            byte[] next = new byte[gridW * gridH];

            string presetName = LoadPreset(cur, gridW, gridH, preset);
            long gen = 0;
            int alive = CountAlive(cur);
            int peak = alive;
            bool paused = false;
            var sb = new StringBuilder(viewW * viewH * 6);

            bool headless = !Pipe.OutputIsTerminal && maxSteps >= 0;
            bool prevCtrlC = Console.TreatControlCAsInput;
            if (!headless)
            {
                Console.TreatControlCAsInput = true;
                AppHost.Terminal.Write("\u001b[?1049h\u001b[?25l\u001b[2J\u001b[H");
            }

            try
            {
                while (true)
                {
                    if (!headless)
                    {
                        DrawFrame(sb, cur, gridW, gridH, viewW, viewH, ascii, presetName, gen, alive, delayMs, paused);
                        AppHost.Terminal.Write(sb.ToString());
                    }

                    if (maxSteps >= 0 && gen >= maxSteps) break;

                    bool singleStep = false;
                    if (!headless)
                    {
                        int waited = 0;
                        int slice = paused ? 30 : Math.Min(delayMs, 20);
                        do
                        {
                            while (Console.KeyAvailable)
                            {
                                ConsoleKeyInfo k = Console.ReadKey(true);
                                if (k.Key == ConsoleKey.Escape || k.KeyChar == 'q' || k.KeyChar == 'Q' || k.KeyChar == '\x03')
                                    goto Done;
                                if (k.KeyChar == ' ') paused = !paused;
                                else if (k.KeyChar == 's' || k.KeyChar == 'S') { paused = true; singleStep = true; }
                                else if (k.KeyChar == 'c' || k.KeyChar == 'C') { Array.Clear(cur, 0, cur.Length); gen = 0; alive = 0; presetName = "Empty"; }
                                else if (k.KeyChar == 'r' || k.KeyChar == 'R') { presetName = LoadPreset(cur, gridW, gridH, 5); gen = 0; alive = CountAlive(cur); peak = alive; }
                                else if (k.KeyChar == 'a' || k.KeyChar == 'A')
                                {
                                    ascii = !ascii;
                                    gridH = ascii ? viewH : viewH * 2;
                                    cur = new byte[gridW * gridH];
                                    next = new byte[gridW * gridH];
                                    presetName = LoadPreset(cur, gridW, gridH, preset);
                                    gen = 0;
                                    alive = CountAlive(cur);
                                    peak = alive;
                                }
                                else if (k.KeyChar == '+' || k.KeyChar == '=') delayMs = Math.Max(0, delayMs - 10);
                                else if (k.KeyChar == '-' || k.KeyChar == '_') delayMs = Math.Min(300, delayMs + 10);
                                else if (k.KeyChar >= '1' && k.KeyChar <= '5')
                                {
                                    preset = k.KeyChar - '0';
                                    presetName = LoadPreset(cur, gridW, gridH, preset);
                                    gen = 0;
                                    alive = CountAlive(cur);
                                    peak = alive;
                                }
                            }
                            if (singleStep) break;
                            if (slice > 0) AppThreads.Sleep((uint)slice);
                            waited += slice;
                        }
                        while (paused || waited < delayMs);
                    }

                    if (!paused || singleStep || headless)
                    {
                        alive = Step(cur, next, gridW, gridH);
                        byte[] tmp = cur; cur = next; next = tmp;
                        gen++;
                        if (alive > peak) peak = alive;
                    }
                }
            Done:;
            }
            finally
            {
                if (!headless)
                {
                    AppHost.Terminal.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
                    Console.TreatControlCAsInput = prevCtrlC;
                }
            }

            if (!Pipe.OutputIsTerminal)
            {
                using PipeWriter<LifeStats> writer = Pipe.Write<LifeStats>();
                writer.Copy(new LifeStats
                {
                    Preset = presetName,
                    Width = gridW,
                    Height = gridH,
                    Generation = gen,
                    Alive = alive,
                    PeakAlive = peak,
                });
            }
            return 0;
        }

        private static int CountAlive(byte[] g)
        {
            int n = 0;
            for (int i = 0; i < g.Length; i++) if (g[i] > 0) n++;
            return n;
        }

        private static int Step(byte[] cur, byte[] next, int w, int h)
        {
            int alive = 0;
            for (int y = 0; y < h; y++)
            {
                int ym = (y == 0 ? h - 1 : y - 1) * w;
                int y0 = y * w;
                int yp = (y == h - 1 ? 0 : y + 1) * w;
                for (int x = 0; x < w; x++)
                {
                    int xm = x == 0 ? w - 1 : x - 1;
                    int xp = x == w - 1 ? 0 : x + 1;
                    int n = (cur[ym + xm] > 0 ? 1 : 0) + (cur[ym + x] > 0 ? 1 : 0) + (cur[ym + xp] > 0 ? 1 : 0)
                          + (cur[y0 + xm] > 0 ? 1 : 0) + (cur[y0 + xp] > 0 ? 1 : 0)
                          + (cur[yp + xm] > 0 ? 1 : 0) + (cur[yp + x] > 0 ? 1 : 0) + (cur[yp + xp] > 0 ? 1 : 0);
                    byte c = cur[y0 + x];
                    if (c > 0)
                    {
                        if (n == 2 || n == 3)
                        {
                            next[y0 + x] = c < 255 ? (byte)(c + 1) : (byte)255;
                            alive++;
                        }
                        else next[y0 + x] = 0;
                    }
                    else
                    {
                        if (n == 3)
                        {
                            next[y0 + x] = 1;
                            alive++;
                        }
                        else next[y0 + x] = 0;
                    }
                }
            }
            return alive;
        }

        // Age -> packed RGB24: newborn bright lime/cyan -> electric blue -> deep violet/magenta -> warm gold.
        private static int AgeColor(byte age)
        {
            if (age == 0) return 0x0A0E14;
            if (age == 1) return 0x7CFF6B;
            if (age <= 3) return 0x2CEAA3;
            if (age <= 8) return 0x00C2FF;
            if (age <= 20) return 0x4D7CFF;
            if (age <= 45) return 0xA855F7;
            if (age <= 90) return 0xF43F5E;
            return 0xFACC15;
        }

        private static void AppendRgb(StringBuilder sb, bool bg, int rgb)
        {
            sb.Append(bg ? "\u001b[48;2;" : "\u001b[38;2;");
            sb.Append((rgb >> 16) & 255).Append(';');
            sb.Append((rgb >> 8) & 255).Append(';');
            sb.Append(rgb & 255).Append('m');
        }

        private static void DrawFrame(StringBuilder sb, byte[] cur, int gridW, int gridH, int viewW, int viewH,
                                      bool ascii, string presetName, long gen, int alive, int delayMs, bool paused)
        {
            sb.Clear();
            sb.Append("\u001b[H");
            int lastFg = -1, lastBg = -1;

            if (ascii)
            {
                AppendRgb(sb, true, 0x0A0E14);
                lastBg = 0x0A0E14;
                for (int y = 0; y < viewH; y++)
                {
                    int row = y * gridW;
                    for (int x = 0; x < viewW; x++)
                    {
                        byte a = cur[row + x];
                        if (a == 0)
                        {
                            sb.Append(' ');
                        }
                        else
                        {
                            int fg = AgeColor(a);
                            if (fg != lastFg) { AppendRgb(sb, false, fg); lastFg = fg; }
                            sb.Append(a == 1 ? '+' : a < 10 ? 'O' : '#');
                        }
                    }
                    sb.Append("\r\n");
                }
            }
            else
            {
                for (int y = 0; y < viewH; y++)
                {
                    int rTop = (y * 2) * gridW;
                    int rBot = (y * 2 + 1) * gridW;
                    for (int x = 0; x < viewW; x++)
                    {
                        int fg = AgeColor(cur[rTop + x]);
                        int bg = AgeColor(cur[rBot + x]);
                        if (fg == bg)
                        {
                            if (bg != lastBg) { AppendRgb(sb, true, bg); lastBg = bg; }
                            sb.Append(' ');
                        }
                        else
                        {
                            if (fg != lastFg) { AppendRgb(sb, false, fg); lastFg = fg; }
                            if (bg != lastBg) { AppendRgb(sb, true, bg); lastBg = bg; }
                            sb.Append('▀');
                        }
                    }
                    sb.Append("\r\n");
                }
            }

            // Status bar on bottom row.
            sb.Append("\u001b[0;30;47m");
            var st = new StringBuilder();
            st.Append(" LIFE [").Append(presetName).Append("]  gen ").Append(gen.ToString())
              .Append("  alive ").Append(alive.ToString())
              .Append("  ").Append(gridW.ToString()).Append('x').Append(gridH.ToString())
              .Append("  ").Append(delayMs.ToString()).Append("ms");
            if (paused) st.Append("  PAUSED");
            st.Append("  | 1-5 preset  Space pause  s step  r rand  c clear  a mode  +/- speed  q quit");
            string status = st.ToString();
            if (status.Length > viewW) status = status.Substring(0, viewW);
            sb.Append(status);
            for (int i = status.Length; i < viewW; i++) sb.Append(' ');
            sb.Append("\u001b[0m");
        }

        private static void Put(byte[] g, int w, int h, int x, int y)
        {
            x = ((x % w) + w) % w;
            y = ((y % h) + h) % h;
            g[y * w + x] = 1;
        }

        private static void PutPattern(byte[] g, int w, int h, int ox, int oy, string[] lines)
        {
            for (int y = 0; y < lines.Length; y++)
            {
                string row = lines[y];
                for (int x = 0; x < row.Length; x++)
                    if (row[x] == '#' || row[x] == 'O') Put(g, w, h, ox + x, oy + y);
            }
        }

        private static string LoadPreset(byte[] g, int w, int h, int preset)
        {
            Array.Clear(g, 0, g.Length);
            int cx = w / 2, cy = h / 2;
            switch (preset)
            {
                case 1: // Gosper Glider Gun + second mirrored gun if space allows.
                    PutPattern(g, w, h, Math.Max(2, cx - 32), Math.Max(2, cy - 18), new[]
                    {
                        "........................#...........",
                        "......................#.#...........",
                        "............##......##............##",
                        "...........#...#....##............##",
                        "##........#.....#...##..............",
                        "##........#...#.##....#.#...........",
                        "..........#.....#.......#...........",
                        "...........#...#....................",
                        "............##......................",
                    });
                    // Add an eater/target glider cluster below-right for rich collisions.
                    PutPattern(g, w, h, cx + 18, cy + 8, new[]
                    {
                        ".##",
                        "##.",
                        ".#.",
                    });
                    return "1:Gosper Gun";
                case 2: // R-Pentomino (chaotic methuselah, stabilizes at gen 1103).
                    PutPattern(g, w, h, cx - 1, cy - 1, new[]
                    {
                        ".##",
                        "##.",
                        ".#.",
                    });
                    return "2:R-Pentomino";
                case 3: // Acorn (grows for 5206 generations from 7 cells!).
                    PutPattern(g, w, h, cx - 3, cy - 1, new[]
                    {
                        ".#.....",
                        "...#...",
                        "##..###",
                    });
                    return "3:Acorn";
                case 4: // Pulsar + Lightweight Spaceships.
                    PutPattern(g, w, h, cx - 6, cy - 6, new[]
                    {
                        "..###...###..",
                        ".............",
                        "#....#.#....#",
                        "#....#.#....#",
                        "#....#.#....#",
                        "..###...###..",
                        ".............",
                        "..###...###..",
                        "#....#.#....#",
                        "#....#.#....#",
                        "#....#.#....#",
                        ".............",
                        "..###...###..",
                    });
                    PutPattern(g, w, h, 4, cy - 14, new[]
                    {
                        ".#..#",
                        "....#",
                        "#...#",
                        ".####",
                    });
                    PutPattern(g, w, h, 4, cy + 12, new[]
                    {
                        ".#..#",
                        "....#",
                        "#...#",
                        ".####",
                    });
                    return "4:Pulsar+LWSS";
                default: // Random soup (~26% density).
                    for (int i = 0; i < g.Length; i++)
                        g[i] = (NextRand() & 15) < 4 ? (byte)1 : (byte)0;
                    return "5:Random Soup";
            }
        }
    }
}
