using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cslive.Cli;

/// <summary>
/// Windows で、cslive が強制終了されたときにアプリだけが残らないようにする。
/// ジョブのハンドルは cslive しか持っていないので、どのような終わり方をしても OS が閉じ、アプリも終了する。
/// </summary>
internal sealed unsafe partial class AppJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnClose = 0x2000;

    private readonly nint _handle;

    private AppJob(nint handle) => _handle = handle;

    /// <returns>Windows 以外では、cslive 自身がアプリに置き換わるので不要。用意できなければ null のまま続ける。</returns>
    public static AppJob? Attach(Process process)
    {
        if (!OperatingSystem.IsWindows() || CreateJobObjectW(0, 0) is not (not 0 and var handle))
        {
            return null;
        }

        // アプリがもう終了していれば追加に失敗するが、その場合は何もする必要がない
        var job = new AppJob(handle);
        job.SetLimit(KillOnClose);
        _ = AssignProcessToJobObject(handle, process.SafeHandle);
        return job;
    }

    /// <summary>アプリが普通に終わった後に呼ぶ。アプリが起動して残したプロセス (ブラウザーなど) を巻き込まないように、先に制限を外す。</summary>
    public void Dispose()
    {
        SetLimit(0);
        _ = CloseHandle(_handle);
    }

    private void SetLimit(uint flags)
    {
        var information = new ExtendedLimits { Flags = flags };
        _ = SetInformationJobObject(_handle, ExtendedLimitInformation, &information, (uint)sizeof(ExtendedLimits));
    }

    [LibraryImport("kernel32")]
    private static partial nint CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32")]
    private static partial int SetInformationJobObject(nint job, int kind, void* information, uint size);

    [LibraryImport("kernel32")]
    private static partial int AssignProcessToJobObject(nint job, SafeProcessHandle process);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION。使うのは LimitFlags だけで、残りは 0 でよい。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct ExtendedLimits
    {
        [FieldOffset(16)]
        public uint Flags;
    }
}
