using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Octopus.App.Services;

/// <summary>
/// Captures Windows native crashes that bypass .NET managed exception handlers (such as <c>0xC0000374</c>
/// <c>STATUS_HEAP_CORRUPTION</c> in <c>ntdll.dll</c>, stack overflows, fail-fast faults, and unhandled native
/// access violations) into <c>&lt;logs&gt;/native-crash-*.log</c> and a compact <c>.dmp</c> minidump.
/// </summary>
/// <remarks>
/// All buffers, paths, static header bytes, and the <c>dbghelp.dll!MiniDumpWriteDump</c> export are prepared at
/// startup. Inside the crash callbacks no managed or native heap allocation is performed, so the report still flushes
/// safely even when the Windows process heap is already corrupted.
/// </remarks>
internal static unsafe partial class WindowsNativeCrashLog
{
    internal const uint StatusAccessViolation = 0xC0000005;
    internal const uint StatusInPageError = 0xC0000006;
    internal const uint StatusIllegalInstruction = 0xC000001D;
    internal const uint StatusArrayBoundsExceeded = 0xC000008C;
    internal const uint StatusIntegerDivideByZero = 0xC0000094;
    internal const uint StatusPrivilegedInstruction = 0xC0000096;
    internal const uint StatusStackOverflow = 0xC00000FD;
    internal const uint StatusHeapCorruption = 0xC0000374;
    internal const uint StatusStackBufferOverrun = 0xC0000409;
    internal const uint StatusInvalidCRuntimeParameter = 0xC0000417;
    internal const uint StatusFailFastException = 0xC0000602;
    internal const uint StatusClrException = 0xE0434352;
    internal const uint StatusMsvcCppException = 0xE06D7363;

    private const int ExceptionContinueSearch = 0;
    private const int MaxNativeCrashLogs = 20;
    private const int MaxNativeCrashDumps = 5;
    private const int MaxStackFrames = 64;
    private const int WriteBufferBytes = 32 * 1024;
    private const int MaxModulePathChars = 520;

    private const uint GenericWrite = 0x40000000;
    private const uint FileAppendData = 0x00000004;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint CreateAlways = 2;
    private const uint OpenAlways = 4;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint GetModuleHandleExFlagUnchangedRefCount = 0x00000002;
    private const uint GetModuleHandleExFlagFromAddress = 0x00000004;

