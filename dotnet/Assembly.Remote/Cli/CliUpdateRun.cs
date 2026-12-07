using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Updates;

namespace Assembly.Remote.Cli;

/// <summary>A fixed update helper. The private capture filename is supplied only by the owning installation binding.</summary>
internal static class CliUpdateRun
{
    internal static readonly TimeSpan UpdateTimeout = CliCommand.InstallTimeout;

    internal static async Task<int> MainAsync(IReadOnlyList<string> args)
    {
        if (args is not ["--capture", var captureFile] || !Path.IsPathFullyQualified(captureFile)) return 2;
        try
        {
            using var deadline = new CancellationTokenSource(UpdateTimeout);
            var bytes = await CliReadRun.ReadInput(deadline, request: true);
            var request = JsonSerializer.Deserialize(bytes, RemoteCliJson.Default.RemoteCliUpdateRequest);
            if (request is null) return 2;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var lifetime = CliReadRun.ReadInput(stop, request: false);
            try
            {
                var capture = RemoteCliCapture.Load(captureFile);
                var result = await new RemoteCliCheck(TimeProvider.System).UpdateAsync(capture, request, stop.Token);
                var response = JsonSerializer.SerializeToUtf8Bytes(result, RemoteCliJson.Default.RemoteCliUpdateResult);
                if (response.Length > 64 * 1024) return 1;
                await Console.OpenStandardOutput().WriteAsync(response, stop.Token);
                return 0;
            }
            finally { await stop.CancelAsync(); await lifetime; }
        }
        catch (Exception error) when (error is CallFailed or IOException or UnauthorizedAccessException or JsonException or
            OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            // No raw exception, private source/configuration or process output leaves this helper.
            Console.Error.WriteLine("CLI update unavailable.");
            return 1;
        }
    }
}
