using System.IO.Pipes;
using System.Security.Cryptography;
using Cslive.Ir;

namespace Cslive.Cli;

/// <summary>動いているアプリの中のエンジンに、編集した内容を反映するよう頼む。</summary>
internal sealed class LiveUpdateChannel : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    private readonly NamedPipeServerStream _pipe;
    private readonly Task _connection;

    public LiveUpdateChannel()
    {
        Name = $"cslive-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
        _pipe = new NamedPipeServerStream(
            Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _connection = ConnectAsync();
    }

    /// <summary>パイプの名前。環境変数でアプリに渡す。</summary>
    public string Name { get; }

    /// <returns>反映できたら null。できなければ、再起動する必要がある理由。</returns>
    public LocalizedText? TryUpdate()
    {
        // 起動した直後で、まだ解釈実行を始めていない
        if (!_connection.IsCompletedSuccessfully)
        {
            return new LocalizedText("the app had just started", "起動した直後だった");
        }

        string? response;
        try
        {
            response = RequestAsync().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            response = null;
        }

        return response switch
        {
            LiveUpdateProtocol.Applied => null,
            LiveUpdateProtocol.StartupChanged => new LocalizedText("code that runs only once at startup changed", "起動時に一度だけ実行されるコードが変わった"),
            LiveUpdateProtocol.CapturesChanged => new LocalizedText("a lambda that is in use needs other variables", "使用中のラムダが参照する変数が変わった"),
            null => new LocalizedText("the app did not respond", "アプリが応答しなかった"),
            _ => new LocalizedText($"the change could not be applied: {response}", $"差し替えられなかった: {response}"),
        };
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _ = _connection.ContinueWith(static x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task ConnectAsync()
    {
        await _pipe.WaitForConnectionAsync();
        if (!OperatingSystem.IsWindows())
        {
            // Unix では、.NET が一時フォルダーに作るソケットのファイルになる。つながった後は不要なので、強制終了されても残らないように消しておく
            File.Delete(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + Name));
        }
    }

    private async Task<string?> RequestAsync()
    {
        using var cancellation = new CancellationTokenSource(s_timeout);
        await using var writer = new StreamWriter(_pipe, leaveOpen: true);
        await writer.WriteLineAsync(LiveUpdateProtocol.Update.AsMemory(), cancellation.Token);
        await writer.FlushAsync(cancellation.Token);
        using var reader = new StreamReader(_pipe, leaveOpen: true);
        return await reader.ReadLineAsync(cancellation.Token);
    }
}
