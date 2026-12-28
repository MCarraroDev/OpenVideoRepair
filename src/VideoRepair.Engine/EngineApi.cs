using System.Globalization;

namespace VideoRepair.Engine;

/// <summary>
/// Public entry point shared by the CLI, WinForms GUI and test harness.
/// Implemented by the engine port. Keep this exact signature stable.
/// </summary>
public sealed class RepairEngine
{
    /// <summary>
    /// Runs the repair engine with movdump-compatible arguments.
    /// </summary>
    /// <param name="args">CLI arguments (without the executable name).</param>
    /// <param name="onLine">Receives every formatted log line ("[INFO] ...").</param>
    /// <param name="onProgress">Receives progress in percent 0..100 when available.</param>
    /// <param name="cancellationToken">Cooperative cancellation; engine should stop promptly.</param>
    /// <returns>0 success, non-zero error.</returns>
    public int Run(IReadOnlyList<string> args, Action<string>? onLine = null, Action<int>? onProgress = null, CancellationToken cancellationToken = default)
    {
        // Log lines are machine-read by the GUI, so numbers must not follow the user's locale.
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return RunCore(args, onLine, onProgress, cancellationToken);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static int RunCore(IReadOnlyList<string> args, Action<string>? onLine, Action<int>? onProgress, CancellationToken ct)
    {
        var opts = Options.Parse(args, out var error);
        if (opts is null)
        {
            onLine?.Invoke(error!);
            return 1;
        }
        string input = opts.Str("i");
        if (input == "" && !opts.Flag("dump"))
        {
            onLine?.Invoke("movdump - parse (broken) .mov/.mp4 file and dump raw video/audio data, or create a new repaired movie file");
            return 0;
        }

        using var log = new Logger(opts.Int("v") switch { <= 4 => Level.Info, <= 9 => Level.Debug, _ => Level.Trace }, onLine);
        try
        {
            if (opts.Flag("dump"))
            {
                try
                {
                    Mp4Reader.Dump(input, line => { ct.ThrowIfCancellationRequested(); onLine?.Invoke(line); });
                }
                catch (Exception e) when (Engine.IsFileError(e))
                {
                    onLine?.Invoke($"QTOpen: cannot open file: {input}");
                }
                return 0;
            }
            using var engine = new Engine(opts, log, onProgress, ct);
            return engine.Run();
        }
        catch (OperationCanceledException)
        {
            log.Log(Level.Warning, "stopped: user cancel request");
            return 1;
        }
        catch (Exception e)
        {
            log.Log(Level.Error, $"{e.GetType().Name}: {e.Message}");
            return 1;
        }
    }
}
