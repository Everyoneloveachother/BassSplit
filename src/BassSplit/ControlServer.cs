using System.IO.Pipes;
using System.Text;

namespace BassSplit;

/// <summary>Serves <see cref="ControlPipe"/> commands; each command runs on the UI thread.</summary>
internal sealed class ControlServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, string> _handler;
    private readonly SynchronizationContext _ui;

    public ControlServer(Func<string, string> handler, SynchronizationContext ui)
    {
        _handler = handler;
        _ui = ui;
        _ = Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var s = new NamedPipeServerStream(ControlPipe.Name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await s.WaitForConnectionAsync(_cts.Token);
                using var r = new StreamReader(s, Encoding.UTF8, leaveOpen: true);
                using var w = new StreamWriter(s, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                string? line = await r.ReadLineAsync(_cts.Token);
                if (line == null) continue;
                string reply = "error";
                _ui.Send(_ => { try { reply = _handler(line); } catch (Exception ex) { reply = "error " + ex.Message; } }, null);
                await w.WriteLineAsync(reply);
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(200); }
        }
    }

    public void Dispose() => _cts.Cancel();
}
