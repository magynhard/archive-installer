using System.Diagnostics;
using System.Text;

namespace ArchiveInstaller.Core.Subprocess;

public sealed record CommandResult(int ExitStatus, string Stdout, string Stderr)
{
    public bool Success => ExitStatus == 0;
}

public static class SubprocessOutput
{
    public static CommandResult Run(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? stdinData = null,
        CancellationToken cancellationToken = default,
        string? cwd = null)
    {
        if (arguments.Count == 0)
        {
            throw new ArgumentException("Command arguments cannot be empty.", nameof(arguments));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = arguments[0],
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinData is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrEmpty(cwd))
        {
            psi.WorkingDirectory = cwd;
        }

        for (var i = 1; i < arguments.Count; i++)
        {
            psi.ArgumentList.Add(arguments[i]);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new IOException($"Failed to start process: {arguments[0]}");
        }

        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race on process exit.
            }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        if (stdinData is not null)
        {
            try
            {
                process.StandardInput.Write(stdinData);
                process.StandardInput.Flush();
            }
            catch (IOException)
            {
                // Process may exit before consuming all stdin.
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch
                {
                }
            }
        }

        try
        {
            process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        return new CommandResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// Runs a subprocess merging stdout and stderr and streams chunks as they arrive.
    /// </summary>
    public static CommandResult Stream(
        IReadOnlyList<string> arguments,
        Action<string> onChunk,
        IReadOnlyDictionary<string, string>? environment = null,
        string? cwd = null,
        CancellationToken cancellationToken = default)
    {
        if (arguments.Count == 0)
        {
            throw new ArgumentException("Command arguments cannot be empty.", nameof(arguments));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = arguments[0],
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrEmpty(cwd))
        {
            psi.WorkingDirectory = cwd;
        }

        for (var i = 1; i < arguments.Count; i++)
        {
            psi.ArgumentList.Add(arguments[i]);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new IOException($"Failed to start process: {arguments[0]}");
        }

        using var reg = cancellationToken.Register(() => TryKillProcess(process));

        var output = new StringBuilder();
        var outputLock = new object();

        Task PumpStream(StreamReader reader) => Task.Run(async () =>
        {
            var buf = new char[4096];
            while (true)
            {
                int count;
                try
                {
                    count = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (count <= 0)
                {
                    break;
                }

                var chunk = new string(buf, 0, count);
                lock (outputLock)
                {
                    output.Append(chunk);
                    onChunk(chunk);
                }
            }
        });

        var stdoutPump = PumpStream(process.StandardOutput);
        var stderrPump = PumpStream(process.StandardError);

        try
        {
            process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            Task.WhenAll(stdoutPump, stderrPump).Wait(TimeSpan.FromSeconds(2));
            throw;
        }

        Task.WhenAll(stdoutPump, stderrPump).GetAwaiter().GetResult();

        if (cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            cancellationToken.ThrowIfCancellationRequested();
        }

        string combined;
        lock (outputLock)
        {
            combined = output.ToString();
        }

        return new CommandResult(process.ExitCode, combined, string.Empty);
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}
