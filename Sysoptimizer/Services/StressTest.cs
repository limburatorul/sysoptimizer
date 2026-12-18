using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sysoptimizer.Services;

/// <summary>
/// Loads the parts picked: one thread per logical processor taking turns at the CPU (integer), FPU (floating point)
/// and cache work, and a compute shader on the graphics card. Every CPU chunk works out a known answer; a different
/// one means the processor got a sum wrong — unstable (heat, an overclock, too little voltage) — and the test stops.
/// </summary>
public sealed class StressTest : IDisposable
{
    private readonly bool _cpu, _fpu, _cache, _gpu;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Thread> _threads = new();
    private ulong _intAnswer, _cacheAnswer;
    private double _fpuAnswer;
    private volatile string? _failure;

    /// <summary>Why the test stopped itself: a wrong answer.</summary>
    public string? Failure => _failure;
    /// <summary>Why the graphics card's part couldn't run (the rest carries on).</summary>
    public string? GpuError { get; private set; }
    public string? GpuName { get; private set; }

    public StressTest(bool cpu, bool fpu, bool cache, bool gpu) => (_cpu, _fpu, _cache, _gpu) = (cpu, fpu, cache, gpu);

    public void Start()
    {
        // The right answers, worked out once before the load (and the heat) starts.
        _intAnswer = IntChunk(1);
        _fpuAnswer = FpuChunk();
        _cacheAnswer = CacheChunk(new long[CacheLongs], 1);
        if (_cpu || _fpu || _cache)
            for (int i = 0; i < Environment.ProcessorCount; i++)
            {
                var t = new Thread(Work) { IsBackground = true, Name = $"Stress {i}" };
                _threads.Add(t);
                t.Start();
            }
        if (_gpu)
        {
            var t = new Thread(GpuWork) { IsBackground = true, Name = "Stress GPU" };
            _threads.Add(t);
            t.Start();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var t in _threads) t.Join(5000);
        _stop.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);

