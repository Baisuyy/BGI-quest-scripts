using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BetterGenshinImpact.Core.Special;

/// <summary>
/// 进程级崩溃留档：未处理的原生异常（例如 0xc0000005）不会进入托管异常处理，
/// 这里用未处理异常过滤器写一份 minidump，并配置 WER LocalDumps 作为兜底。
/// 产物放在 <c>log/crash</c>，方便把奔溃现场直接发出来定位。
/// </summary>
public static class CrashCapture
{
    private static readonly UnhandledExceptionFilterDelegate Filter = OnUnhandledException;

    private static string? _folder;
    private static IntPtr _previousFilter;

    /// <summary>安装崩溃捕获，重复调用无副作用。</summary>
    public static void Install()
    {
        if (!OperatingSystem.IsWindows() || _folder != null)
        {
            return;
        }

        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "log", "crash");
            Directory.CreateDirectory(folder);
            _folder = folder;

            // 保留旧过滤器，处理不了时继续交给后续处理器。
            _previousFilter = SetUnhandledExceptionFilter(Filter);

            // .NET 直接 FailFast 的路径不会经过上面的过滤器，交由 WER LocalDumps 兜底。
            using var key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\BetterGI.exe");
            if (key != null)
            {
                key.SetValue("DumpFolder", folder, RegistryValueKind.ExpandString);
                key.SetValue("DumpType", 1, RegistryValueKind.DWord);
                key.SetValue("DumpCount", 5, RegistryValueKind.DWord);
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
        }
    }

    private static int OnUnhandledException(IntPtr exceptionInfo)
    {
        try
        {
            var folder = _folder;
            if (string.IsNullOrEmpty(folder) || exceptionInfo == IntPtr.Zero)
            {
                return ContinueSearch();
            }

            var pointers = Marshal.PtrToStructure<ExceptionPointers>(exceptionInfo);
            var code = 0u;
            var address = IntPtr.Zero;
            if (pointers.ExceptionRecord != IntPtr.Zero)
            {
                var record = Marshal.PtrToStructure<ExceptionRecord>(pointers.ExceptionRecord);
                code = record.ExceptionCode;
                address = record.ExceptionAddress;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var pid = Environment.ProcessId;
            var name = $"BetterGI-{stamp}-{pid}";
            var dump = Path.Combine(folder, name + ".dmp");
            try
            {
                using var stream = new FileStream(dump, FileMode.Create, FileAccess.Write, FileShare.None);
                var info = new MinidumpExceptionInformation
                {
                    ThreadId = Environment.CurrentManagedThreadId,
                    ExceptionPointers = exceptionInfo,
                    ClientPointers = false
                };
                MiniDumpWriteDump(Process.GetCurrentProcess().Handle, (uint)pid,
                    stream.SafeFileHandle.DangerousGetHandle(), 0, ref info, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
            }

            try
            {
                File.WriteAllText(Path.Combine(folder, name + ".txt"),
                    $"time={DateTime.Now:O}\r\n" +
                    $"pid={pid}\r\n" +
                    $"exceptionCode=0x{code:X8}\r\n" +
                    $"exceptionAddress=0x{address.ToInt64():X}\r\n" +
                    $"dump={dump}\r\n");
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
        }

        return ContinueSearch();
    }

    private static int ContinueSearch()
    {
        // EXCEPTION_CONTINUE_SEARCH：继续交给系统与 WER 处理，不吞掉崩溃。
        if (_previousFilter != IntPtr.Zero)
        {
            return 0;
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionPointers
    {
        public IntPtr ExceptionRecord;
        public IntPtr ContextRecord;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionRecord
    {
        public uint ExceptionCode;
        public uint ExceptionFlags;
        public IntPtr ExceptionRecordPointer;
        public IntPtr ExceptionAddress;
        public uint NumberParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinidumpExceptionInformation
    {
        public int ThreadId;
        public IntPtr ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)]
        public bool ClientPointers;
    }

    private delegate int UnhandledExceptionFilterDelegate(IntPtr exceptionInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate filter);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(IntPtr process, uint processId, IntPtr file,
        uint dumpType, ref MinidumpExceptionInformation exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
