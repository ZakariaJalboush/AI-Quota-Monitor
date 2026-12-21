using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

// Synthetic stand-in for the provider CLI. It never talks to a provider, reads credentials,
// or touches the network. Scenario selection and payloads come only from explicit
// environment variables supplied by the test harness.

var scenario = Environment.GetEnvironmentVariable("TESTCLI_SCENARIO") ?? "success";

if (args.Length == 1 && string.Equals(args[0], "login", StringComparison.Ordinal))
{
    var home = Environment.GetEnvironmentVariable("HOME");
    if (!string.IsNullOrWhiteSpace(home) && File.Exists(Path.Combine(home, ".testcli-delayed-login")))
    {
        // Simulate a real interactive sign-in that finishes after the first 500ms poll tick.
        Thread.Sleep(750);
        var tokenDir = Path.Combine(home, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(tokenDir);
        File.WriteAllText(
            Path.Combine(tokenDir, "antigravity-oauth-token-unified"),
            """{"id_token_email":"synthetic@example.invalid","tier_display_name":"Google AI Pro"}""");
        return 0;
    }
}

WriteRunEvidence();

switch (scenario)
{
    case "success":
        WriteStdout(Payload());
        return 0;

    case "stderr":
        Console.Error.Write("synthetic stderr line");
        Console.Error.Flush();
        WriteStdout(Payload());
        return 0;

    case "invalid-json":
        WriteStdout("{ \"status\": ");
        return 0;

    case "exit":
        return int.TryParse(
            Environment.GetEnvironmentVariable("TESTCLI_EXIT_CODE"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var exitCode)
            ? exitCode
            : 1;

    case "hang":
        PublishOwnProcessId();
        SleepForever();
        return 0;

    // A tree scenario starts its child, then never exits by itself. Container tests (timeout,
    // cancellation, Job Object) rely on that: only the container may end these processes.
    case "tree":
        PublishOwnProcessId();
        StartChildIfRequested();
        SleepForever();
        return 0;

    // Behaves as "tree", but the parent leaves the harness to release it alone: once the release
    // marker exists the parent exits successfully with output while the child keeps running, so
    // the read can only finish after the runner terminated that lingering descendant.
    case "orphan":
        PublishOwnProcessId();
        StartChildIfRequested();

        if (!WaitForParentRelease())
        {
            return 0;
        }

        WriteStdout(Payload());
        return 0;

    // No output is written until the child has published its own complete PID, so the overflow
    // can never race the child's start.
    case "flood-tree":
        PublishOwnProcessId();

        if (!StartChildIfRequested() || !WaitForChildPublication())
        {
            return 0;
        }

        Flood();
        SleepForever();
        return 0;

    case "flood":
        Flood();
        return 0;

    case "env":
        var value = Environment.GetEnvironmentVariable(
            Environment.GetEnvironmentVariable("TESTCLI_ENV_NAME") ?? "MISSING");
        WriteStdout(value ?? "<unset>");
        return 0;

    case "cwd":
        WriteStdout(Environment.CurrentDirectory);
        return 0;

    case "args":
        WriteStdout(string.Join("|", args));
        return 0;

    case "both-streams":
        BothStreams();
        return 0;

    default:
        Console.Error.Write($"unknown scenario: {scenario}");
        return 90;
}

static string Payload() =>
    Environment.GetEnvironmentVariable("TESTCLI_PAYLOAD")
    ?? """
       {
         "status": "SUCCESS",
         "command": {
           "name": "usage",
           "data": {
             "groups": [
               {
                 "name": "Gemini Models",
                 "buckets": [
                   {
                     "id": "gemini-weekly",
                     "name": "Weekly Limit Remaining",
                     "window": "weekly",
                     "remaining_fraction": 0.5,
                     "reset_time": null
                   }
                 ]
               }
             ]
           }
         }
       }
       """;

static void WriteStdout(string text)
{
    Console.Out.Write(text);
    Console.Out.Flush();
}

static void WriteRunEvidence()
{
    var path = Environment.GetEnvironmentVariable("TESTCLI_RUN_FILE");
    if (string.IsNullOrWhiteSpace(path))
    {
        return;
    }

    var payload = new
    {
        providerId = Environment.GetEnvironmentVariable("TESTCLI_PROVIDER") ?? "antigravity",
        fingerprint = Environment.GetEnvironmentVariable("TESTCLI_IDENTITY_FINGERPRINT") ?? string.Empty,
        profileMarker = Environment.GetEnvironmentVariable("TESTCLI_PROFILE_MARKER") ?? string.Empty,
        runNonce = Environment.GetEnvironmentVariable("TESTCLI_RUN_NONCE") ?? string.Empty,
        processId = Environment.ProcessId
    };

    File.WriteAllText(path, JsonSerializer.Serialize(payload));
}

// Test-harness handshake. Everything here is deterministic file signalling between the harness
// and this stand-in CLI: each process publishes its own PID into its own file, and the only
// release marker is the explicit release file that the parent polls. No waiting depends on
// elapsed time.

// Each process publishes exactly one id, its own, and only into its own file. A process never
// writes a placeholder or another process's id, so a published file is always a complete, valid
// PID of a process that had already started.
static void PublishOwnProcessId()
{
    var pidFile = Environment.GetEnvironmentVariable("TESTCLI_PID_FILE");

    if (string.IsNullOrWhiteSpace(pidFile))
    {
        return;
    }

    File.WriteAllText(
        pidFile,
        Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n");
}

static bool StartChildIfRequested()
{
    var childPidFile = Environment.GetEnvironmentVariable("TESTCLI_CHILD_PID_FILE");

    return !string.IsNullOrWhiteSpace(childPidFile) && StartChild(childPidFile);
}

// The child publishes its own PID after it has started, so the harness always observes the
// real descendant rather than an inferred one. The parent's id file is removed from the child's
// environment: the child must never write it.
static bool StartChild(string childPidFile)
{
    var startInfo = ChildStartInfo();

    if (startInfo is null)
    {
        return false;
    }

    startInfo.Environment.Remove("TESTCLI_PID_FILE");
    startInfo.Environment.Remove("TESTCLI_CHILD_PID_FILE");
    startInfo.Environment.Remove("TESTCLI_PARENT_RELEASE_FILE");
    startInfo.Environment["TESTCLI_PID_FILE"] = childPidFile;

    using var child = Process.Start(startInfo);

    return child is not null;
}

// A child that has started is not a child that has published its id, so the parent waits for the
// child's own complete, valid PID line before it proceeds. No timing assumption is involved.
static bool WaitForChildPublication()
{
    var childPidFile = Environment.GetEnvironmentVariable("TESTCLI_CHILD_PID_FILE");

    if (string.IsNullOrWhiteSpace(childPidFile))
    {
        return false;
    }

    while (true)
    {
        try
        {
            using var stream = new FileStream(
                childPidFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream);

            if (TryParsePublishedPid(reader.ReadToEnd(), out _))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The child has not created its file yet; keep waiting.
        }

        Thread.Sleep(5);
    }
}

// A published PID is one complete line terminated by a newline: a partially written value can
// never be mistaken for a valid process id.
static bool TryParsePublishedPid(string text, out int pid)
{
    pid = 0;

    return text.EndsWith('\n')
        && int.TryParse(
            text[..^1].Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out pid)
        && pid > 0;
}

static ProcessStartInfo? ChildStartInfo()
{
    var processPath = Environment.ProcessPath;

    if (string.IsNullOrWhiteSpace(processPath))
    {
        return null;
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = processPath,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    startInfo.Environment["TESTCLI_SCENARIO"] = "hang";

    return startInfo;
}

// The parent blocks until the harness writes the release marker. Only the parent calls this: the
// child never observes the marker, so it stays blocked until the container terminates it.
static bool WaitForParentRelease()
{
    var releaseFile = Environment.GetEnvironmentVariable("TESTCLI_PARENT_RELEASE_FILE");

    if (string.IsNullOrWhiteSpace(releaseFile))
    {
        return false;
    }

    while (!File.Exists(releaseFile))
    {
        Thread.Sleep(5);
    }

    return true;
}

static void SleepForever()
{
    using var stop = new ManualResetEvent(false);
    stop.WaitOne();
}

static void Flood()
{
    var bytes = int.TryParse(
        Environment.GetEnvironmentVariable("TESTCLI_FLOOD_BYTES"),
        NumberStyles.Integer,
        CultureInfo.InvariantCulture,
        out var parsed)
        ? Math.Max(0, parsed)
        : 100_000;

    var toStderr = string.Equals(
        Environment.GetEnvironmentVariable("TESTCLI_FLOOD_STREAM"),
        "stderr",
        StringComparison.OrdinalIgnoreCase);

    var writer = toStderr ? Console.Error : Console.Out;
    var chunk = new string('x', 4096);

    while (bytes > 0)
    {
        var length = Math.Min(bytes, chunk.Length);
        writer.Write(chunk.AsSpan(0, length));
        bytes -= length;
    }

    writer.Flush();
}

static void BothStreams()
{
    var chunk = new string('y', 2048);

    for (var i = 0; i < 20; i++)
    {
        Console.Out.Write(chunk);
        Console.Out.Flush();
        Console.Error.Write(chunk);
        Console.Error.Flush();
    }
}
