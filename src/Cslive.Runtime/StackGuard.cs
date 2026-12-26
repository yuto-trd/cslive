using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Cslive.Runtime;

/// <summary>
/// 解釈実行がスタックを使い切らないように見張り、足りなくなったら続きを別のスレッドで実行する。
/// 解釈実行は、同じ処理のネイティブコードよりずっと多くのスタックを使う。途中で JIT が済むと、残りのスタックで
/// ネイティブコードが再帰を続けることになるので、ぎりぎりまで使わずに余裕を残しておく。
/// </summary>
[StackTraceHidden]
internal static unsafe class StackGuard
{
    private const int ExtraStackSize = 256 * 1024 * 1024;
    private const int MaxReserve = 16 * 1024 * 1024;

    // 解釈実行で使ってよい範囲の下限のアドレス。0 はまだ調べていないこと、最大値は調べられなかったことを表す
    [ThreadStatic]
    private static nuint t_limit;

    [ThreadStatic]
    private static bool t_isExtraThread;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasSpace()
    {
        byte marker;
        nuint limit = t_limit;
        return limit != 0 && (nuint)(&marker) > limit || HasSpaceSlow();
    }

    public static T Run<T>(Func<T> action)
    {
        if (t_isExtraThread)
        {
            // ネイティブコードでもスタックを使い果たす深さなので、終わらない再帰とみなす
            Environment.FailFast("Stack overflow: the recursion is too deep.");
        }

        T result = default!;
        ExceptionDispatchInfo? error = null;
        ExecutionContext? context = ExecutionContext.Capture();
        SynchronizationContext? synchronization = SynchronizationContext.Current;
        var thread = new Thread(() =>
        {
            t_isExtraThread = true;
            SynchronizationContext.SetSynchronizationContext(synchronization);
            if (context is null)
            {
                Body(null);
            }
            else
            {
                ExecutionContext.Run(context, Body, null);
            }
        }, ExtraStackSize);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;

        void Body(object? state)
        {
            try
            {
                result = action();
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasSpaceSlow()
    {
        byte marker;
        if (t_limit == 0)
        {
            t_limit = GetLimit();
        }

        return t_limit == nuint.MaxValue ? RuntimeHelpers.TryEnsureSufficientExecutionStack() : (nuint)(&marker) > t_limit;
    }

    private static nuint GetLimit()
    {
        try
        {
            (nuint low, nuint size) = OperatingSystem.IsWindows() ? GetWindowsStack()
                : OperatingSystem.IsMacOS() ? GetMacStack()
                : GetLinuxStack();
            return size == 0 ? nuint.MaxValue : low + Math.Min(size / 4, MaxReserve);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return nuint.MaxValue;
        }
    }

    private static (nuint Low, nuint Size) GetWindowsStack()
    {
        GetCurrentThreadStackLimits(out nuint low, out nuint high);
        return (low, high - low);
    }

    private static (nuint Low, nuint Size) GetMacStack()
    {
        nint thread = pthread_self();
        nuint size = pthread_get_stacksize_np(thread);
        return (pthread_get_stackaddr_np(thread) - size, size);
    }

    private static (nuint Low, nuint Size) GetLinuxStack()
    {
        // pthread_attr_t の大きさは環境によって違うが、どこでも 64 バイト以下に収まる
        nint* attributes = stackalloc nint[32];
        if (pthread_getattr_np(pthread_self(), attributes) != 0)
        {
            return default;
        }

        int error = pthread_attr_getstack(attributes, out nuint low, out nuint size);
        _ = pthread_attr_destroy(attributes);
        return error == 0 ? (low, size) : default;
    }

    [DllImport("kernel32")]
    private static extern void GetCurrentThreadStackLimits(out nuint low, out nuint high);

    [DllImport("libc")]
    private static extern nint pthread_self();

    [DllImport("libc")]
    private static extern nuint pthread_get_stackaddr_np(nint thread);

    [DllImport("libc")]
    private static extern nuint pthread_get_stacksize_np(nint thread);

    [DllImport("libc")]
    private static extern int pthread_getattr_np(nint thread, nint* attributes);

    [DllImport("libc")]
    private static extern int pthread_attr_getstack(nint* attributes, out nuint low, out nuint size);

    [DllImport("libc")]
    private static extern int pthread_attr_destroy(nint* attributes);
}
