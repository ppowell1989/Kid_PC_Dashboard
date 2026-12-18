using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;

namespace KidsPc.Helper;

/// <summary>
/// The heavy lifting of the hardware test, in its own process (<c>KidsPcHelper.exe stress &lt;kind&gt; &lt;seconds&gt; &lt;out.json&gt;</c>)
/// so the helper service keeps answering the hub, and a crash or a 12 GB allocation here never takes it down.
/// Every stress kind checks its own sums: the same work done twice must give the same bits, or the hardware made a
/// mistake (that is what a stability test is for; heat alone proves nothing).
/// Kinds: cpubench, membench, cpu, ram, gpubench, gpu, vram.
/// </summary>
public static class StressWorker
{
    public static int Run(string[] args)
    {
        var kind = args.ElementAtOrDefault(0) ?? "";
        var seconds = double.TryParse(args.ElementAtOrDefault(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 60;
        var outFile = args.ElementAtOrDefault(2);
        Dictionary<string, object?> result;
        var sw = Stopwatch.StartNew();
        try
        {
            result = kind switch
            {
                "cpubench" => CpuBench(),
                "membench" => MemBench(),
                "cpu" => CpuStress(seconds),
                "ram" => RamTest(seconds),
                "gpubench" => Gpu.Bench(),
                "gpu" => Gpu.Burn(seconds),
                "vram" => Gpu.VramTest(seconds),
                _ => new() { ["error"] = $"unknown kind {kind}" },
            };
        }
        catch (Exception ex) { result = new() { ["error"] = $"{ex.GetType().Name}: {ex.Message}" }; }
        result["kind"] = kind;
        result["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1);
        var json = JsonSerializer.Serialize(result);
        if (!string.IsNullOrEmpty(outFile)) File.WriteAllText(outFile, json);
        Console.Out.WriteLine(json);
        return result.ContainsKey("error") ? 2 : 0;
    }

    // ------------------------------------------------------------------------------------------------ CPU

    /// <summary>One fixed piece of CPU work: 8 floating-point chains (256-bit, fused multiply-add where the CPU has it)
    /// plus an integer hash. The result depends only on the seed, so every core must get the same answer for it.</summary>
    public static ulong Chunk(int seed, int rounds = 200_000)
    {
        var x = 1.0 + seed * 1e-9;
        var a0 = Vector256.Create(x, x + 0.1, x + 0.2, x + 0.3);
        var a1 = a0 + Vector256.Create(1.0); var a2 = a0 + Vector256.Create(2.0); var a3 = a0 + Vector256.Create(3.0);
        var a4 = a0 + Vector256.Create(4.0); var a5 = a0 + Vector256.Create(5.0); var a6 = a0 + Vector256.Create(6.0); var a7 = a0 + Vector256.Create(7.0);
        var m = Vector256.Create(0.9999999); var c = Vector256.Create(1e-7);
        ulong h = (ulong)seed * 0x9E3779B97F4A7C15UL + 1;
        if (Fma.IsSupported)
        {
            for (var i = 0; i < rounds; i++)
            {
                a0 = Fma.MultiplyAdd(a0, m, c); a1 = Fma.MultiplyAdd(a1, m, c); a2 = Fma.MultiplyAdd(a2, m, c); a3 = Fma.MultiplyAdd(a3, m, c);
                a4 = Fma.MultiplyAdd(a4, m, c); a5 = Fma.MultiplyAdd(a5, m, c); a6 = Fma.MultiplyAdd(a6, m, c); a7 = Fma.MultiplyAdd(a7, m, c);
                h = h * 6364136223846793005UL + 1442695040888963407UL; h ^= h >> 29;
            }
        }
        else
        {
            for (var i = 0; i < rounds; i++)
            {
                a0 = a0 * m + c; a1 = a1 * m + c; a2 = a2 * m + c; a3 = a3 * m + c;
                a4 = a4 * m + c; a5 = a5 * m + c; a6 = a6 * m + c; a7 = a7 * m + c;
                h = h * 6364136223846793005UL + 1442695040888963407UL; h ^= h >> 29;
            }
        }
        var sum = a0 + a1 + a2 + a3 + a4 + a5 + a6 + a7;
        for (var k = 0; k < 4; k++) h = (h ^ (ulong)BitConverter.DoubleToInt64Bits(sum.GetElement(k))) * 0x100000001B3UL;
        return h;
    }

    private const int Seeds = 64;

    private static ulong[] References()
    {
        var r = new ulong[Seeds];
        for (var i = 0; i < Seeds; i++) r[i] = Chunk(i);
        return r;
    }

    /// <summary>Chunks per second on one core and on all of them: the same score on both PCs means the same CPU health.</summary>
    private static Dictionary<string, object?> CpuBench()
    {
        Chunk(0);   // warm up the JIT
        var one = Rate(1, TimeSpan.FromSeconds(15));
        var all = Rate(Environment.ProcessorCount, TimeSpan.FromSeconds(20));
        return new()
        {
            ["threads"] = Environment.ProcessorCount,
            ["fma"] = Fma.IsSupported,
            ["single_score"] = Math.Round(one, 1),
            ["multi_score"] = Math.Round(all, 1),
            ["scaling"] = Math.Round(all / Math.Max(one, 0.001), 2),
        };
    }

    private static double Rate(int threads, TimeSpan time)
    {
        long done = 0;
        var until = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
        var sw = Stopwatch.StartNew();
        var ts = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            var i = t;
            while (Stopwatch.GetTimestamp() < until) { Chunk(i++ % Seeds); Interlocked.Increment(ref done); }
        }) { IsBackground = true }).ToList();
        ts.ForEach(t => t.Start());
        ts.ForEach(t => t.Join());
        return done / sw.Elapsed.TotalSeconds;
    }

