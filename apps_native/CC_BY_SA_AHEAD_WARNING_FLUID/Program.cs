// FLUID: Port of Yusuke Endoh's IOCCC 2012 ASCII SPH fluid simulator (endoh1.c)
// to SharpOS, with spatial-grid acceleration, interactive gravity tilting,
// multiple tank scenes, and TrueColor depth/velocity foam shading.
//
// Licence: CC BY-SA 4.0 (LICENSE beside this file), unlike the rest of SharpOS
// (CC0): this is an adaptation of a work under that licence, and ShareAlike
// keeps it there. A separate application; nothing here goes into the kernel or std.
//   Original: endoh1.c, Yusuke Endoh, IOCCC 2012 ("Most complex ASCII fluid"),
//   https://www.ioccc.org/2012/endoh1/ ,
//   https://github.com/ioccc-src/winner/tree/master/2012/endoh1
//   IOCCC content: CC BY-SA 4.0 (https://www.ioccc.org/license.html; 2012 rules:
//   CC BY-SA 3.0, which allows adaptations under 4.0).
//   Changes: C# instead of C; spatial grid for neighbours; gravity tilting;
//   four scenes; colour by depth and velocity; SharpOS terminal and keys.
//
// Keys: 1-4 scenes (Dam Break, Dual Splash, Waterfall, Funnel),
//       arrows tilt gravity, g reset gravity, Space pause, r reset, c color/mono, q quit.

using System;
using System.Runtime;
using System.Text;
using SharpOS.AppSdk;