    private void Work()
    {
        // Idle: the cores are still all ours when nothing else wants them, but everything else comes first. At "below
        // normal" Windows' own services starved behind 24 busy threads, and Sysoptimizer's readings (the network's,
        // through them) came 5-10 s apart.
        SetThreadPriority(GetCurrentThread(), -15 /* THREAD_PRIORITY_IDLE */);
        var buffer = new long[CacheLongs];
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            if (_cpu && IntChunk(1) != _intAnswer) Fail("CPU");
            if (_fpu && FpuChunk() != _fpuAnswer) Fail("FPU");
            if (_cache && CacheChunk(buffer, 1) != _cacheAnswer) Fail("cache");
        }
    }

    private void Fail(string part)
    {
        _failure ??= $"the {part} test got a wrong result — the processor isn't stable under this load (heat, an overclock, or too little voltage)";
        _stop.Cancel();
    }

    // --- The work: each chunk takes a few milliseconds and always gives the same answer ---

    /// <summary>Integer: shifts, xors and multiplies, one long dependent chain.</summary>
    internal static ulong IntChunk(ulong seed)
    {
        ulong x = seed, h = 0;
        for (int i = 0; i < 2_000_000; i++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;
            h = (h + x * 0x9E3779B97F4A7C15) ^ (h >> 29);
        }
        return h;
    }

    /// <summary>Floating point: ten independent chains of fused multiply-adds, enough to keep both FMA units of a core full.</summary>
    internal static double FpuChunk()
    {
        const int Steps = 400_000;
        if (Fma.IsSupported)
        {
            var m = Vector256.Create(0.9999999);
            var c = Vector256.Create(1e-7);
            Vector256<double> a0 = Vector256.Create(1.0), a1 = Vector256.Create(1.1), a2 = Vector256.Create(1.2), a3 = Vector256.Create(1.3), a4 = Vector256.Create(1.4),
                              a5 = Vector256.Create(1.5), a6 = Vector256.Create(1.6), a7 = Vector256.Create(1.7), a8 = Vector256.Create(1.8), a9 = Vector256.Create(1.9);
            for (int i = 0; i < Steps; i++)
            {
                a0 = Fma.MultiplyAdd(a0, m, c); a1 = Fma.MultiplyAdd(a1, m, c); a2 = Fma.MultiplyAdd(a2, m, c); a3 = Fma.MultiplyAdd(a3, m, c); a4 = Fma.MultiplyAdd(a4, m, c);
                a5 = Fma.MultiplyAdd(a5, m, c); a6 = Fma.MultiplyAdd(a6, m, c); a7 = Fma.MultiplyAdd(a7, m, c); a8 = Fma.MultiplyAdd(a8, m, c); a9 = Fma.MultiplyAdd(a9, m, c);
            }
            return Vector256.Sum(a0 + a1 + a2 + a3 + a4 + a5 + a6 + a7 + a8 + a9);
        }
        double b0 = 1.0, b1 = 1.1, b2 = 1.2, b3 = 1.3, b4 = 1.4, b5 = 1.5, b6 = 1.6, b7 = 1.7;
        for (int i = 0; i < Steps; i++)
        {
            b0 = b0 * 0.9999999 + 1e-7; b1 = b1 * 0.9999999 + 1e-7; b2 = b2 * 0.9999999 + 1e-7; b3 = b3 * 0.9999999 + 1e-7;
            b4 = b4 * 0.9999999 + 1e-7; b5 = b5 * 0.9999999 + 1e-7; b6 = b6 * 0.9999999 + 1e-7; b7 = b7 * 0.9999999 + 1e-7;
        }
        return b0 + b1 + b2 + b3 + b4 + b5 + b6 + b7;
    }

    // 256 KB: inside the L2 cache of any recent processor, so the work is reads and writes there, not in memory.
    private const int CacheLongs = 32 * 1024;

    /// <summary>Cache: the buffer filled, then read and rewritten in passes, all of it staying in the core's L2.</summary>
    internal static ulong CacheChunk(long[] buffer, ulong seed)
    {
        ulong x = seed, sum = 0;
        for (int i = 0; i < buffer.Length; i++) { x = x * 6364136223846793005 + 1442695040888963407; buffer[i] = (long)x; }
        for (int pass = 0; pass < 24; pass++)
            for (int i = 0; i < buffer.Length; i++)
            {
                ulong v = (ulong)buffer[i] * 0xD6E8FEB86659FD93 + (ulong)pass;
                buffer[i] = (long)v;
                sum ^= v;
            }
        return sum;
    }

    // --- The graphics card: a compute shader of multiply-adds over a million threads, batch after batch ---

    private const string Shader = """
        RWStructuredBuffer<float> Output : register(u0);
        [numthreads(256, 1, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            float a = 1.0 + id.x * 1e-7, b = a + 0.1, c = a + 0.2, d = a + 0.3, e = a + 0.4, f = a + 0.5, g = a + 0.6, h = a + 0.7;
            [loop] for (uint i = 0; i < 2048; i++)
            {
                a = mad(a, 0.9999, 0.0001); b = mad(b, 0.9999, 0.0001); c = mad(c, 0.9999, 0.0001); d = mad(d, 0.9999, 0.0001);
                e = mad(e, 0.9999, 0.0001); f = mad(f, 0.9999, 0.0001); g = mad(g, 0.9999, 0.0001); h = mad(h, 0.9999, 0.0001);
            }
            Output[id.x] = a + b + c + d + e + f + g + h;
        }
        """;

    private const int GpuThreads = 1 << 20;

    private void GpuWork()
    {
        try
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.None, new[] { FeatureLevel.Level_11_0 }, out ID3D11Device? device, out ID3D11DeviceContext? context).CheckError();
            using (device)
            using (context)
            {
                using (var dxgi = device!.QueryInterface<IDXGIDevice>())
                using (var adapter = dxgi.GetAdapter())
                    GpuName = adapter.Description.Description;
                var code = Compiler.Compile(Shader, "main", "stress.hlsl", "cs_5_0");
                using var shader = device.CreateComputeShader(code.Span);
                using var buffer = device.CreateBuffer(new BufferDescription(GpuThreads * 4, BindFlags.UnorderedAccess, ResourceUsage.Default,
                    CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
                using var view = device.CreateUnorderedAccessView(buffer, new UnorderedAccessViewDescription(buffer, Format.Unknown, 0, GpuThreads));
                using var first = device.CreateQuery(new QueryDescription(QueryType.Event));
                using var second = device.CreateQuery(new QueryDescription(QueryType.Event));
                var marks = new[] { first, second };
                context!.CSSetShader(shader);
                context.CSSetUnorderedAccessView(0, view);

                // Two batches in flight: while one is waited for, the next is already queued, so the card never idles.
                // A batch grows until one takes 40 ms (Windows' 15 ms sleeps then cost nothing) and shrinks past 250 ms;
                // each dispatch stays a millisecond or so, far from the 2 s after which Windows resets a driver that seems stuck.
                int batch = 1;
                var token = _stop.Token;
                var interval = System.Diagnostics.Stopwatch.StartNew();
                for (long n = 0; !token.IsCancellationRequested; n++)
                {
                    for (int i = 0; i < batch; i++) context.Dispatch(GpuThreads / 256, 1, 1);
                    context.End(marks[n % 2]);
                    if (n == 0) continue;
                    while (!context.IsDataAvailable(marks[(n - 1) % 2]) && !token.IsCancellationRequested) Thread.Sleep(1);
                    long ms = interval.ElapsedMilliseconds;
                    interval.Restart();
                    if (ms < 40 && batch < 65536) batch *= 2;
                    else if (ms > 250 && batch > 1) batch /= 2;
                }
                context.CSSetUnorderedAccessView(0, null);
                context.CSSetShader(null);
            }
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or DllNotFoundException or InvalidOperationException)
        {
            GpuError = ex.Message;
        }
    }
}