    // MiniDumpNormal | MiniDumpWithUnloadedModules | MiniDumpWithIndirectlyReferencedMemory | MiniDumpWithThreadInfo
    private const uint CompactMiniDumpType = 0x00000020 | 0x00000040 | 0x00001000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExceptionPointers
    {
        public ExceptionRecord* ExceptionRecord;
        public nint ContextRecord;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExceptionRecord
    {
        public uint ExceptionCode;
        public uint ExceptionFlags;
        public ExceptionRecord* NextRecord;
        public nint ExceptionAddress;
        public uint NumberParameters;
        public nuint Param0;
        public nuint Param1;
        public nuint Param2;
        public nuint Param3;
        public nuint Param4;
        public nuint Param5;
        public nuint Param6;
        public nuint Param7;
        public nuint Param8;
        public nuint Param9;
        public nuint Param10;
        public nuint Param11;
        public nuint Param12;
        public nuint Param13;
        public nuint Param14;
    }

    // <minidumpapiset.h> declares MINIDUMP_EXCEPTION_INFORMATION under #include <pshpack4.h>.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct MiniDumpExceptionInformation
    {
        public uint ThreadId;
        public ExceptionPointers* ExceptionPointers;
        public int ClientPointers;
    }

    private static int s_installed;
    private static int s_crashed;
    private static ulong s_startTickMs;

    private static char* s_logPathW;
    private static byte* s_logPathUtf8;
    private static int s_logPathUtf8Len;

    private static char* s_dumpPathW;
    private static byte* s_dumpPathUtf8;
    private static int s_dumpPathUtf8Len;

    private static char* s_startupTracePathW;

    private static byte* s_headerUtf8;
    private static int s_headerUtf8Len;

    private static byte* s_writeBuffer;
    private static nint* s_frames;
    private static char* s_modulePathW;

    private static delegate* unmanaged[Stdcall]<ExceptionPointers*, int> s_previousFilter;
    private static delegate* unmanaged[Stdcall]<nint, uint, nint, uint, MiniDumpExceptionInformation*, nint, nint, int> s_miniDumpWriteDump;

    /// <summary>
    /// Installs Windows native crash handlers (VEH for fatal non-managed faults + top-level UEF for unhandled native
    /// faults). Returns a short status string for <see cref="StartupTrace"/>, or null outside Windows / if already installed.
    /// </summary>
    public static string? Install(string directory, string? startupTracePath, string appVersion)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(directory);
            PruneOldFiles(directory, "native-crash-*.log", MaxNativeCrashLogs);
            PruneOldFiles(directory, "native-crash-*.dmp", MaxNativeCrashDumps);

            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var pid = Environment.ProcessId;
            var logPath = Path.Combine(directory, $"native-crash-{stamp}-{pid}.log");
            var dumpPath = Path.Combine(directory, $"native-crash-{stamp}-{pid}.dmp");

            s_startTickMs = GetTickCount64();
            s_logPathW = AllocUtf16NullTerminated(logPath);
            s_logPathUtf8 = AllocUtf8(logPath, out s_logPathUtf8Len);
            s_dumpPathW = AllocUtf16NullTerminated(dumpPath);
            s_dumpPathUtf8 = AllocUtf8(dumpPath, out s_dumpPathUtf8Len);

            if (!string.IsNullOrWhiteSpace(startupTracePath))
            {
                s_startupTracePathW = AllocUtf16NullTerminated(startupTracePath);
            }

            var header = BuildStaticHeader(appVersion, pid);
            s_headerUtf8 = AllocUtf8(header, out s_headerUtf8Len);

            s_writeBuffer = (byte*)NativeMemory.AllocZeroed(WriteBufferBytes);
            s_frames = (nint*)NativeMemory.AllocZeroed(MaxStackFrames, (nuint)sizeof(nint));
            s_modulePathW = (char*)NativeMemory.AllocZeroed(MaxModulePathChars, sizeof(char));

            var hasMiniDump = false;
            if (NativeLibrary.TryLoad("dbghelp.dll", typeof(WindowsNativeCrashLog).Assembly, DllImportSearchPath.System32, out var dbghelp)
                && NativeLibrary.TryGetExport(dbghelp, "MiniDumpWriteDump", out var dumpExport)
                && dumpExport != IntPtr.Zero)
            {
                s_miniDumpWriteDump = (delegate* unmanaged[Stdcall]<nint, uint, nint, uint, MiniDumpExceptionInformation*, nint, nint, int>)dumpExport;
                hasMiniDump = true;
            }

            // Register LAST (first = 0). OnVectoredException is [UnmanagedCallersOnly]: NativeAOT checks on entry that the
            // thread is in preemptive mode and fail-fasts ("Invalid Program: attempted to call a UnmanagedCallersOnly method
            // from managed code") otherwise — before the IsFatalVectoredException filter can run. A hardware fault in managed
            // code (a NullReferenceException caught by the app) is raised in cooperative mode, so a handler ahead of the
            // runtime's own VEH turned every caught NRE into a process kill. Behind it, the runtime translates managed faults
            // first and only faults raised in native code (preemptive mode) reach this handler.
            var veh = AddVectoredExceptionHandler(0, &OnVectoredException);
            s_previousFilter = SetUnhandledExceptionFilter(&OnUnhandledException);

            return $"veh={(veh != 0 ? "ok" : "fail")} uef=ok minidump={(hasMiniDump ? "ok" : "unavailable")}";
        }
        catch (Exception ex)
        {
            return $"install-error:{ex.GetType().Name}";
        }
    }

    /// <summary>
    /// Exceptions intercepted by the last-registered VEH (<c>first = 0</c>, behind the runtime's handler): strictly fatal non-managed Windows faults that
    /// .NET / NativeAOT never catches as recoverable managed exceptions (e.g., <c>0xC0000374</c> heap corruption).
    /// Hardware faults that NativeAOT translates into managed exceptions (<c>0xC0000005</c> NullReferenceException,
    /// <c>0xC0000094</c> DivideByZeroException) are intentionally left to <see cref="OnUnhandledException"/>.
    /// </summary>
    internal static bool IsFatalVectoredException(uint code) => code is
        StatusHeapCorruption
        or StatusStackOverflow
        or StatusStackBufferOverrun
        or StatusInvalidCRuntimeParameter
        or StatusFailFastException;

    internal static ReadOnlySpan<byte> DescribeExceptionCodeUtf8(uint code) => code switch
    {
        StatusHeapCorruption => "STATUS_HEAP_CORRUPTION"u8,
        StatusAccessViolation => "STATUS_ACCESS_VIOLATION"u8,
        StatusStackOverflow => "STATUS_STACK_OVERFLOW"u8,
        StatusStackBufferOverrun => "STATUS_STACK_BUFFER_OVERRUN"u8,
        StatusInvalidCRuntimeParameter => "STATUS_INVALID_CRUNTIME_PARAMETER"u8,
        StatusFailFastException => "STATUS_FAIL_FAST_EXCEPTION"u8,
        StatusIllegalInstruction => "STATUS_ILLEGAL_INSTRUCTION"u8,
        StatusInPageError => "STATUS_IN_PAGE_ERROR"u8,
        StatusIntegerDivideByZero => "STATUS_INTEGER_DIVIDE_BY_ZERO"u8,
        StatusPrivilegedInstruction => "STATUS_PRIVILEGED_INSTRUCTION"u8,
        StatusArrayBoundsExceeded => "STATUS_ARRAY_BOUNDS_EXCEEDED"u8,
        StatusClrException => "CLR_MANAGED_EXCEPTION"u8,
        StatusMsvcCppException => "MSVC_CPP_EXCEPTION"u8,
        _ => "UNKNOWN_NATIVE_EXCEPTION"u8,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnVectoredException(ExceptionPointers* exceptionInfo)
    {
        if (exceptionInfo is null || exceptionInfo->ExceptionRecord is null)
        {
            return ExceptionContinueSearch;
        }

        var code = exceptionInfo->ExceptionRecord->ExceptionCode;
        if (!IsFatalVectoredException(code))
        {
            return ExceptionContinueSearch;
        }

        if (Interlocked.Exchange(ref s_crashed, 1) == 0)
        {
            HandleNativeCrash("VectoredExceptionHandler"u8, exceptionInfo);
        }

        return ExceptionContinueSearch;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnUnhandledException(ExceptionPointers* exceptionInfo)
    {
        if (exceptionInfo is not null && exceptionInfo->ExceptionRecord is not null)
        {
            var code = exceptionInfo->ExceptionRecord->ExceptionCode;
            var skipRedundantManaged = code == StatusClrException && CrashLog.HasWrittenTerminatingCrash;
            if (!skipRedundantManaged && Interlocked.Exchange(ref s_crashed, 1) == 0)
            {
                HandleNativeCrash("UnhandledExceptionFilter"u8, exceptionInfo);
            }
        }

        var previous = s_previousFilter;
        return previous != null ? previous(exceptionInfo) : ExceptionContinueSearch;
    }

    private static void HandleNativeCrash(ReadOnlySpan<byte> source, ExceptionPointers* exceptionInfo)
    {
        if (s_logPathW is null || s_writeBuffer is null)
        {
            return;
        }

        var hFile = CreateFileW(
            s_logPathW,
            GenericWrite,
            FileShareRead,
            0,
            CreateAlways,
            FileAttributeNormal,
            0);
        if (hFile == 0 || hFile == -1)
        {
            return;
        }

        try
        {
            var record = exceptionInfo->ExceptionRecord;
            var code = record->ExceptionCode;
            var threadId = GetCurrentThreadId();
            var nowTick = GetTickCount64();
            var uptimeMs = nowTick >= s_startTickMs ? nowTick - s_startTickMs : 0UL;

            var capturedFrames = 0;
            if (s_frames is not null)
            {
                capturedFrames = RtlCaptureStackBackTrace(0, MaxStackFrames, s_frames, null);
                if (capturedFrames > MaxStackFrames) capturedFrames = MaxStackFrames;
            }

            // Phase 1: Pure unmanaged formatting + immediate flush (zero locks, zero heap allocations).
            var pos = 0;
            if (s_headerUtf8 is not null && s_headerUtf8Len > 0)
            {
                AppendRaw(s_writeBuffer, WriteBufferBytes, ref pos, s_headerUtf8, s_headerUtf8Len);
            }

            FormatPhase1Body(
                s_writeBuffer,
                WriteBufferBytes,
                ref pos,
                source,
                uptimeMs,
                threadId,
                record,
                s_frames,
                capturedFrames);
            WriteAndFlush(hFile, s_writeBuffer, pos);

            // Also append a one-line marker into startup-*.log so checking the startup trace points directly here.
            AppendMarkerToStartupTrace(source, code, record->ExceptionAddress, threadId);

            // Phase 2: Best-effort module + offset resolution (flushed line-by-line).
            pos = 0;
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "\r\nResolved Modules:\r\n"u8);
            WriteAndFlush(hFile, s_writeBuffer, pos);

            WriteResolvedAddress(hFile, "FaultAddress"u8, -1, record->ExceptionAddress);
            for (var i = 0; i < capturedFrames; i++)
            {
                WriteResolvedAddress(hFile, default, i, s_frames[i]);
            }

            // Phase 3: Best-effort compact minidump (skip on stack overflow where stack space is nearly exhausted).
            if (s_miniDumpWriteDump != null && s_dumpPathW is not null && code != StatusStackOverflow)
            {
                WriteBestEffortMiniDump(hFile, threadId, exceptionInfo);
            }
        }
        finally
        {
            _ = FlushFileBuffers(hFile);
            _ = CloseHandle(hFile);
        }
    }

    internal static void FormatPhase1Body(
        byte* dest,
        int capacity,
        ref int pos,
        ReadOnlySpan<byte> source,
        ulong uptimeMs,
        uint threadId,
        ExceptionRecord* record,
        nint* frames,
        int frameCount)
    {
        AppendBytes(dest, capacity, ref pos, "Source: "u8);
        AppendBytes(dest, capacity, ref pos, source);
        AppendBytes(dest, capacity, ref pos, "\r\nUptimeMs: "u8);
        AppendUInt64(dest, capacity, ref pos, uptimeMs);
        AppendBytes(dest, capacity, ref pos, "\r\nNativeThreadId: "u8);
        AppendUInt64(dest, capacity, ref pos, threadId);

        AppendBytes(dest, capacity, ref pos, "\r\nExceptionCode: 0x"u8);
        AppendHex32(dest, capacity, ref pos, record->ExceptionCode);
        AppendBytes(dest, capacity, ref pos, " ("u8);
        AppendBytes(dest, capacity, ref pos, DescribeExceptionCodeUtf8(record->ExceptionCode));
        AppendBytes(dest, capacity, ref pos, ")\r\nExceptionFlags: 0x"u8);
        AppendHex32(dest, capacity, ref pos, record->ExceptionFlags);
        AppendBytes(dest, capacity, ref pos, "\r\nExceptionAddress: 0x"u8);
        AppendHexPtr(dest, capacity, ref pos, (nuint)record->ExceptionAddress);

        var paramCount = record->NumberParameters;
        if (paramCount > 15) paramCount = 15;
        AppendBytes(dest, capacity, ref pos, "\r\nExceptionParameters ("u8);
        AppendUInt64(dest, capacity, ref pos, paramCount);
        AppendBytes(dest, capacity, ref pos, "):"u8);
        if (paramCount == 0)
        {
            AppendBytes(dest, capacity, ref pos, " (none)"u8);
        }
        else
        {
            var paramPtr = &record->Param0;
            for (var i = 0; i < (int)paramCount; i++)
            {
                AppendBytes(dest, capacity, ref pos, " 0x"u8);
                AppendHexPtr(dest, capacity, ref pos, paramPtr[i]);
            }
        }

        AppendBytes(dest, capacity, ref pos, "\r\n\r\nRecent Breadcrumbs:\r\n"u8);
        CrashBreadcrumbs.AppendRecentUnmanaged(dest, capacity, ref pos);

        AppendBytes(dest, capacity, ref pos, "\r\nRaw Stack Backtrace ("u8);
        AppendUInt64(dest, capacity, ref pos, (ulong)Math.Max(0, frameCount));
        AppendBytes(dest, capacity, ref pos, " frames):\r\n"u8);
        if (frames is null || frameCount <= 0)
        {
            AppendBytes(dest, capacity, ref pos, "  (unavailable)\r\n"u8);
        }
        else
        {
            for (var i = 0; i < frameCount; i++)
            {
                AppendBytes(dest, capacity, ref pos, "  #"u8);
                AppendDec2(dest, capacity, ref pos, i);
                AppendBytes(dest, capacity, ref pos, " 0x"u8);
                AppendHexPtr(dest, capacity, ref pos, (nuint)frames[i]);
                AppendBytes(dest, capacity, ref pos, "\r\n"u8);
            }
        }
    }

    internal static void FormatResolvedFrame(
        byte* dest,
        int capacity,
        ref int pos,
        ReadOnlySpan<byte> label,
        int index,
        nint address,
        nint moduleBase,
        char* modulePathW,
        int modulePathChars)
    {
        AppendBytes(dest, capacity, ref pos, "  "u8);
        if (label.Length > 0)
        {
            AppendBytes(dest, capacity, ref pos, label);
        }
        else
        {
            AppendBytes(dest, capacity, ref pos, "#"u8);
            AppendDec2(dest, capacity, ref pos, index);
        }
        AppendBytes(dest, capacity, ref pos, " 0x"u8);
        AppendHexPtr(dest, capacity, ref pos, (nuint)address);

        if (moduleBase != 0 && modulePathW is not null && modulePathChars > 0)
        {
            var baseStart = 0;
            for (var i = 0; i < modulePathChars; i++)
            {
                if (modulePathW[i] is '\\' or '/')
                {
                    baseStart = i + 1;
                }
            }

            AppendBytes(dest, capacity, ref pos, " "u8);
            AppendUtf16AsUtf8(dest, capacity, ref pos, modulePathW + baseStart, modulePathChars - baseStart);
            AppendBytes(dest, capacity, ref pos, "+0x"u8);
            var offset = (nuint)address >= (nuint)moduleBase ? (nuint)address - (nuint)moduleBase : 0;
            AppendHexPtr(dest, capacity, ref pos, offset);
            AppendBytes(dest, capacity, ref pos, " ("u8);
            AppendUtf16AsUtf8(dest, capacity, ref pos, modulePathW, modulePathChars);
            AppendBytes(dest, capacity, ref pos, ")"u8);
        }
        else
        {
            AppendBytes(dest, capacity, ref pos, " <unknown module>"u8);
        }

        AppendBytes(dest, capacity, ref pos, "\r\n"u8);
    }

    private static void WriteResolvedAddress(nint hFile, ReadOnlySpan<byte> label, int index, nint address)
    {
        if (s_writeBuffer is null || s_modulePathW is null)
        {
            return;
        }

        nint hMod = 0;
        var pathLen = 0;
        if (address != 0
            && GetModuleHandleExW(GetModuleHandleExFlagFromAddress | GetModuleHandleExFlagUnchangedRefCount, address, &hMod) != 0
            && hMod != 0)
        {
            pathLen = (int)GetModuleFileNameW(hMod, s_modulePathW, MaxModulePathChars - 1);
            if (pathLen < 0) pathLen = 0;
            if (pathLen >= MaxModulePathChars) pathLen = MaxModulePathChars - 1;
        }

        var pos = 0;
        FormatResolvedFrame(s_writeBuffer, WriteBufferBytes, ref pos, label, index, address, hMod, s_modulePathW, pathLen);
        WriteAndFlush(hFile, s_writeBuffer, pos);
    }

    private static void WriteBestEffortMiniDump(nint logHandle, uint threadId, ExceptionPointers* exceptionInfo)
    {
        var dumpHandle = CreateFileW(
            s_dumpPathW,
            GenericWrite,
            FileShareRead,
            0,
            CreateAlways,
            FileAttributeNormal,
            0);

        var pos = 0;
        AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "\r\nMiniDump: "u8);
        if (dumpHandle == 0 || dumpHandle == -1)
        {
            var err = (uint)Marshal.GetLastPInvokeError();
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "create-failed (win32=0x"u8);
            AppendHex32(s_writeBuffer, WriteBufferBytes, ref pos, err);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, ")\r\n"u8);
            WriteAndFlush(logHandle, s_writeBuffer, pos);
            return;
        }

        var ok = false;
        uint dumpError = 0;
        try
        {
            var mei = new MiniDumpExceptionInformation
            {
                ThreadId = threadId,
                ExceptionPointers = exceptionInfo,
                ClientPointers = 0,
            };
            ok = s_miniDumpWriteDump(
                GetCurrentProcess(),
                GetCurrentProcessId(),
                dumpHandle,
                CompactMiniDumpType,
                &mei,
                0,
                0) != 0;
            if (!ok)
            {
                dumpError = GetLastError();
            }
            _ = FlushFileBuffers(dumpHandle);
        }
        finally
        {
            _ = CloseHandle(dumpHandle);
        }

        if (ok)
        {
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "written -> "u8);
            if (s_dumpPathUtf8 is not null && s_dumpPathUtf8Len > 0)
            {
                AppendRaw(s_writeBuffer, WriteBufferBytes, ref pos, s_dumpPathUtf8, s_dumpPathUtf8Len);
            }
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "\r\n"u8);
        }
        else
        {
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "write-failed (win32=0x"u8);
            AppendHex32(s_writeBuffer, WriteBufferBytes, ref pos, dumpError);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, ")\r\n"u8);
        }

        WriteAndFlush(logHandle, s_writeBuffer, pos);
    }

    private static void AppendMarkerToStartupTrace(ReadOnlySpan<byte> source, uint code, nint address, uint threadId)
    {
        if (s_startupTracePathW is null || s_writeBuffer is null)
        {
            return;
        }

        var hTrace = CreateFileW(
            s_startupTracePathW,
            FileAppendData,
            FileShareRead | FileShareWrite,
            0,
            OpenAlways,
            FileAttributeNormal,
            0);
        if (hTrace == 0 || hTrace == -1)
        {
            return;
        }

        try
        {
            var pos = 0;
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "[native-crash] source="u8);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, source);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, " code=0x"u8);
            AppendHex32(s_writeBuffer, WriteBufferBytes, ref pos, code);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, " ("u8);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, DescribeExceptionCodeUtf8(code));
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, ") addr=0x"u8);
            AppendHexPtr(s_writeBuffer, WriteBufferBytes, ref pos, (nuint)address);
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, " tid="u8);
            AppendUInt64(s_writeBuffer, WriteBufferBytes, ref pos, threadId);
            if (s_logPathUtf8 is not null && s_logPathUtf8Len > 0)
            {
                AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, " report="u8);
                AppendRaw(s_writeBuffer, WriteBufferBytes, ref pos, s_logPathUtf8, s_logPathUtf8Len);
            }
            AppendBytes(s_writeBuffer, WriteBufferBytes, ref pos, "\r\n"u8);
            WriteAndFlush(hTrace, s_writeBuffer, pos);
        }
        finally
        {
            _ = CloseHandle(hTrace);
        }
    }

    private static void WriteAndFlush(nint hFile, byte* buffer, int length)
    {
        var offset = 0;
        while (offset < length)
        {
            uint written = 0;
            if (WriteFile(hFile, buffer + offset, (uint)(length - offset), &written, 0) == 0 || written == 0)
            {
                break;
            }
            offset += (int)written;
        }
        _ = FlushFileBuffers(hFile);
    }

    private static string BuildStaticHeader(string appVersion, int pid)
    {
        var sb = new StringBuilder(512);
        sb.Append("Octopus Native Crash Report\r\n");
        sb.Append("Version: ").Append(appVersion).Append("\r\n");
        sb.Append("PID: ").Append(pid.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("ProcessPath: ").Append(Environment.ProcessPath ?? "<unknown>").Append("\r\n");
        sb.Append("OS: ").Append(RuntimeInformation.OSDescription)
          .Append(" (").Append(RuntimeInformation.ProcessArchitecture).Append(")\r\n");
        sb.Append("Runtime: ").Append(RuntimeInformation.FrameworkDescription).Append("\r\n");
        return sb.ToString();
    }

    private static char* AllocUtf16NullTerminated(string text)
    {
        var ptr = (char*)NativeMemory.AllocZeroed((nuint)(text.Length + 1), sizeof(char));
        text.AsSpan().CopyTo(new Span<char>(ptr, text.Length));
        ptr[text.Length] = '\0';
        return ptr;
    }

    private static byte* AllocUtf8(string text, out int length)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        var ptr = (byte*)NativeMemory.AllocZeroed((nuint)(byteCount + 1));
        length = Encoding.UTF8.GetBytes(text.AsSpan(), new Span<byte>(ptr, byteCount));
        ptr[length] = 0;
        return ptr;
    }

    internal static (int ExceptionRecordSize, int AddressOffset, int NumParamsOffset, int Param0Offset, int MiniDumpInfoSize, int DumpExceptionPtrOffset, int DumpClientPtrsOffset) GetAbiLayoutForTests()
    {
        ExceptionRecord record = default;
        MiniDumpExceptionInformation mei = default;
        var recBase = (byte*)&record;
        var meiBase = (byte*)&mei;
        return (
            sizeof(ExceptionRecord),
            (int)((byte*)&record.ExceptionAddress - recBase),
            (int)((byte*)&record.NumberParameters - recBase),
            (int)((byte*)&record.Param0 - recBase),
            sizeof(MiniDumpExceptionInformation),
            (int)((byte*)&mei.ExceptionPointers - meiBase),
            (int)((byte*)&mei.ClientPointers - meiBase));
    }

    internal static string FormatPhase1ForTests(
        string source,
        ulong uptimeMs,
        uint threadId,
        uint exceptionCode,
        uint exceptionFlags,
        nint exceptionAddress,
        nuint[] parameters,
        nint[] frames)
    {
        var record = new ExceptionRecord
        {
            ExceptionCode = exceptionCode,
            ExceptionFlags = exceptionFlags,
            ExceptionAddress = exceptionAddress,
            NumberParameters = (uint)Math.Min(parameters.Length, 15),
        };
        var paramPtr = &record.Param0;
        for (var i = 0; i < (int)record.NumberParameters; i++)
        {
            paramPtr[i] = parameters[i];
        }

        var sourceBytes = Encoding.UTF8.GetBytes(source);
        var buffer = new byte[WriteBufferBytes];
        var pos = 0;
        fixed (byte* dest = buffer)
        fixed (nint* framesPtr = frames)
        {
            FormatPhase1Body(dest, buffer.Length, ref pos, sourceBytes, uptimeMs, threadId, &record, framesPtr, frames.Length);
        }
        return Encoding.UTF8.GetString(buffer, 0, pos);
    }

    internal static string FormatResolvedFrameForTests(string? label, int index, nint address, nint moduleBase, string? modulePath)
    {
        var buffer = new byte[4096];
        var pos = 0;
        var labelBytes = string.IsNullOrEmpty(label) ? [] : Encoding.UTF8.GetBytes(label);
        fixed (byte* dest = buffer)
        fixed (char* pathPtr = modulePath)
        {
            FormatResolvedFrame(dest, buffer.Length, ref pos, labelBytes, index, address, moduleBase, pathPtr, modulePath?.Length ?? 0);
        }
        return Encoding.UTF8.GetString(buffer, 0, pos);
    }

    internal static void PruneOldFiles(string directory, string searchPattern, int maxFiles)
    {
        try
        {
            var files = Directory.GetFiles(directory, searchPattern);
            if (files.Length <= maxFiles) return;
            Array.Sort(files, StringComparer.Ordinal);
            var excess = files.Length - maxFiles;
            for (var i = 0; i < excess; i++)
            {
                try { File.Delete(files[i]); }
                catch { }
            }
        }
        catch { }
    }

    private static void AppendBytes(byte* dest, int capacity, ref int pos, ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length && pos < capacity; i++)
        {
            dest[pos++] = bytes[i];
        }
    }

    private static void AppendRaw(byte* dest, int capacity, ref int pos, byte* src, int length)
    {
        for (var i = 0; i < length && pos < capacity; i++)
        {
            dest[pos++] = src[i];
        }
    }

    private static void AppendUInt64(byte* dest, int capacity, ref int pos, ulong value)
    {
        if (pos >= capacity) return;
        if (value == 0)
        {
            dest[pos++] = (byte)'0';
            return;
        }
        var digits = stackalloc byte[20];
        var count = 0;
        while (value > 0 && count < 20)
        {
            digits[count++] = (byte)('0' + (value % 10));
            value /= 10;
        }
        while (count > 0 && pos < capacity)
        {
            dest[pos++] = digits[--count];
        }
    }

    private static void AppendDec2(byte* dest, int capacity, ref int pos, int value)
    {
        if (value < 0) value = 0;
        if (value < 10 && pos < capacity)
        {
            dest[pos++] = (byte)'0';
        }
        AppendUInt64(dest, capacity, ref pos, (ulong)value);
    }

    private static void AppendHex32(byte* dest, int capacity, ref int pos, uint value)
    {
        var hex = "0123456789ABCDEF"u8;
        for (var shift = 28; shift >= 0 && pos < capacity; shift -= 4)
        {
            dest[pos++] = hex[(int)((value >> shift) & 0xF)];
        }
    }

    private static void AppendHexPtr(byte* dest, int capacity, ref int pos, nuint value)
    {
        var hex = "0123456789ABCDEF"u8;
        var nibbles = sizeof(nuint) * 2;
        for (var shift = (nibbles - 1) * 4; shift >= 0 && pos < capacity; shift -= 4)
        {
            dest[pos++] = hex[(int)((value >> shift) & 0xF)];
        }
    }

    private static void AppendUtf16AsUtf8(byte* dest, int capacity, ref int pos, char* src, int charCount)
    {
        for (var i = 0; i < charCount && pos < capacity; i++)
        {
            uint cp = src[i];
            if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < charCount)
            {
                uint low = src[i + 1];
                if (low >= 0xDC00 && low <= 0xDFFF)
                {
                    cp = 0x10000u + (((cp - 0xD800u) << 10) | (low - 0xDC00u));
                    i++;
                }
            }

            if (cp <= 0x7F)
            {
                dest[pos++] = (byte)cp;
            }
            else if (cp <= 0x7FF)
            {
                if (pos + 2 > capacity) break;
                dest[pos++] = (byte)(0xC0 | (cp >> 6));
                dest[pos++] = (byte)(0x80 | (cp & 0x3F));
            }
            else if (cp <= 0xFFFF)
            {
                if (pos + 3 > capacity) break;
                dest[pos++] = (byte)(0xE0 | (cp >> 12));
                dest[pos++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
                dest[pos++] = (byte)(0x80 | (cp & 0x3F));
            }
            else
            {
                if (pos + 4 > capacity) break;
                dest[pos++] = (byte)(0xF0 | (cp >> 18));
                dest[pos++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
                dest[pos++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
                dest[pos++] = (byte)(0x80 | (cp & 0x3F));
            }
        }
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint AddVectoredExceptionHandler(
        uint first,
        delegate* unmanaged[Stdcall]<ExceptionPointers*, int> handler);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial delegate* unmanaged[Stdcall]<ExceptionPointers*, int> SetUnhandledExceptionFilter(
        delegate* unmanaged[Stdcall]<ExceptionPointers*, int> filter);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateFileW(
        char* lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WriteFile(
        nint hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToWrite,
        uint* lpNumberOfBytesWritten,
        nint lpOverlapped);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FlushFileBuffers(nint hFile);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetCurrentProcessId();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetLastError();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial ulong GetTickCount64();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetModuleHandleExW(uint dwFlags, nint lpModuleName, nint* phModule);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);

    [LibraryImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial ushort RtlCaptureStackBackTrace(
        uint framesToSkip,
        uint framesToCapture,
        nint* backTrace,
        uint* backTraceHash);
}
