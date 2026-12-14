using System.IO.Pipes;
using System.Text;
using Microsoft.UI.Dispatching;

namespace Vault.App.Services;

/// <summary>
/// Test-only remote control, started with --test-pipe. Tests send one command per line and get one reply line,
/// so the app can be driven without touching the real mouse, keyboard or controller:
///   nav &lt;Up|Down|Left|Right|Select|Back|PageLeft|PageRight|Menu|View|X|Y|Guide&gt;
///   state                 JSON: page, focused element, hero title, window size
///   shot &lt;png path&gt;       screenshot of the window's content
///   scrub &lt;f1&gt; [f2 ...]   in the player: press the seek bar at fraction f1 of its width, drag through the rest
///   quit
/// The handler runs on the UI thread.
/// </summary>
public sealed class TestPipe(string name, DispatcherQueue dispatcher, Func<string, Task<string>> handler)
{
    public void Start() => _ = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (true)
        {
            try
            {
                await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                while (await reader.ReadLineAsync() is { } line)
                {
                    string reply = await OnUiThreadAsync(line.Trim());
                    await writer.WriteLineAsync(reply.ReplaceLineEndings(" "));
                }
            }
            catch (IOException)
            {
                // Client went away; wait for the next one.
            }
        }
    }

    private Task<string> OnUiThreadAsync(string line)
    {
        var done = new TaskCompletionSource<string>();
        bool queued = dispatcher.TryEnqueue(async () =>
        {
            try
            {
                done.SetResult(await handler(line));
            }
            catch (Exception ex)
            {
                done.SetResult("error " + ex.Message);
            }
        });
        if (!queued)
            done.SetResult("error app is closing");
        return done.Task;
    }
}
