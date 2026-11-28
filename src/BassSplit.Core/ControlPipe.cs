using System.IO.Pipes;
using System.Text;

namespace BassSplit;

/// <summary>
/// Line-based control channel to the running tray app (current user only).
/// Commands: status | show | mode bass|full|off|cycle | mute on|off|toggle | gain &lt;dB&gt; | fc &lt;Hz&gt;
/// </summary>
public static class ControlPipe
{
    public const string Name = "BassSplit.Control";

    public static string? Send(string command, int timeoutMs = 1500)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            c.Connect(timeoutMs);
            using var w = new StreamWriter(c, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var r = new StreamReader(c, Encoding.UTF8, leaveOpen: true);
            w.WriteLine(command);
            return r.ReadLine();
        }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
    }
}
