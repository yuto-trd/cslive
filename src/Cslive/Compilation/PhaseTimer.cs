using System.Diagnostics;
using System.Text;

namespace Cslive.Compilation;

/// <summary>処理の工程ごとの所要時間を記録し、ログに出せる形にする。</summary>
internal sealed class PhaseTimer
{
    private readonly StringBuilder _summary = new();
    private long _started = Stopwatch.GetTimestamp();

    public void Mark(string phase)
    {
        long now = Stopwatch.GetTimestamp();
        _summary.Append(_summary.Length > 0 ? ", " : "")
            .Append(phase).Append(' ')
            .Append(Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds.ToString("F0")).Append(" ms");
        _started = now;
        Log.Trace($"  {phase}");
    }

    public override string ToString() => _summary.ToString();
}
