using System.Diagnostics;
using System.IO.Pipes;

namespace VoiceInput.Windows.Transcription;

/// <summary>Production binary protocol transport. Disposing always terminates only the process it started.</summary>
public sealed class NamedPipeWorkerConnection(string workerExecutable, LocalWorkerSpec spec) : IAsrWorkerConnection, IForceStop
{
    public NamedPipeWorkerConnection(string workerExecutable, string runtimeDirectory, string modelPath)
        : this(workerExecutable, LocalWorkerSpec.GigaAm(runtimeDirectory, modelPath)) { }

    private Process? process;
    private NamedPipeClientStream? pipe;
    public bool HasExited => process is null || process.HasExited;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(workerExecutable)) throw new FileNotFoundException("Не найден рабочий процесс локального движка.", workerExecutable);
        if (!File.Exists(Path.Combine(spec.RuntimeDirectory, spec.RuntimeLibrary))) throw new FileNotFoundException("Не найден runtime локального движка.");
        if (spec.VadPath is not null && !File.Exists(spec.VadPath)) throw new FileNotFoundException("Не найден файл VAD локального движка.", spec.VadPath);
        if (!File.Exists(spec.ModelPath)) throw new TranscriptionException(TranscriptionErrorCode.ModelNotDownloaded, VoiceInputStrings.TranscriptionError(TranscriptionErrorCode.ModelNotDownloaded));
        var pipeName = $"VoiceInput.Asr.{Guid.NewGuid():N}";
        var start = new ProcessStartInfo { FileName = workerExecutable, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--pipe"); start.ArgumentList.Add(pipeName);
        foreach (var (name, value) in spec.Arguments())
        {
            start.ArgumentList.Add("--" + name);
            start.ArgumentList.Add(value);
        }
        process = Process.Start(start) ?? throw new IOException("ASR worker failed to start.");
        pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        process.Exited += (_, _) => { try { deadline.Cancel(); } catch (ObjectDisposedException) { } };
        process.EnableRaisingEvents = true;
        try { await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && process.HasExited)
        { throw new IOException("ASR worker exited during startup."); }
    }

    public async ValueTask<string> TranscribeAsync(ReadOnlyMemory<float> samples, int sampleRate, CancellationToken cancellationToken)
    {
        var active = pipe ?? throw new IOException("ASR pipe is not connected.");
        await AsrWorkerProtocol.WriteRequestAsync(active, samples, sampleRate, cancellationToken).ConfigureAwait(false);
        return await AsrWorkerProtocol.ReadResponseAsync(active, cancellationToken).ConfigureAwait(false);
    }

    public void ForceStop()
    {
        try { pipe?.Dispose(); } catch (IOException) { }
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        var activePipe = pipe;
        pipe = null;
        if (activePipe is not null)
        {
            if (activePipe.IsConnected)
            {
                try
                {
                    using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                    await activePipe.WriteAsync(new byte[] { 2 }, grace.Token).ConfigureAwait(false);
                    await activePipe.FlushAsync(grace.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }

            activePipe.Dispose();
        }

        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                using var gracefulExit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                try
                {
                    await process.WaitForExitAsync(gracefulExit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (!process.HasExited) process.Kill(entireProcessTree: true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { }
        finally { process.Dispose(); process = null; }
    }
}