namespace FluidApp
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

        // Classic IOCCC endoh1 4-bit marching-squares sub-cell charset:
        // bits: 1=top-left, 2=top-right, 4=bottom-left, 8=bottom-right.
        private const string FluidChars = " '`-.|//,\\|\\_\\/#";

        private struct Particle
        {
            public float X, Y;
            public float Vx, Vy;
            public float Fx, Fy;
            public float Density;
            public bool Wall;
        }

        private static int Run(string[] args)
        {
            int scene = 1;
            bool color = true;
            int maxFrames = -1;
            int delayMs = 20;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h" || a == "-?")
                {
                    Console.WriteLine("usage: fluid [--scene 1..4] [--mono] [--frames N] [--delay MS]");
                    Console.WriteLine("  scenes: 1 Dam Break, 2 Dual Splash, 3 Waterfall, 4 Funnel");
                    Console.WriteLine("  keys: 1-4 scene, arrows tilt gravity, g reset gravity, Space pause, r reset, c color, q quit");
                    return 0;
                }
                if (a == "--mono") { color = false; continue; }
                if (a == "--scene" && i + 1 < args.Length && int.TryParse(args[++i], out int s) && s >= 1 && s <= 4) { scene = s; continue; }
                if (a == "--frames" && i + 1 < args.Length && int.TryParse(args[++i], out int f) && f >= 0) { maxFrames = f; continue; }
                if (a == "--delay" && i + 1 < args.Length && int.TryParse(args[++i], out int d) && d >= 0) { delayMs = d; continue; }
                Console.Error.WriteLine("fluid: unknown argument: " + a);
                return 2;
            }

            int cols = Console.WindowWidth;
            int rows = Console.WindowHeight;
            if (cols < 40) cols = 80;
            if (rows < 16) rows = 25;

            // Keep simulation tank crisp and centered inside the terminal.
            int simW = Math.Min(cols - 1, 92);
            int simH = Math.Min(rows - 2, 34);
            int ox = (cols - 1 - simW) / 2;
            int oy = (rows - 1 - simH) / 2;

            // Physics coordinates match classic endoh1:
            // X in [0..simW], Y in [0..simH*2] (2 subrows per character cell).
            float physW = simW;
            float physH = simH * 2.0f;

            // Spatial hash grid with cell size = 2.0 (interaction radius h = 2.0).
            int cellW = (int)(physW / 2.0f) + 3;
            int cellH = (int)(physH / 2.0f) + 3;
            int[] head = new int[cellW * cellH];

            Particle[] ps = new Particle[2400];
            int[] nextIdx = new int[ps.Length];
            byte[] bits = new byte[simW * simH];
            byte[] wallMask = new byte[simW * simH];
            float[] speedMap = new float[simW * simH];

            string sceneName = BuildScene(ps, out int count, out int fluidCount, simW, simH, scene);
            float gx = 0.0f, gy = 1.0f;
            bool paused = false;
            long frame = 0;

            var sb = new StringBuilder(simW * simH * 5);
            bool prevCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            AppHost.Terminal.Write("\u001b[?1049h\u001b[?25l\u001b[2J\u001b[H");

            try
            {
                while (true)
                {
                    if (!paused)
                    {
                        // 3 physics substeps per visual frame for lively, splashy fluid motion.
                        for (int sub = 0; sub < 3; sub++)
                            StepPhysics(ps, count, head, nextIdx, cellW, cellH, physW, physH, gx, gy);
                    }

                    DrawFrame(sb, ps, count, bits, wallMask, speedMap, simW, simH, cols - 1, ox, oy,
                              color, sceneName, fluidCount, frame, gx, gy, paused);
                    AppHost.Terminal.Write(sb.ToString());

                    frame++;
                    if (maxFrames >= 0 && frame >= maxFrames) break;

                    while (Console.KeyAvailable)
                    {
                        ConsoleKeyInfo k = Console.ReadKey(true);
                        if (k.Key == ConsoleKey.Escape || k.KeyChar == 'q' || k.KeyChar == 'Q' || k.KeyChar == '\x03')
                            goto Done;
                        if (k.KeyChar == ' ') paused = !paused;
                        else if (k.KeyChar == 'c' || k.KeyChar == 'C') color = !color;
                        else if (k.KeyChar == 'g' || k.KeyChar == 'G') { gx = 0.0f; gy = 1.0f; }
                        else if (k.KeyChar == 'r' || k.KeyChar == 'R')
                        {
                            sceneName = BuildScene(ps, out count, out fluidCount, simW, simH, scene);
                            gx = 0.0f; gy = 1.0f; frame = 0;
                        }
                        else if (k.KeyChar >= '1' && k.KeyChar <= '4')
                        {
                            scene = k.KeyChar - '0';
                            sceneName = BuildScene(ps, out count, out fluidCount, simW, simH, scene);
                            gx = 0.0f; gy = 1.0f; frame = 0;
                        }
                        else if (k.Key == ConsoleKey.LeftArrow) gx = Math.Max(-1.6f, gx - 0.35f);
                        else if (k.Key == ConsoleKey.RightArrow) gx = Math.Min(1.6f, gx + 0.35f);
                        else if (k.Key == ConsoleKey.UpArrow) gy = Math.Max(-1.4f, gy - 0.35f);
                        else if (k.Key == ConsoleKey.DownArrow) gy = Math.Min(1.8f, gy + 0.35f);
                    }

                    if (delayMs > 0) AppThreads.Sleep((uint)delayMs);
                }
            Done:;
            }
            finally
            {
                AppHost.Terminal.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
                Console.TreatControlCAsInput = prevCtrlC;
            }
            return 0;
        }

        // Classic endoh1 SPH equations accelerated with a uniform spatial grid (O(N) vs O(N^2)).
        private static void StepPhysics(Particle[] ps, int count, int[] head, int[] nextIdx,
                                        int cellW, int cellH, float physW, float physH, float gx, float gy)
        {
            for (int i = 0; i < head.Length; i++) head[i] = -1;

            // Insert all particles (wall + fluid) into spatial hash cells of size 2.0.
            for (int i = 0; i < count; i++)
            {
                int cx = (int)(ps[i].X * 0.5f) + 1;
                int cy = (int)(ps[i].Y * 0.5f) + 1;
                if (cx < 1) cx = 1; else if (cx >= cellW - 1) cx = cellW - 2;
                if (cy < 1) cy = 1; else if (cy >= cellH - 1) cy = cellH - 2;
                int c = cy * cellW + cx;
                nextIdx[i] = head[c];
                head[c] = i;
                ps[i].Density = ps[i].Wall ? 9.0f : 0.0f;
            }

            // Pass 1: Density accumulation (smoothing radius h = 2.0).
            for (int i = 0; i < count; i++)
            {
                float xi = ps[i].X, yi = ps[i].Y;
                int cx = (int)(xi * 0.5f) + 1;
                int cy = (int)(yi * 0.5f) + 1;
                if (cx < 1) cx = 1; else if (cx >= cellW - 1) cx = cellW - 2;
                if (cy < 1) cy = 1; else if (cy >= cellH - 1) cy = cellH - 2;

                float dens = ps[i].Density;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int row = (cy + dy) * cellW;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int j = head[row + cx + dx]; j >= 0; j = nextIdx[j])
                        {
                            float rx = xi - ps[j].X;
                            float ry = yi - ps[j].Y;
                            float r2 = rx * rx + ry * ry;
                            if (r2 < 4.0f)
                            {
                                float q = 1.0f - (float)Math.Sqrt(r2) * 0.5f;
                                dens += q * q;
                            }
                        }
                    }
                }
                ps[i].Density = dens;
            }

            // Pass 2: Pressure + viscosity forces (endoh1 constants: P=4, V=8, G=1).
            for (int i = 0; i < count; i++)
            {
                if (ps[i].Wall) continue;
                float xi = ps[i].X, yi = ps[i].Y;
                float vxi = ps[i].Vx, vyi = ps[i].Vy;
                float di = ps[i].Density;

                int cx = (int)(xi * 0.5f) + 1;
                int cy = (int)(yi * 0.5f) + 1;
                if (cx < 1) cx = 1; else if (cx >= cellW - 1) cx = cellW - 2;
                if (cy < 1) cy = 1; else if (cy >= cellH - 1) cy = cellH - 2;

                float fx = gx * 1.6f;
                float fy = gy * 1.6f;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int row = (cy + dy) * cellW;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int j = head[row + cx + dx]; j >= 0; j = nextIdx[j])
                        {
                            if (i == j) continue;
                            float rx = xi - ps[j].X;
                            float ry = yi - ps[j].Y;
                            float r2 = rx * rx + ry * ry;
                            if (r2 < 4.0f && r2 > 1e-6f)
                            {
                                float r = (float)Math.Sqrt(r2);
                                float q = 1.0f - r * 0.5f;
                                float dj = ps[j].Density;
                                float invD = dj > 0.01f ? 1.0f / dj : 100.0f;
                                // Positive pressure repels along (xi - xj); walls only repel.
                                float press = (di + dj - 3.0f) * 5.0f;
                                if (ps[j].Wall)
                                {
                                    if (press < 0.0f) press = 0.0f;
                                    press += 4.0f;
                                }
                                else if (press < -0.25f)
                                {
                                    press = -0.25f;
                                }
                                float visc = ps[j].Wall ? 1.5f : 4.5f;
                                float scale = q * invD;
                                fx += scale * (rx * press + (ps[j].Vx - vxi) * visc);
                                fy += scale * (ry * press + (ps[j].Vy - vyi) * visc);
                            }
                        }
                    }
                }
                ps[i].Fx = fx;
                ps[i].Fy = fy;
            }

            // Pass 3: Symplectic Euler integration with soft wall bounds.
            const float dt = 0.065f;
            float maxX = physW - 2.0f;
            float maxY = physH - 2.0f;
            for (int i = 0; i < count; i++)
            {
                if (ps[i].Wall) continue;
                float vx = ps[i].Vx + ps[i].Fx * dt;
                float vy = ps[i].Vy + ps[i].Fy * dt;
                // Velocity clamp to prevent numerical blowup on sharp collisions.
                float v2 = vx * vx + vy * vy;
                if (v2 > 144.0f)
                {
                    float s = 12.0f / (float)Math.Sqrt(v2);
                    vx *= s;
                    vy *= s;
                }
                float nx = ps[i].X + vx * dt;
                float ny = ps[i].Y + vy * dt;
                if (nx < 1.5f) { nx = 1.5f; vx = Math.Abs(vx) * 0.4f; }
                else if (nx > maxX) { nx = maxX; vx = -Math.Abs(vx) * 0.4f; }
                if (ny < 1.5f) { ny = 1.5f; vy = Math.Abs(vy) * 0.4f; }
                else if (ny > maxY) { ny = maxY; vy = -Math.Abs(vy) * 0.4f; }
                ps[i].X = nx;
                ps[i].Y = ny;
                ps[i].Vx = vx;
                ps[i].Vy = vy;
            }
        }

        private static void DrawFrame(StringBuilder sb, Particle[] ps, int count, byte[] bits, byte[] wallMask,
                                      float[] speedMap, int simW, int simH, int termW, int ox, int oy,
                                      bool color, string sceneName, int fluidCount, long frame, float gx, float gy, bool paused)
        {
            Array.Clear(bits, 0, bits.Length);
            Array.Clear(wallMask, 0, wallMask.Length);
            Array.Clear(speedMap, 0, speedMap.Length);

            // Rasterize particles into 2x2 subcell masks (classic endoh1 rendering).
            for (int i = 0; i < count; i++)
            {
                int ix = (int)ps[i].X;
                int iy = (int)(ps[i].Y * 0.5f);
                if (ix < 0 || ix >= simW || iy < 0 || iy >= simH) continue;
                int idx = iy * simW + ix;
                if (ps[i].Wall)
                {
                    wallMask[idx] = 1;
                    bits[idx] = 15;
                    continue;
                }

                float spd = Math.Abs(ps[i].Vx) + Math.Abs(ps[i].Vy);
                // Splat particle to its 4-bit marching-squares neighbors.
                int subY = (int)ps[i].Y & 1;
                if (subY == 0)
                {
                    bits[idx] |= 3;
                    if (ix > 0) bits[idx - 1] |= 2;
                }
                else
                {
                    bits[idx] |= 12;
                    if (ix > 0) bits[idx - 1] |= 8;
                }
                if (spd > speedMap[idx]) speedMap[idx] = spd;
            }

            sb.Clear();
            sb.Append("\u001b[H");
            for (int r = 0; r < oy; r++) sb.Append("\r\n");

            string pad = ox > 0 ? new string(' ', ox) : "";
            int lastRgb = -1;

            for (int y = 0; y < simH; y++)
            {
                if (ox > 0) sb.Append(pad);
                int row = y * simW;
                for (int x = 0; x < simW; x++)
                {
                    int idx = row + x;
                    byte b = bits[idx];
                    if (b == 0)
                    {
                        sb.Append(' ');
                        continue;
                    }
                    if (wallMask[idx] != 0)
                    {
                        if (color && lastRgb != 0x64748B)
                        {
                            sb.Append("\u001b[38;2;100;116;139m");
                            lastRgb = 0x64748B;
                        }
                        sb.Append('#');
                        continue;
                    }

                    if (color)
                    {
                        // Water color: deep blue (calm) -> vivid cyan (flowing) -> bright foam white (fast splash!).
                        float spd = speedMap[idx];
                        int rgb = spd > 5.0f ? 0xE0F7FF
                                : spd > 3.2f ? 0x67E8F9
                                : spd > 1.8f ? 0x22D3EE
                                : spd > 0.8f ? 0x0EA5E9
                                : 0x2563EB;
                        if (rgb != lastRgb)
                        {
                            sb.Append("\u001b[38;2;")
                              .Append((rgb >> 16) & 255).Append(';')
                              .Append((rgb >> 8) & 255).Append(';')
                              .Append(rgb & 255).Append('m');
                            lastRgb = rgb;
                        }
                    }
                    sb.Append(FluidChars[b & 15]);
                }
                sb.Append("\r\n");
            }

            // Status bar on bottom row.
            sb.Append("\u001b[").Append((oy + simH + 1).ToString()).Append(";1H\u001b[0;30;47m");
            var st = new StringBuilder();
            st.Append(" FLUID SPH [").Append(sceneName).Append("]  particles ").Append(fluidCount.ToString())
              .Append("  frame ").Append(frame.ToString())
              .Append("  g=(").Append(((int)(gx * 10)).ToString()).Append(',').Append(((int)(gy * 10)).ToString()).Append(')');
            if (paused) st.Append("  PAUSED");
            st.Append("  | 1-4 scene  arrows tilt  g resetG  r reset  c color  q quit");
            string status = st.ToString();
            if (status.Length > termW) status = status.Substring(0, termW);
            sb.Append(status);
            for (int i = status.Length; i < termW; i++) sb.Append(' ');
            sb.Append("\u001b[0m");
        }

        private static void AddWall(Particle[] ps, ref int n, int x, int yCell)
        {
            if (n + 2 > ps.Length) return;
            ps[n++] = new Particle { X = x + 0.5f, Y = yCell * 2.0f + 0.5f, Wall = true };
            ps[n++] = new Particle { X = x + 0.5f, Y = yCell * 2.0f + 1.5f, Wall = true };
        }

        private static void AddFluidBox(Particle[] ps, ref int n, ref int fluidCount, float x0, float y0, float x1, float y1, float stepX, float stepY)
        {
            int row = 0;
            for (float y = y0; y <= y1; y += stepY)
            {
                float jitter = (row++ & 1) * 0.25f;
                for (float x = x0 + jitter; x <= x1; x += stepX)
                {
                    if (n >= ps.Length) return;
                    ps[n++] = new Particle { X = x, Y = y, Wall = false };
                    fluidCount++;
                }
            }
        }

        private static string BuildScene(Particle[] ps, out int count, out int fluidCount, int simW, int simH, int scene)
        {
            count = 0;
            fluidCount = 0;

            // Outer tank walls (left, right, bottom).
            for (int x = 0; x < simW; x++) AddWall(ps, ref count, x, simH - 1);
            for (int y = 0; y < simH - 1; y++)
            {
                AddWall(ps, ref count, 0, y);
                AddWall(ps, ref count, simW - 1, y);
            }

            float physW = simW;
            float physH = simH * 2.0f;

            switch (scene)
            {
                case 1: // Classic Dam Break.
                    AddFluidBox(ps, ref count, ref fluidCount, 3.0f, 6.0f, physW * 0.36f, physH - 4.0f, 1.35f, 1.35f);
                    return "1:Dam Break";

                case 2: // Dual Splash (two columns smashing in the center!).
                    AddFluidBox(ps, ref count, ref fluidCount, 3.0f, 8.0f, physW * 0.24f, physH - 4.0f, 1.4f, 1.4f);
                    AddFluidBox(ps, ref count, ref fluidCount, physW * 0.76f, 8.0f, physW - 4.0f, physH - 4.0f, 1.4f, 1.4f);
                    return "2:Dual Splash";

                case 3: // Waterfall cascading over two stepped shelves!
                    for (int x = 1; x < simW * 42 / 100; x++) AddWall(ps, ref count, x, simH * 36 / 100);
                    for (int x = simW * 35 / 100; x < simW * 78 / 100; x++) AddWall(ps, ref count, x, simH * 66 / 100);
                    AddFluidBox(ps, ref count, ref fluidCount, 3.0f, 3.0f, physW * 0.36f, physH * 0.33f, 1.3f, 1.3f);
                    return "3:Waterfall";

                default: // Funnel pouring into a pool!
                    int mid = simW / 2;
                    for (int i = 0; i < simH / 3; i++)
                    {
                        int xL = 2 + i * 2;
                        int xR = simW - 3 - i * 2;
                        int y = simH / 4 + i;
                        if (xL < mid - 4) AddWall(ps, ref count, xL, y);
                        if (xL + 1 < mid - 4) AddWall(ps, ref count, xL + 1, y);
                        if (xR > mid + 4) AddWall(ps, ref count, xR, y);
                        if (xR - 1 > mid + 4) AddWall(ps, ref count, xR - 1, y);
                    }
                    AddFluidBox(ps, ref count, ref fluidCount, physW * 0.22f, 3.0f, physW * 0.78f, physH * 0.26f, 1.35f, 1.35f);
                    return "4:Funnel";
            }
        }
    }
}
