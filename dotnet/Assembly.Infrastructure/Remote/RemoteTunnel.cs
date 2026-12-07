using System.Diagnostics;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Common.Processes;
using System.Net.Sockets;
using System.Net;
using System.Runtime.InteropServices;

namespace Assembly.Infrastructure.Remote;

/// <summary>SSH connected to the remote host, but the Assembly remote host token file is not installed there yet.</summary>
public sealed class RemoteHostNotInstalledException(string message) : InvalidOperationException(message);

/// <summary>
/// The ssh forward to a remote machine's API, run by this process: <c>127.0.0.1:localPort</c> here reaches
/// <c>127.0.0.1:remotePort</c> there. ssh runs under a perl wrapper that leads its own process group, so a terminal's
/// Ctrl+C or a signal to this process's group never reaches it, and this process stops the group: on dispose and on
/// exit. The wrapper is the backstop for an exit this process can't see (a crash, SIGKILL): once its parent is gone
/// it kills the group. A dead link is noticed by ssh's keepalive and a failed forward ends ssh; either way it's started
/// again, with backoff.
/// </summary>
public sealed class RemoteTunnel : IAsyncDisposable
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly string _file;
    private readonly string[] _args;
    private readonly TextWriter _log;
    private readonly bool _restart;
    private readonly bool _expectReversePort;
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<int> ProcessStarted => _started.Task;
    internal Task<bool> ForwardReady => _forwardReady.Task;
    internal Task<int> ReverseForwardReady => _reverseReady.Task;
    public Task Completion => _supervising;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _supervising;
    private readonly TaskCompletionSource<bool> _forwardReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _reverseReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pid;
    private int _reversePort;
    private int _disposed;
    // The wait before ssh starts again, while there is one: TryNow cuts it short.
    private CancellationTokenSource? _waiting;

    public RemoteTunnel(string file, IReadOnlyList<string> args, TextWriter log, bool restart = true, bool expectReversePort = false)
    {
        _file = file;
        _args = [.. args];
        _log = log;
        _restart = restart;
        _expectReversePort = expectReversePort;
        AppDomain.CurrentDomain.ProcessExit += OnExit;
        AppDomain.CurrentDomain.UnhandledException += OnExit;
        _supervising = Task.Run(async () =>
        {
            try { await SuperviseAsync(); }
            finally
            {
                _forwardReady.TrySetResult(false);
                _reverseReady.TrySetResult(0);
            }
        });
    }

    /// <summary>The pid of the command running now (the wrapper's, which is its group's id), or 0 between starts.</summary>
    public int Pid => Volatile.Read(ref _pid);

    /// <summary>The dynamically allocated remote loopback port for <c>-R 0</c>, or 0 while disconnected.</summary>
    public int ReversePort => Volatile.Read(ref _reversePort);

    /// <summary>How many times ssh has been started.</summary>
    public int Starts { get; private set; }

    /// <summary>Raised each time the command exits on its own.</summary>
    public event Action? Exited;

    /// <summary>Raised each time ssh has its forward up, including after it comes back.</summary>
    public event Action? Forwarding;

    /// <summary>Raised each time a reverse (<c>-R 0</c>) forward is ready with its allocated remote port.</summary>
    public event Action<int>? ReverseForwarding;

    /// <summary>Runs <paramref name="command"/> under the wrapper: in its own group, which ends when this process does.</summary>
    public static RemoteTunnel Wrapped(IReadOnlyList<string> command, TextWriter log, bool restart = true, bool expectReversePort = false)
    {
        var supervised = ProcessGroup.Supervised(new(command[0], [.. command.Skip(1)], "/", null));
        return new(supervised.FileName, [.. supervised.Arguments], log, restart, expectReversePort);
    }

    public static RemoteTunnel ForSsh(string host, int localPort, int remotePort, TextWriter log) =>
        Wrapped(
            [
                "ssh", "-v", "-N", "-n", "-S", "none",
                "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
                "-L", $"127.0.0.1:{localPort}:127.0.0.1:{remotePort}", host,
            ],
            log);

    /// <summary>
    /// Starts a dedicated reverse SSH tunnel (<c>-R 127.0.0.1:0:127.0.0.1:localPort</c>) separate from <see cref="ForSsh"/>
    /// so toggling or rotating an ephemeral proxy never disrupts remote WebSocket or terminal sessions.
    /// </summary>
    public static RemoteTunnel ForReverseSsh(string host, int localPort, TextWriter log) =>
        Wrapped(
            [
                "ssh", "-v", "-N", "-n", "-S", "none",
                "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
                "-R", $"127.0.0.1:0:127.0.0.1:{localPort}", host,
            ],
            log,
            restart: true,
            expectReversePort: true);

    public static RemoteTunnel ForwardOnce(string host, IReadOnlyList<(string Bind, string Target)> forwards, int port, TextWriter log)
    {
        var command = new List<string> { "ssh", "-v", "-N", "-n", "-S", "none", "-o", "BatchMode=yes",
            "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3" };
        foreach (var (bind, target) in forwards) command.AddRange(["-L", $"{bind}:{port}:{target}:{port}"]);
        command.Add(host);
        return Wrapped(command, log, restart: false);
    }

    /// <summary>
    /// Starts an independent loopback forward and reads the remote token. Cancellation stops setup and its processes.
    /// </summary>
    public static async Task<(RemoteTunnel Tunnel, RemoteConfig Config)> ConnectAsync(string host, int remotePort, string tokenFile, TextWriter log,
        CancellationToken cancellationToken = default, Func<int, RemoteTunnel>? start = null, Func<CancellationToken, Task<string>>? readToken = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var tunnel = start is null ? ForSsh(host, localPort, remotePort, log) : start(localPort);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            var token = await (readToken is null ? ReadTokenAsync(host, tokenFile, limit.Token) : readToken(limit.Token));
            if (!await tunnel._forwardReady.Task.WaitAsync(limit.Token))
                throw new InvalidOperationException("ssh exited before establishing its forward");
            await WaitForPortAsync(localPort, TimeSpan.FromSeconds(15), limit.Token);
            log.WriteLine($"tunnel: {host} on 127.0.0.1:{localPort} (ssh pid {tunnel.Pid})");
            return (tunnel, new RemoteConfig(host, new Uri($"http://127.0.0.1:{localPort}"), token));
        }
        catch
        {
            await tunnel.DisposeAsync();
            throw;
        }
    }

    internal const string ReasonCodeKey = "ReasonCode";
    internal const string HostNotInstalledReason = "host_not_installed";
    internal const string SshUnreachableReason = "ssh_unreachable";

    /// <summary>
    /// The remote's API token, from its token file, over ssh. Kept in memory only: it is never in an argument, a URL,
    /// a log line or a file here.
    /// </summary>
    public static async Task<string> ReadTokenAsync(string host, string tokenFile, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("ssh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-o", "BatchMode=yes", host, $"cat -- '{tokenFile.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'" })
            start.ArgumentList.Add(arg);
        using var ssh = Process.Start(start)!;
        using var cancelled = cancellationToken.Register(() => { try { ssh.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var errors = ssh.StandardError.ReadToEndAsync(CancellationToken.None);
        string output;
        try
        {
            output = await ssh.StandardOutput.ReadToEndAsync(cancellationToken);
            await ssh.WaitForExitAsync(cancellationToken);
        }
        finally
        {
            try { if (!ssh.HasExited) ssh.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await ssh.WaitForExitAsync(CancellationToken.None);
            await errors;
        }
        return ParseTokenOrThrow(host, tokenFile, ssh.ExitCode, output);
    }

    internal static string ParseTokenOrThrow(string host, string tokenFile, int exitCode, string output)
    {
        if (exitCode == 255)
        {
            var unreachable = new InvalidOperationException($"couldn't reach {host} over ssh (ssh exit 255)");
            unreachable.Data[ReasonCodeKey] = SshUnreachableReason;
            throw unreachable;
        }
        const string prefix = "ASSEMBLY_TOKEN=";
        if (output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) is { } line)
            return line[prefix.Length..];
        if (exitCode == 1)
        {
            var notInstalled = new RemoteHostNotInstalledException($"SSH connected to {host}, but Assembly host isn't installed there yet.");
            notInstalled.Data[ReasonCodeKey] = HostNotInstalledReason;
            throw notInstalled;
        }
        throw new InvalidOperationException($"{host} has no token in ~/{tokenFile} (ssh exit {exitCode})");
    }

    /// <summary>Waits until the forward accepts connections.</summary>
    public static async Task WaitForPortAsync(int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, cancellationToken);
                return;
            }
            catch (SocketException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    internal static bool TryParseAllocatedReversePort(string line, out int port)
    {
        port = 0;
        var span = line.AsSpan().Trim();
        if (span.StartsWith("debug1:", StringComparison.Ordinal))
            span = span["debug1:".Length..].TrimStart();
        const string prefix = "Allocated port ";
        if (!span.StartsWith(prefix, StringComparison.Ordinal)) return false;
        span = span[prefix.Length..];
        const string marker = " for remote forward to ";
        var markerIndex = span.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex <= 0) return false;
        return int.TryParse(span[..markerIndex], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    private async Task<string> ReadErrorsAsync(Process process)
    {
        var errors = new System.Text.StringBuilder();
        var interactiveEnteredForRun = false;
        int? reversePortForRun = null;
        var reverseNotifiedForRun = false;
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            if (_expectReversePort && TryParseAllocatedReversePort(line, out var allocatedPort))
                reversePortForRun = allocatedPort;
            // With ExitOnForwardFailure, ssh reaches this point only after its local forwards bind.
            // For -R 0, OpenSSH prints "debug1: Entering interactive session." BEFORE "Allocated port <N>...",
            // so reverse tunnels wait for BOTH lines on each spawn before signaling ready.
            if (line == "debug1: Entering interactive session.")
            {
                interactiveEnteredForRun = true;
                if (!_expectReversePort)
                {
                    _forwardReady.TrySetResult(true);
                    Forwarding?.Invoke();
                }
            }
            if (_expectReversePort && !reverseNotifiedForRun && interactiveEnteredForRun && reversePortForRun is { } port)
            {
                reverseNotifiedForRun = true;
                Volatile.Write(ref _reversePort, port);
                _forwardReady.TrySetResult(true);
                _reverseReady.TrySetResult(port);
                Forwarding?.Invoke();
                ReverseForwarding?.Invoke(port);
            }
            if (line.StartsWith("debug1:", StringComparison.Ordinal)
                || line.StartsWith("debug2:", StringComparison.Ordinal)
                || line.StartsWith("debug3:", StringComparison.Ordinal)) continue;
            // Keep the last error context, including the reason ssh finally exited.
            const int maxErrorChars = 4096;
            errors.AppendLine(line.Length > maxErrorChars ? line[^maxErrorChars..] : line);
            if (errors.Length > maxErrorChars) errors.Remove(0, errors.Length - maxErrorChars);
        }
        return errors.ToString();
    }

    private async Task SuperviseAsync()
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!_stopping.IsCancellationRequested)
        {
            // Its own stdout and stdin, so after a hard exit here an orphaned ssh doesn't hold this process's output open.
            var start = new ProcessStartInfo(_file)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
            };
            foreach (var arg in _args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            Volatile.Write(ref _pid, process.Id);
            Starts++;
            _started.TrySetResult(process.Id);
            var startedAt = DateTime.UtcNow;
            var errors = ReadErrorsAsync(process);
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            process.StandardInput.Close();
            try
            {
                await process.WaitForExitAsync(_stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // The process may not have established its group yet; stop its owned tree as well.
                Kill(Signal.Kill);
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            Volatile.Write(ref _pid, 0);
            Volatile.Write(ref _reversePort, 0);
            await errors;
            _forwardReady.TrySetResult(false);
            _reverseReady.TrySetResult(0);
            if (_stopping.IsCancellationRequested)
            {
                await output;
                await errors;
                return;
            }
            // A link that held for a while starts again quickly.
            if (DateTime.UtcNow - startedAt > MaxBackoff)
                backoff = TimeSpan.FromSeconds(1);
            Exited?.Invoke();
            await output;
            if (!_restart) return;
            _log.WriteLine($"tunnel: ssh exited ({process.ExitCode}: {(await errors).Trim()}); again in {backoff.TotalSeconds:0} s");
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token))
            {
                Volatile.Write(ref _waiting, waiting);
                try
                {
                    await Task.Delay(backoff, waiting.Token);
                }
                catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
                {
                    // TryNow: start again now.
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                finally
                {
                    Volatile.Write(ref _waiting, null);
                }
            }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>Starts ssh again now if it's waiting to (Connect); nothing while it runs.</summary>
    public void TryNow()
    {
        try
        {
            Volatile.Read(ref _waiting)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The wait ended as this read it.
        }
    }

    private void OnExit(object? sender, EventArgs e) => Kill(Signal.Kill);

    private void Kill(Signal signal)
    {
        if (Pid is var pid and > 0)
            _ = kill(-pid, (int)signal);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        AppDomain.CurrentDomain.UnhandledException -= OnExit;
        await _stopping.CancelAsync();
        await _supervising;
        _stopping.Dispose();
    }

    private enum Signal { Kill = 9 }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