    /// <summary>Every thread busy for the whole time, each chunk checked against the answer worked out at the start.</summary>
    private static Dictionary<string, object?> CpuStress(double seconds)
    {
        var refs = References();
        long done = 0, errors = 0;
        var firstError = "";
        var until = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        var threads = Environment.ProcessorCount;
        var ts = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            var i = t * 7;
            while (Stopwatch.GetTimestamp() < until)
            {
                var seed = i++ % Seeds;
                if (Chunk(seed) != refs[seed])
                {
                    if (Interlocked.Increment(ref errors) == 1) firstError = $"thread {t}, seed {seed}, at {DateTimeOffset.Now:HH:mm:ss}";
                }
                Interlocked.Increment(ref done);
            }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToList();
        ts.ForEach(t => t.Start());
        ts.ForEach(t => t.Join());
        return new() { ["threads"] = threads, ["checked"] = done, ["errors"] = errors, ["first_error"] = firstError, ["fma"] = Fma.IsSupported };
    }

    // ------------------------------------------------------------------------------------------------ memory

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public static (ulong Total, ulong Free) PhysicalMemory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? (m.ullTotalPhys, m.ullAvailPhys) : (0, 0);
    }

    /// <summary>Copy speed of main memory (read + write, GB/s) on one core and all cores. Dual-channel DDR5 is roughly
    /// twice single-channel, so this also shows whether both memory sticks are working together.</summary>
    private static Dictionary<string, object?> MemBench()
    {
        const int size = 256 << 20;
        var threads = Environment.ProcessorCount;
        var src = Enumerable.Range(0, threads).Select(_ => GC.AllocateUninitializedArray<byte>(size)).ToArray();
        var dst = Enumerable.Range(0, threads).Select(_ => GC.AllocateUninitializedArray<byte>(size)).ToArray();
        foreach (var a in src) Random.Shared.NextBytes(a.AsSpan(0, 4096));
        foreach (var a in src.Concat(dst)) a.AsSpan().Fill(1);
        double Copy(int n, int reps)
        {
            var sw = Stopwatch.StartNew();
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = n }, t => { for (var r = 0; r < reps; r++) src[t].AsSpan().CopyTo(dst[t]); });
            return 2.0 * size * n * reps / sw.Elapsed.TotalSeconds / 1e9;
        }
        Copy(1, 2);
        var one = Enumerable.Range(0, 3).Max(_ => Copy(1, 8));
        var all = Enumerable.Range(0, 3).Max(_ => Copy(threads, 4));
        return new() { ["single_gbs"] = Math.Round(one, 1), ["multi_gbs"] = Math.Round(all, 1) };
    }

    /// <summary>Fills most of the free memory with patterns and reads them back, pass after pass, until the time is up.
    /// Patterns: each word's own address (finds address-line faults), its inverse, and a pseudo-random stream.</summary>
    private static Dictionary<string, object?> RamTest(double seconds)
    {
        var (total, free) = PhysicalMemory();
        const int blockWords = 8 << 20;   // 64 MB blocks
        var want = (long)(Math.Min(free * 0.80, total * 0.75));
        var blocks = new List<ulong[]>();
        try
        {
            while ((long)blocks.Count * blockWords * 8 < want) blocks.Add(GC.AllocateUninitializedArray<ulong>(blockWords));
        }
        catch (OutOfMemoryException) { }
        var bytes = (long)blocks.Count * blockWords * 8;
        long errors = 0, passes = 0;
        var firstError = "";
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var threads = Environment.ProcessorCount;
        while (DateTime.UtcNow < until)
        {
            var pass = passes;
            var mode = (int)(pass % 3);
            ulong Value(int b, int i, ref ulong rng) => mode switch
            {
                0 => ((ulong)b << 32 | (uint)i) ^ (ulong)pass,
                1 => ~(((ulong)b << 32 | (uint)i) ^ (ulong)pass),
                _ => rng = rng ^ (rng << 13) ^ (rng >> 7) ^ (rng << 17),
            };
            Parallel.For(0, blocks.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, b =>
            {
                var a = blocks[b]; ulong rng = 0x2545F4914F6CDD1DUL ^ (ulong)(b + 1) * 0x9E3779B97F4A7C15UL ^ (ulong)pass;
                for (var i = 0; i < a.Length; i++) a[i] = Value(b, i, ref rng);
            });
            Parallel.For(0, blocks.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, b =>
            {
                var a = blocks[b]; ulong rng = 0x2545F4914F6CDD1DUL ^ (ulong)(b + 1) * 0x9E3779B97F4A7C15UL ^ (ulong)pass;
                for (var i = 0; i < a.Length; i++)
                {
                    var expect = Value(b, i, ref rng);
                    if (a[i] != expect && Interlocked.Increment(ref errors) == 1)
                        firstError = $"block {b} word {i}: read {a[i]:X16}, wrote {expect:X16} (pass {pass})";
                }
            });
            passes++;
        }
        return new()
        {
            ["tested_gb"] = Math.Round(bytes / 1e9, 1),
            ["total_gb"] = Math.Round(total / 1e9, 1),
            ["passes"] = passes,
            ["errors"] = errors,
            ["first_error"] = firstError,
        };
    }

    // ------------------------------------------------------------------------------------------------ graphics card

    /// <summary>The graphics card through NVIDIA's own driver library (nvcuda.dll, installed with every GeForce driver).
    /// A hand-written PTX kernel keeps every core busy with fused multiply-adds and writes one number per thread; the
    /// same launch must give the same numbers every time.</summary>
    internal static class Gpu
    {
        private const string Dll = "nvcuda.dll";
        [DllImport(Dll)] private static extern int cuInit(uint flags);
        [DllImport(Dll)] private static extern int cuDeviceGet(out int dev, int ordinal);
        [DllImport(Dll)] private static extern int cuDeviceGetName(byte[] name, int len, int dev);
        [DllImport(Dll)] private static extern int cuDeviceGetAttribute(out int v, int attrib, int dev);
        [DllImport(Dll, EntryPoint = "cuCtxCreate_v2")] private static extern int cuCtxCreate(out IntPtr ctx, uint flags, int dev);
        [DllImport(Dll, EntryPoint = "cuCtxDestroy_v2")] private static extern int cuCtxDestroy(IntPtr ctx);
        [DllImport(Dll)] private static extern int cuModuleLoadData(out IntPtr mod, byte[] image);
        [DllImport(Dll)] private static extern int cuModuleGetFunction(out IntPtr fn, IntPtr mod, [MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport(Dll, EntryPoint = "cuMemAlloc_v2")] private static extern int cuMemAlloc(out ulong dptr, nuint bytes);
        [DllImport(Dll, EntryPoint = "cuMemFree_v2")] private static extern int cuMemFree(ulong dptr);
        [DllImport(Dll, EntryPoint = "cuMemGetInfo_v2")] private static extern int cuMemGetInfo(out nuint free, out nuint total);
        [DllImport(Dll, EntryPoint = "cuMemcpyDtoH_v2")] private static extern int cuMemcpyDtoH(IntPtr dst, ulong src, nuint bytes);
        [DllImport(Dll, EntryPoint = "cuMemcpyDtoD_v2")] private static extern int cuMemcpyDtoD(ulong dst, ulong src, nuint bytes);
        [DllImport(Dll, EntryPoint = "cuMemsetD32_v2")] private static extern int cuMemsetD32(ulong dptr, uint v, nuint n);
        [DllImport(Dll)] private static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz, uint shmem, IntPtr stream, IntPtr[] args, IntPtr extra);
        [DllImport(Dll)] private static extern int cuCtxSynchronize();
        [DllImport(Dll)] private static extern int cuGetErrorName(int err, out IntPtr str);

        private sealed class CudaException(string what, int code) : Exception($"{what} failed: {Name(code)} ({code})")
        {
            private static string Name(int code)
            {
                try { return cuGetErrorName(code, out var p) == 0 ? Marshal.PtrToStringAnsi(p) ?? "?" : "?"; } catch { return "?"; }
            }
        }

        private static void Ok(int code, string what) { if (code != 0) throw new CudaException(what, code); }

        private const int Chains = 8, Unroll = 4, Block = 256;

        /// <summary>PTX for burn(out, iters): 8 independent float chains x = x*m + c, unrolled 4 times per loop turn.</summary>
        private static string Ptx()
        {
            var sb = new StringBuilder();
            sb.Append(".version 7.0\n.target sm_52\n.address_size 64\n");
            sb.Append(".visible .entry burn(.param .u64 out, .param .u32 iters)\n{\n");
            sb.Append(".reg .f32 %a<8>;\n.reg .f32 %m;\n.reg .f32 %c;\n.reg .f32 %s;\n.reg .u32 %r<8>;\n.reg .u64 %d<4>;\n.reg .pred %p;\n");
            sb.Append("mov.u32 %r1, %ctaid.x;\nmov.u32 %r2, %ntid.x;\nmov.u32 %r3, %tid.x;\nmad.lo.u32 %r4, %r1, %r2, %r3;\n");
            sb.Append("cvt.rn.f32.u32 %a0, %r4;\nmul.f32 %a0, %a0, 0f3727C5AC;\n");      // gid * 1e-5
            for (var k = 1; k < Chains; k++) sb.Append($"add.f32 %a{k}, %a0, 0f{BitConverter.SingleToInt32Bits(k):X8};\n");
            sb.Append("mov.f32 %m, 0f3F7FFFEF;\nmov.f32 %c, 0f358637BD;\n");               // 0.999999, 1e-6
            sb.Append("ld.param.u32 %r5, [iters];\nmov.u32 %r6, 0;\nLOOP:\n");
            for (var u = 0; u < Unroll; u++)
                for (var k = 0; k < Chains; k++) sb.Append($"fma.rn.f32 %a{k}, %a{k}, %m, %c;\n");
            sb.Append("add.u32 %r6, %r6, 1;\nsetp.lt.u32 %p, %r6, %r5;\n@%p bra LOOP;\n");
            sb.Append("mov.f32 %s, %a0;\n");
            for (var k = 1; k < Chains; k++) sb.Append($"add.f32 %s, %s, %a{k};\n");
            sb.Append("ld.param.u64 %d1, [out];\ncvta.to.global.u64 %d1, %d1;\nmul.wide.u32 %d2, %r4, 4;\nadd.u64 %d3, %d1, %d2;\nst.global.f32 [%d3], %s;\nret;\n}\n");
            return sb.ToString();
        }

        private sealed class Session : IDisposable
        {
            public IntPtr Ctx, Fn;
            public string Name = "";
            public int Sms, ClockKhz, Major, Minor;
            public ulong Out;
            public uint Blocks;
            public int Threads => (int)Blocks * Block;

            public Session()
            {
                Ok(cuInit(0), "cuInit");
                Ok(cuDeviceGet(out var dev, 0), "cuDeviceGet");
                var name = new byte[256];
                Ok(cuDeviceGetName(name, name.Length, dev), "cuDeviceGetName");
                Name = Encoding.ASCII.GetString(name).TrimEnd('\0');
                cuDeviceGetAttribute(out Sms, 16, dev);        // multiprocessors
                cuDeviceGetAttribute(out ClockKhz, 13, dev);
                cuDeviceGetAttribute(out Major, 75, dev);
                cuDeviceGetAttribute(out Minor, 76, dev);
                Ok(cuCtxCreate(out Ctx, 0, dev), "cuCtxCreate");
                Ok(cuModuleLoadData(out var mod, Encoding.ASCII.GetBytes(Ptx() + "\0")), "cuModuleLoadData");
                Ok(cuModuleGetFunction(out Fn, mod, "burn"), "cuModuleGetFunction");
                Blocks = (uint)Math.Max(1, Sms) * 16;
                Ok(cuMemAlloc(out Out, (nuint)(Threads * 4)), "cuMemAlloc");
            }

            /// <summary>One launch; returns its seconds and (if asked) the numbers it wrote.</summary>
            public double Launch(uint iters, float[]? into)
            {
                var pOut = Marshal.AllocHGlobal(8); var pIt = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.WriteInt64(pOut, (long)Out); Marshal.WriteInt32(pIt, (int)iters);
                    var sw = Stopwatch.StartNew();
                    Ok(cuLaunchKernel(Fn, Blocks, 1, 1, Block, 1, 1, 0, IntPtr.Zero, [pOut, pIt], IntPtr.Zero), "cuLaunchKernel");
                    Ok(cuCtxSynchronize(), "cuCtxSynchronize");
                    var t = sw.Elapsed.TotalSeconds;
                    if (into is not null)
                    {
                        var h = GCHandle.Alloc(into, GCHandleType.Pinned);
                        try { Ok(cuMemcpyDtoH(h.AddrOfPinnedObject(), Out, (nuint)(into.Length * 4)), "cuMemcpyDtoH"); }
                        finally { h.Free(); }
                    }
                    return t;
                }
                finally { Marshal.FreeHGlobal(pOut); Marshal.FreeHGlobal(pIt); }
            }

            /// <summary>Loop turns for one launch of about the given seconds (well under Windows' 2 s driver watchdog).</summary>
            public uint Calibrate(double target)
            {
                uint iters = 1024;
                Launch(iters, null);
                for (var i = 0; i < 6; i++)
                {
                    var t = Launch(iters, null);
                    var next = (uint)Math.Clamp(iters * target / Math.Max(t, 1e-4), 64, 4_000_000);
                    if (Math.Abs(next - (double)iters) / iters < 0.1) break;
                    iters = next;
                }
                return iters;
            }

            public double Tflops(uint iters, double seconds) => (double)Threads * iters * Chains * Unroll * 2 / seconds / 1e12;

            public Dictionary<string, object?> Info() => new()
            {
                ["gpu"] = Name, ["sms"] = Sms, ["boost_clock_mhz"] = ClockKhz / 1000, ["compute"] = $"{Major}.{Minor}",
            };

            public void Dispose()
            {
                if (Out != 0) cuMemFree(Out);
                if (Ctx != IntPtr.Zero) cuCtxDestroy(Ctx);
            }
        }

        /// <summary>Peak arithmetic (TFLOPS, FP32) and memory copy speed (GB/s) of the card, to set against its spec.</summary>
        public static Dictionary<string, object?> Bench()
        {
            using var g = new Session();
            var iters = g.Calibrate(0.1);
            var best = 0.0;
            for (var i = 0; i < 40; i++) best = Math.Max(best, g.Tflops(iters, g.Launch(iters, null)));
            var r = g.Info();
            r["tflops"] = Math.Round(best, 2);
            // Device-to-device copies of 512 MB: each byte read once and written once.
            const nuint size = 512u << 20;
            Ok(cuMemAlloc(out var a, size), "cuMemAlloc"); Ok(cuMemAlloc(out var b, size), "cuMemAlloc");
            try
            {
                cuMemsetD32(a, 0x5A5A5A5A, size / 4);
                cuMemcpyDtoD(b, a, size); cuCtxSynchronize();
                var bw = 0.0;
                for (var rep = 0; rep < 3; rep++)
                {
                    var sw = Stopwatch.StartNew();
                    for (var i = 0; i < 10; i++) Ok(cuMemcpyDtoD(b, a, size), "cuMemcpyDtoD");
                    Ok(cuCtxSynchronize(), "sync");
                    bw = Math.Max(bw, 2.0 * size * 10 / sw.Elapsed.TotalSeconds / 1e9);
                }
                r["vram_gbs"] = Math.Round(bw, 0);
            }
            finally { cuMemFree(a); cuMemFree(b); }
            cuMemGetInfo(out var free, out var total);
            r["vram_total_gb"] = Math.Round(total / 1e9, 1);
            return r;
        }

        /// <summary>The card flat out for the whole time, every launch's numbers checked against the first one's.</summary>
        public static Dictionary<string, object?> Burn(double seconds)
        {
            using var g = new Session();
            var iters = g.Calibrate(0.15);
            var reference = new float[g.Threads];
            g.Launch(iters, reference);
            var got = new float[g.Threads];
            long launches = 0, errors = 0, badLaunches = 0;
            var firstError = "";
            var tf = new List<double>();
            var until = DateTime.UtcNow.AddSeconds(seconds);
            var lastCheck = DateTime.MinValue;
            while (DateTime.UtcNow < until)
            {
                // Check every launch's numbers once a second; the launches between keep the card loaded without pauses.
                var check = DateTime.UtcNow - lastCheck > TimeSpan.FromSeconds(1);
                var t = g.Launch(iters, check ? got : null);
                launches++;
                if (launches % 20 == 0) tf.Add(g.Tflops(iters, t));
                if (!check) continue;
                lastCheck = DateTime.UtcNow;
                var bad = 0;
                for (var i = 0; i < got.Length; i++)
                    if (BitConverter.SingleToInt32Bits(got[i]) != BitConverter.SingleToInt32Bits(reference[i]))
                    {
                        if (bad++ == 0 && errors == 0) firstError = $"thread {i}: {got[i]:R} instead of {reference[i]:R} at {DateTimeOffset.Now:HH:mm:ss}";
                    }
                if (bad > 0) { errors += bad; badLaunches++; }
            }
            var r = g.Info();
            r["launches"] = launches;
            r["errors"] = errors;
            r["bad_launches"] = badLaunches;
            r["first_error"] = firstError;
            if (tf.Count > 0)
            {
                tf.Sort();
                r["tflops_start"] = Math.Round(tf.Take(Math.Max(1, tf.Count / 10)).Average(), 2);   // slowest tenth
                r["tflops_median"] = Math.Round(tf[tf.Count / 2], 2);
                r["tflops_min"] = Math.Round(tf[0], 2);
            }
            return r;
        }

        /// <summary>Video memory: most of what is free, filled with a different pattern per 128 MB chunk and read back,
        /// pattern after pattern, until the time is up.</summary>
        public static Dictionary<string, object?> VramTest(double seconds)
        {
            using var g = new Session();
            const int chunkWords = 32 << 20;       // 128 MB
            const nuint chunkBytes = (nuint)chunkWords * 4;
            cuMemGetInfo(out var free, out var total);
            var chunks = new List<ulong>();
            var keep = (ulong)(768u << 20);        // leave room for Windows' own screen
            while ((ulong)(chunks.Count + 1) * chunkBytes + keep < free && cuMemAlloc(out var p, chunkBytes) == 0) chunks.Add(p);
            var host = new uint[chunkWords];
            var hh = GCHandle.Alloc(host, GCHandleType.Pinned);
            long errors = 0, passes = 0;
            var firstError = "";
            uint[] patterns = [0x00000000, 0xFFFFFFFF, 0xAAAAAAAA, 0x55555555, 0xA5A5A5A5, 0x5A5A5A5A, 0x01010101, 0xFEFEFEFE];
            try
            {
                var until = DateTime.UtcNow.AddSeconds(seconds);
                while (DateTime.UtcNow < until)
                {
                    var pat = patterns[passes % patterns.Length];
                    uint Want(int c) => pat ^ (uint)(c * 0x9E3779B9);
                    for (var c = 0; c < chunks.Count; c++) Ok(cuMemsetD32(chunks[c], Want(c), (nuint)chunkWords), "cuMemsetD32");
                    Ok(cuCtxSynchronize(), "sync");
                    for (var c = 0; c < chunks.Count; c++)
                    {
                        Ok(cuMemcpyDtoH(hh.AddrOfPinnedObject(), chunks[c], chunkBytes), "cuMemcpyDtoH");
                        var want = Want(c);
                        var idx = host.AsSpan().IndexOfAnyExcept(want);
                        while (idx >= 0)
                        {
                            if (Interlocked.Increment(ref errors) == 1)
                                firstError = $"chunk {c} word {idx}: read {host[idx]:X8}, wrote {want:X8} (pass {passes})";
                            var next = host.AsSpan(idx + 1).IndexOfAnyExcept(want);
                            idx = next < 0 ? -1 : idx + 1 + next;
                            if (errors > 1_000_000) break;
                        }
                    }
                    passes++;
                }
            }
            finally
            {
                hh.Free();
                foreach (var c in chunks) cuMemFree(c);
            }
            var r = g.Info();
            r["tested_gb"] = Math.Round(chunks.Count * (double)chunkBytes / 1e9, 1);
            r["vram_total_gb"] = Math.Round(total / 1e9, 1);
            r["passes"] = passes;
            r["errors"] = errors;
            r["first_error"] = firstError;
            return r;
        }
    }
}
