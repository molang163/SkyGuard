using System.Diagnostics;
using SkyGuard.Core;
using SkyGuard.Native;

namespace SkyGuard.SelfTest;

/// <summary>
/// End-to-end check of the suspension engine against a process this harness spawns itself.
///
/// Effectiveness is measured as CPU time consumed per unit of wall-clock time. A frozen process
/// accrues no CPU time; a PWM-throttled one should accrue roughly its run fraction. That is a
/// direct, quantitative read on whether the engine does what it claims — no game required, and no
/// elevation, because the target is our own child.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--burn")
        {
            Burn();
            return 0;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("SkyGuard self-test");
        Console.WriteLine(new string('=', 68));

        using var burner = StartBurner();
        try
        {
            Thread.Sleep(700); // let it reach steady state

            double baseline = MeasureCpuFraction(burner, 1.0);
            Console.WriteLine($"baseline CPU               : {baseline * 100,6:0.0}% of one core");
            if (baseline < 0.5)
            {
                Console.WriteLine("FAIL: burner is not saturating a core; the measurement would be meaningless.");
                return 1;
            }

            int failures = 0;
            failures += TestRawSuspend(burner, baseline);
            failures += TestFreezeEffect(burner, baseline);
            failures += TestSlowMotion(burner, baseline, runFraction: 0.25);
            failures += TestSlowMotion(burner, baseline, runFraction: 0.50);
            failures += TestCrashSafety(burner);

            Console.WriteLine(new string('=', 68));
            Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try { ProcessSuspender.ForceResumeByPid(burner.Id); } catch { }
            try { if (!burner.HasExited) burner.Kill(); } catch { }
        }
    }

    // ---------------------------------------------------------------- checks

    private static int TestRawSuspend(Process burner, double baseline)
    {
        using var suspender = ProcessSuspender.Open(burner);
        Console.WriteLine($"kernel dead-man switch     : {(suspender.HasKernelDeadMan ? "available (Win11 state-change object)" : "UNAVAILABLE — falling back to NtSuspendProcess")}");

        suspender.Suspend();
        double frozen = MeasureCpuFraction(burner, 1.0);
        suspender.Resume();
        double after = MeasureCpuFraction(burner, 0.6);

        bool ok = frozen < 0.02 && after > baseline * 0.7;
        Report("ProcessSuspender.Suspend/Resume", ok,
            $"frozen {frozen * 100:0.0}%, resumed {after * 100:0.0}%");
        return ok ? 0 : 1;
    }

    private static int TestFreezeEffect(Process burner, double baseline)
    {
        using var suspender = ProcessSuspender.Open(burner);
        var config = TestConfig();
        config.FreezeMaxSeconds = 1.5;
        using var engine = new EffectEngine(suspender, config);

        engine.Request(EffectKind.Freeze, 0);
        Thread.Sleep(150);
        double during = MeasureCpuFraction(burner, 1.0);

        WaitUntilIdle(engine, TimeSpan.FromSeconds(4));
        double after = MeasureCpuFraction(burner, 0.6);

        bool ok = during < 0.02 && after > baseline * 0.7;
        Report("EffectEngine freeze + auto-release", ok,
            $"during {during * 100:0.0}%, after {after * 100:0.0}%");
        return ok ? 0 : 1;
    }

    private static int TestSlowMotion(Process burner, double baseline, double runFraction)
    {
        using var suspender = ProcessSuspender.Open(burner);
        var config = TestConfig();
        config.SlowMotionRunFraction = runFraction;
        config.SlowMotionMaxSeconds = 4.0;
        config.UseEcoQoS = false; // isolate the PWM loop from the EcoQoS contribution
        using var engine = new EffectEngine(suspender, config);

        engine.Request(EffectKind.SlowMotion, 0);
        Thread.Sleep(250);
        double during = MeasureCpuFraction(burner, 2.0);

        engine.Stop();
        WaitUntilIdle(engine, TimeSpan.FromSeconds(3));
        double after = MeasureCpuFraction(burner, 0.6);

        double achieved = during / baseline;
        // The PWM loop cannot be perfect: the target is that the throttle is in the right
        // neighbourhood and, above all, that the process is fully released afterwards.
        bool ok = achieved > runFraction * 0.5 && achieved < runFraction * 1.6 && after > baseline * 0.7;
        Report($"EffectEngine slow motion @ {runFraction * 100:0}%", ok,
            $"achieved {achieved * 100:0.0}% of baseline, released to {after * 100:0.0}%");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// The property that matters most: if the controlling object goes away while the target is
    /// suspended, the target must come back. On Windows 11 the kernel does this when the
    /// state-change handle closes; the fallback relies on Dispose resuming explicitly.
    /// </summary>
    private static int TestCrashSafety(Process burner)
    {
        var suspender = ProcessSuspender.Open(burner);
        suspender.Suspend();
        double frozen = MeasureCpuFraction(burner, 0.5);

        suspender.Dispose(); // stands in for the app going away

        double after = MeasureCpuFraction(burner, 0.8);
        bool ok = frozen < 0.02 && after > 0.5;
        Report("suspension released on Dispose", ok,
            $"frozen {frozen * 100:0.0}%, after dispose {after * 100:0.0}%");
        return ok ? 0 : 1;
    }

    // ---------------------------------------------------------------- helpers

    private static AppConfig TestConfig() => new()
    {
        // The burner is never the foreground window, so this guard would fire instantly and end
        // every effect before it could be measured. Its correctness is exercised in the app.
        ReleaseWhenGameLosesFocus = false,
        PanicOnEscape = false,
        UseEcoQoS = false,
    };

    private static void WaitUntilIdle(EffectEngine engine, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (engine.ActiveKind != EffectKind.None && DateTime.UtcNow < deadline)
            Thread.Sleep(20);
    }

    /// <summary>CPU seconds consumed per wall-clock second, i.e. 1.0 == one core saturated.</summary>
    private static double MeasureCpuFraction(Process process, double seconds)
    {
        process.Refresh();
        TimeSpan startCpu = process.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        Thread.Sleep((int)(seconds * 1000));
        process.Refresh();
        TimeSpan endCpu = process.TotalProcessorTime;
        sw.Stop();
        return (endCpu - startCpu).TotalSeconds / sw.Elapsed.TotalSeconds;
    }

    private static Process StartBurner()
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--burn");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start burner");
        return process;
    }

    private static void Burn()
    {
        // One saturated thread. Volatile so the JIT cannot optimise the loop away.
        long counter = 0;
        while (true)
        {
            for (int i = 0; i < 1_000_000; i++)
                Interlocked.Increment(ref counter);
        }
    }

    private static void Report(string name, bool ok, string detail)
        => Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name,-38} {detail}");
}
