using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class NativeCrashLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "octopus-native-crashlog-tests-" + Guid.NewGuid().ToString("N"));

    public NativeCrashLogTests()
    {
        CrashLog.ResetDeduplicationForTests();
        CrashBreadcrumbs.ResetForTests();
    }

    public void Dispose()
    {
        CrashLog.ResetDeduplicationForTests();
        CrashBreadcrumbs.ResetForTests();
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void CrashBreadcrumbs_RecordsSanitizedEntriesAndKeepsLatestWindow()
    {
        for (var i = 0; i < CrashBreadcrumbs.Capacity + 10; i++)
        {
            CrashBreadcrumbs.Record($"evt-{i}", $"line1\nline2\tval={i}");
        }

        var formatted = CrashBreadcrumbs.FormatRecent();
        Assert.DoesNotContain("evt-0:", formatted);
        Assert.DoesNotContain("evt-9:", formatted);
        Assert.Contains("evt-10: line1 line2 val=10", formatted);
        Assert.Contains($"evt-{CrashBreadcrumbs.Capacity + 9}: line1 line2 val={CrashBreadcrumbs.Capacity + 9}", formatted);
    }

    [Fact]
    public void CrashLog_IncludesRecentBreadcrumbsInManagedReport()
    {
        CrashBreadcrumbs.Record("window:state", "Minimized");
        CrashBreadcrumbs.Record("skia:purge-resource-cache:begin");

        var path = CrashLog.WriteCrash("Main", new InvalidOperationException("boom"), isTerminating: true, directory: _dir);

        Assert.NotNull(path);
        var content = File.ReadAllText(path);
        Assert.Contains("Recent Breadcrumbs:", content);
        Assert.Contains("window:state: Minimized", content);
        Assert.Contains("skia:purge-resource-cache:begin", content);
    }

    [Fact]
    public void IsFatalVectoredException_OnlyInterceptsNonRecoverableNativeFaults()
    {
        // Fatal native faults that bypass managed handlers must be intercepted in first-chance VEH.
        Assert.True(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusHeapCorruption));
        Assert.True(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusStackOverflow));
        Assert.True(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusStackBufferOverrun));
        Assert.True(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusInvalidCRuntimeParameter));
        Assert.True(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusFailFastException));

        // Faults used by NativeAOT for managed exceptions (NullReferenceException / DivideByZeroException) or debugging
        // MUST NOT be intercepted at first-chance VEH; unhandled native AVs fall through to SetUnhandledExceptionFilter.
        Assert.False(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusAccessViolation));
        Assert.False(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusIntegerDivideByZero));
        Assert.False(WindowsNativeCrashLog.IsFatalVectoredException(WindowsNativeCrashLog.StatusClrException));
        Assert.False(WindowsNativeCrashLog.IsFatalVectoredException(0x80000003u)); // STATUS_BREAKPOINT
        Assert.False(WindowsNativeCrashLog.IsFatalVectoredException(0x406D1388u)); // SetThreadName
    }

    [Fact]
    public void WindowsNativeStructs_MatchWin64AbiLayout()
    {
        if (!Environment.Is64BitProcess)
        {
            return;
        }

        var layout = WindowsNativeCrashLog.GetAbiLayoutForTests();
        // Win64 EXCEPTION_RECORD (<winnt.h>)
        Assert.Equal(152, layout.ExceptionRecordSize);
        Assert.Equal(16, layout.AddressOffset);
        Assert.Equal(24, layout.NumParamsOffset);
        Assert.Equal(32, layout.Param0Offset);

        // Win64 MINIDUMP_EXCEPTION_INFORMATION (<minidumpapiset.h>, Pack = 4)
        Assert.Equal(16, layout.MiniDumpInfoSize);
        Assert.Equal(4, layout.DumpExceptionPtrOffset);
        Assert.Equal(12, layout.DumpClientPtrsOffset);
    }

    [Fact]
    public void FormatPhase1_IncludesHeapCorruptionDetailsBreadcrumbsAndRawFrames()
    {
        CrashBreadcrumbs.Record("tab:close:begin", "TerminalTabView");
        CrashBreadcrumbs.Record("skia:purge-resource-cache:begin");

        var text = WindowsNativeCrashLog.FormatPhase1ForTests(
            source: "VectoredExceptionHandler",
            uptimeMs: 42_500,
            threadId: 0x117C,
            exceptionCode: WindowsNativeCrashLog.StatusHeapCorruption,
            exceptionFlags: 1,
            exceptionAddress: unchecked((nint)0x00007FF81234F489L),
            parameters: [unchecked((nuint)0x00007FF812390000UL)],
            frames: [unchecked((nint)0x00007FF81234F489L), unchecked((nint)0x00007FF600123456L)]);

        Assert.Contains("Source: VectoredExceptionHandler", text);
        Assert.Contains("UptimeMs: 42500", text);
        Assert.Contains("NativeThreadId: 4476", text);
        Assert.Contains("ExceptionCode: 0xC0000374 (STATUS_HEAP_CORRUPTION)", text);
        Assert.Contains("ExceptionFlags: 0x00000001", text);
        Assert.Contains("ExceptionAddress: 0x00007FF81234F489", text);
        Assert.Contains("ExceptionParameters (1): 0x00007FF812390000", text);
        Assert.Contains("tab:close:begin: TerminalTabView", text);
        Assert.Contains("skia:purge-resource-cache:begin", text);
        Assert.Contains("Raw Stack Backtrace (2 frames):", text);
        Assert.Contains("#00 0x00007FF81234F489", text);
        Assert.Contains("#01 0x00007FF600123456", text);
    }

    [Fact]
    public void FormatResolvedFrame_FormatsModuleOffsetAndUnicodePaths()
    {
        var resolved = WindowsNativeCrashLog.FormatResolvedFrameForTests(
            label: "FaultAddress",
            index: -1,
            address: unchecked((nint)0x00007FF81234F489L),
            moduleBase: unchecked((nint)0x00007FF812250000L),
            modulePath: @"C:\WINDOWS\SYSTEM32\ntdll.dll");

        Assert.Contains("FaultAddress 0x00007FF81234F489 ntdll.dll+0x00000000000FF489 (C:\\WINDOWS\\SYSTEM32\\ntdll.dll)", resolved);

        var unicodePath = WindowsNativeCrashLog.FormatResolvedFrameForTests(
            label: null,
            index: 3,
            address: unchecked((nint)0x00007FF600001234L),
            moduleBase: unchecked((nint)0x00007FF600000000L),
            modulePath: @"D:\软件\Octopus\Octopus.exe");

        Assert.Contains(@"#03 0x00007FF600001234 Octopus.exe+0x0000000000001234 (D:\软件\Octopus\Octopus.exe)", unicodePath);

        var unknown = WindowsNativeCrashLog.FormatResolvedFrameForTests(
            label: null,
            index: 7,
            address: unchecked((nint)0x0000000000001234L),
            moduleBase: 0,
            modulePath: null);

        Assert.Contains("#07 0x0000000000001234 <unknown module>", unknown);
    }

    [Fact]
    public void PruneOldFiles_KeepsOnlyNewestMatchingFiles()
    {
        Directory.CreateDirectory(_dir);
        for (var i = 0; i < 8; i++)
        {
            File.WriteAllText(Path.Combine(_dir, $"native-crash-20261201-00000{i}-100.dmp"), "dmp");
        }

        WindowsNativeCrashLog.PruneOldFiles(_dir, "native-crash-*.dmp", maxFiles: 5);

        var remaining = Directory.GetFiles(_dir, "native-crash-*.dmp");
        Assert.Equal(5, remaining.Length);
        Array.Sort(remaining, StringComparer.Ordinal);
        Assert.EndsWith("native-crash-20261201-000003-100.dmp", remaining[0]);
        Assert.EndsWith("native-crash-20261201-000007-100.dmp", remaining[^1]);
    }
}
