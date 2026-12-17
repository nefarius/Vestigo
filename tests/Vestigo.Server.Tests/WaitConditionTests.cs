using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Desktop;
using Vestigo.Jobs;
using Vestigo.Modules;
using Vestigo.Security;
using Vestigo.Services;

namespace Vestigo.Server.Tests;

public sealed class WaitConditionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-wait-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("vestigo-wait-out-").FullName;
    private readonly ManualTimeProvider _clock = new();
    private readonly List<TimeSpan> _delays = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        TryDelete(_root);
        TryDelete(_outside);
    }

    [Fact]
    public async Task ImmediateSatisfaction_DoesNotPoll()
    {
        File.WriteAllText(Work("ready.txt"), "x");
        WaitConditionService service = Create();
        WaitTools tools = new(service);

        OperationResult<WaitConditionResult> result = await tools.WaitForCondition(
            "path_exists",
            path: "work:ready.txt",
            entryType: "file",
            cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Null(result.Value.Diagnostics);
        Assert.Equal(1, result.Value.ChecksPerformed);
        Assert.Equal(0, result.Value.ElapsedMs);
        Assert.Equal(0, result.Value.StableForMs);
        Assert.Equal("path_exists", result.Value.Kind);
        Assert.Empty(_delays);
        PathWaitObservation observed = Assert.IsType<PathWaitObservation>(result.Value.Observed);
        Assert.Equal("file", observed.ActualKind);
        Assert.True(observed.Exists);
        Assert.Contains("ready.txt", observed.Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DelayedSatisfaction_WaitsForTheNextCheck()
    {
        string path = Work("later.txt");
        WaitConditionService service = Create(delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            _delays.Add(span);
            _clock.Advance(span);
            File.WriteAllText(path, "x");
            return Task.CompletedTask;
        });

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:later.txt",
            EntryType = "file",
            TimeoutSeconds = 30,
            PollIntervalMs = 10_000
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Equal(2, result.Value.ChecksPerformed);
        Assert.Equal(5000, result.Value.ElapsedMs);
        Assert.Equal([TimeSpan.FromMilliseconds(5000)], _delays);
    }

    [Fact]
    public async Task FlappingCondition_ResetsStabilityBeforeSucceeding()
    {
        string path = Work("flap.txt");
        File.WriteAllText(path, "x");
        int step = 0;
        WaitConditionService service = Create(delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(TimeSpan.FromMilliseconds(500), span);
            _clock.Advance(span);
            step++;
            if (step == 1)
            {
                File.Delete(path);
            }
            else if (step == 2)
            {
                File.WriteAllText(path, "x");
            }

            return Task.CompletedTask;
        });

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:flap.txt",
            TimeoutSeconds = 30,
            PollIntervalMs = 500,
            StabilityMs = 1000
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Null(result.Value.Diagnostics);
        Assert.Equal(5, result.Value.ChecksPerformed);
        Assert.Equal(2000, result.Value.ElapsedMs);
        Assert.Equal(1000, result.Value.StableForMs);
        Assert.Equal(4, step);
    }

    [Fact]
    public async Task Timeout_ReturnsDiagnosticsWithoutThrowing()
    {
        WaitConditionService service = Create();

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:missing.txt",
            TimeoutSeconds = 0,
            PollIntervalMs = 1
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.Satisfied);
        Assert.True(result.Value.TimedOut);
        Assert.Equal(1000, result.Value.ElapsedMs);
        Assert.Equal(10, result.Value.ChecksPerformed);
        Assert.Equal(0, result.Value.StableForMs);
        Assert.NotNull(result.Value.Diagnostics);
        Assert.Contains("path_exists", result.Value.Diagnostics, StringComparison.Ordinal);
        Assert.Equal(10, _delays.Count);
        Assert.All(_delays, span => Assert.Equal(TimeSpan.FromMilliseconds(100), span));
    }

    [Fact]
    public async Task Cancellation_StopsMidWait()
    {
        using CancellationTokenSource cts = new();
        WaitConditionService service = Create(delay: (span, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            _clock.Advance(span);
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:missing.txt",
            TimeoutSeconds = 30,
            PollIntervalMs = 500
        }, cts.Token));
    }

    [Fact]
    public async Task ProcessStarted_MatchesPidNameAndSession()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, start));
        processes.Items.Add(new ProcessSnapshot(7, "cmd", 2, start));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> byName = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "Process-Started",
            ProcessName = "Notepad.exe",
            SessionId = 1
        }, Cancel);
        OperationResult<WaitConditionResult> wrongSession = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "notepad",
            SessionId = 2,
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        OperationResult<WaitConditionResult> reusedPid = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            Pid = 42,
            ExpectedStartTimeUtc = start.AddMinutes(1),
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(byName.Success, byName.Error);
        Assert.True(byName.Value!.Satisfied);
        Assert.Equal("process_started", byName.Value.Kind);
        ProcessWaitObservation observed = Assert.IsType<ProcessWaitObservation>(byName.Value.Observed);
        Assert.True(observed.Present);
        Assert.Equal(42, observed.Pid);
        Assert.True(wrongSession.Value!.TimedOut);
        Assert.False(wrongSession.Value.Satisfied);
        Assert.True(reusedPid.Value!.TimedOut);
        Assert.False(reusedPid.Value.Satisfied);
    }

    [Fact]
    public async Task ProcessExited_TreatsDifferentStartTimeAsExit()
    {
        DateTimeOffset first = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset second = first.AddMinutes(5);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, first));
        int step = 0;
        WaitConditionService service = Create(processes: processes, delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            _clock.Advance(span);
            step++;
            processes.Items[0] = new ProcessSnapshot(42, "other", 1, second);
            return Task.CompletedTask;
        });

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            TimeoutSeconds = 5,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Equal(2, result.Value.ChecksPerformed);
        Assert.Equal(500, result.Value.ElapsedMs);
        Assert.Equal(1, step);
        ProcessWaitObservation observed = Assert.IsType<ProcessWaitObservation>(result.Value.Observed);
        Assert.False(observed.Present);
        Assert.Equal(second, observed.StartTimeUtc);
    }

    [Fact]
    public async Task ProcessExited_HonorsExpectedStartTimeUtc()
    {
        DateTimeOffset first = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset second = first.AddHours(1);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, second));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> reused = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = first
        }, Cancel);

        processes.Items[0] = new ProcessSnapshot(42, "notepad", 1, first);
        OperationResult<WaitConditionResult> stillThere = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = first,
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        processes.Items.Clear();
        OperationResult<WaitConditionResult> gone = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = first
        }, Cancel);

        Assert.True(reused.Value!.Satisfied);
        Assert.Equal(1, reused.Value.ChecksPerformed);
        Assert.True(stillThere.Value!.TimedOut);
        Assert.False(stillThere.Value.Satisfied);
        Assert.True(gone.Value!.Satisfied);
        Assert.False(Assert.IsType<ProcessWaitObservation>(gone.Value.Observed).Present);
    }

    [Fact]
    public async Task ServiceState_WaitsForTheExpectedState()
    {
        FakeServices services = new() { Current = Service("Spooler", ServiceStates.Stopped) };
        WaitConditionService rejected = Create(services: services);
        OperationResult<WaitConditionResult> invalid = await rejected.WaitAsync(new WaitConditionRequest
        {
            Kind = "service_state",
            ServiceName = "Spooler",
            ExpectedState = "Banana"
        }, Cancel);
        Assert.Equal(0, services.Calls);

        WaitConditionService service = Create(services: services, delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            _clock.Advance(span);
            services.Current = Service("Spooler", ServiceStates.Running);
            return Task.CompletedTask;
        });
        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "service_state",
            ServiceName = "spooler",
            ExpectedState = "Running",
            PollIntervalMs = 500
        }, Cancel);

        Assert.False(invalid.Success);
        Assert.Equal("invalid_request", invalid.ErrorCode);
        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.Equal(2, result.Value.ChecksPerformed);
        ServiceWaitObservation observed = Assert.IsType<ServiceWaitObservation>(result.Value.Observed);
        Assert.Equal(ServiceStates.Running, observed.State);
        Assert.True(observed.Found);
    }

    [Fact]
    public async Task PathExistsAndAbsent_HonorEntryType()
    {
        File.WriteAllText(Work("note.txt"), "x");
        Directory.CreateDirectory(Work("folder"));
        WaitConditionService service = Create();

        OperationResult<WaitConditionResult> file = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:note.txt",
            EntryType = "file"
        }, Cancel);
        OperationResult<WaitConditionResult> directory = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:folder",
            EntryType = "directory"
        }, Cancel);
        OperationResult<WaitConditionResult> fileIsNotDirectory = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:note.txt",
            EntryType = "directory",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        OperationResult<WaitConditionResult> missing = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_absent",
            Path = "work:gone.txt"
        }, Cancel);
        OperationResult<WaitConditionResult> stillThere = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_absent",
            Path = "work:note.txt",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        OperationResult<WaitConditionResult> badType = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:note.txt",
            EntryType = "link"
        }, Cancel);

        Assert.True(file.Value!.Satisfied);
        Assert.Equal("file", Assert.IsType<PathWaitObservation>(file.Value.Observed).ActualKind);
        Assert.True(directory.Value!.Satisfied);
        Assert.Equal("directory", Assert.IsType<PathWaitObservation>(directory.Value.Observed).ActualKind);
        Assert.True(fileIsNotDirectory.Value!.TimedOut);
        Assert.False(fileIsNotDirectory.Value.Satisfied);
        Assert.True(missing.Value!.Satisfied);
        Assert.False(Assert.IsType<PathWaitObservation>(missing.Value.Observed).Exists);
        Assert.True(stillThere.Value!.TimedOut);
        Assert.Equal("invalid_request", badType.ErrorCode);
    }

    [Fact]
    public async Task PathChecks_StayInsideConfiguredRoots()
    {
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "SUPER_SECRET_PAYLOAD");
        WaitConditionService service = Create();
        WaitConditionService writeOnly = Create(options: Options(RootAccess.Write));

        OperationResult<WaitConditionResult> outside = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = Path.Combine(_outside, "secret.txt"),
            Pattern = "SUPER_SECRET_PAYLOAD"
        }, Cancel);
        OperationResult<WaitConditionResult> unknown = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "missing:secret.txt"
        }, Cancel);
        OperationResult<WaitConditionResult> denied = await writeOnly.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:note.txt"
        }, Cancel);

        Assert.Equal("outside_root", outside.ErrorCode);
        Assert.DoesNotContain("SUPER_SECRET_PAYLOAD", outside.Error, StringComparison.Ordinal);
        Assert.Equal("unknown_root", unknown.ErrorCode);
        Assert.Equal("access_denied", denied.ErrorCode);
    }

    [Fact]
    public async Task FileContentMatch_LiteralRegexOffsetAndTail()
    {
        const string secret = "SUPER_SECRET_PAYLOAD";
        string filler = new('x', 5000);
        File.WriteAllText(Work("body.txt"), secret + filler + "READY");
        CollectingLogger logger = new();
        WaitConditionService service = Create(logger: logger);
        int tailStart = Encoding.UTF8.GetByteCount(secret + filler);

        OperationResult<WaitConditionResult> literalMiss = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:literal.txt",
            Pattern = "a.b",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        File.WriteAllText(Work("literal.txt"), "axb");
        OperationResult<WaitConditionResult> literal = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:literal.txt",
            Pattern = "a.b"
        }, Cancel);
        OperationResult<WaitConditionResult> regex = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:literal.txt",
            Pattern = "a.b",
            IsRegex = true
        }, Cancel);
        OperationResult<WaitConditionResult> tail = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:body.txt",
            Pattern = "READY",
            TailBytes = 16
        }, Cancel);
        OperationResult<WaitConditionResult> offset = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:body.txt",
            Pattern = "READY",
            FromOffset = tailStart
        }, Cancel);
        OperationResult<WaitConditionResult> both = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:body.txt",
            Pattern = "READY",
            FromOffset = 0,
            TailBytes = 16
        }, Cancel);

        Assert.True(literalMiss.Value!.TimedOut);
        Assert.False(literalMiss.Value.Satisfied);
        Assert.True(literal.Value!.TimedOut);
        Assert.False(literal.Value.Satisfied);
        Assert.True(regex.Success, regex.Error);
        Assert.True(regex.Value!.Satisfied);
        Assert.Equal("axb", Assert.IsType<FileMatchObservation>(regex.Value.Observed).Snippet);
        FileMatchObservation tailed = Assert.IsType<FileMatchObservation>(tail.Value!.Observed);
        Assert.True(tail.Value.Satisfied);
        Assert.Contains("READY", tailed.Snippet, StringComparison.Ordinal);
        Assert.InRange(tailed.WindowBytes, 1, 16);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(tail.Value), StringComparison.Ordinal);
        FileMatchObservation skipped = Assert.IsType<FileMatchObservation>(offset.Value!.Observed);
        Assert.True(offset.Value.Satisfied);
        Assert.Equal(tailStart, skipped.WindowStart);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(offset.Value), StringComparison.Ordinal);
        Assert.Equal("invalid_request", both.ErrorCode);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileContentMatch_ReturnsBoundedSnippetAndDoesNotLogIt()
    {
        const string secret = "SUPER_SECRET_PAYLOAD";
        string line = secret + new string('A', 800) + "READY" + new string('B', 800);
        File.WriteAllText(Work("wide.txt"), line);
        CollectingLogger logger = new();
        WaitConditionService service = Create(logger: logger);

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:wide.txt",
            Pattern = "READY"
        }, Cancel);

        Assert.True(result.Value!.Satisfied);
        FileMatchObservation observed = Assert.IsType<FileMatchObservation>(result.Value.Observed);
        Assert.NotNull(observed.Snippet);
        Assert.InRange(observed.Snippet!.Length, 1, WaitConditionService.MaxSnippetChars);
        Assert.Contains("READY", observed.Snippet, StringComparison.Ordinal);
        string json = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain(new string('A', 600), json, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(secret, StringComparison.Ordinal) || message.Contains("READY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileContentMatch_RejectsInvalidRegex()
    {
        File.WriteAllText(Work("note.txt"), "alpha");
        WaitConditionService service = Create();

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:note.txt",
            Pattern = "(?",
            IsRegex = true
        }, Cancel);

        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Contains("regular expression", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileContentMatch_ReportsRegexTimeout()
    {
        File.WriteAllText(Work("slow.txt"), new string('a', 28));
        WaitConditionService service = Create();

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:slow.txt",
            Pattern = "(a+)+b",
            IsRegex = true,
            TimeoutSeconds = 5
        }, Cancel);

        Assert.False(result.Success);
        Assert.Equal("regex_timeout", result.ErrorCode);
    }

    [Fact]
    public async Task TcpEndpointReady_ConnectsToLoopbackListener()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            WaitConditionService service = Create(time: TimeProvider.System, realDelay: true, enabled: Enabled("Jobs"));

            OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "tcp_endpoint_ready",
                Host = "127.0.0.1",
                Port = port,
                TimeoutSeconds = 3,
                PollIntervalMs = 100
            }, Cancel);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Value!.Satisfied);
            Assert.False(result.Value.TimedOut);
            TcpWaitObservation observed = Assert.IsType<TcpWaitObservation>(result.Value.Observed);
            Assert.True(observed.Connected);
            Assert.True(observed.Loopback);
            Assert.Equal(port, observed.Port);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task TcpEndpointReady_RefusesNonLoopbackUnlessAllowListed()
    {
        FakeTcp tcp = new() { Connected = true };
        WaitConditionService closed = Create(tcp: tcp, enabled: Enabled("Jobs"));
        OperationResult<WaitConditionResult> moduleOff = await closed.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "example.com",
            Port = 443
        }, Cancel);

        VestigoOptions probesOff = Options();
        probesOff.Diagnostics.AllowNetworkProbes = false;
        probesOff.Diagnostics.AllowedProbeDestinations = ["example.com:443"];
        WaitConditionService disabled = Create(tcp: tcp, enabled: Enabled("Jobs", "Diagnostics"), options: probesOff);
        OperationResult<WaitConditionResult> probes = await disabled.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "example.com",
            Port = 443
        }, Cancel);

        VestigoOptions allowed = Options();
        allowed.Diagnostics.AllowNetworkProbes = true;
        allowed.Diagnostics.AllowedProbeDestinations = ["example.com:443"];
        FakeTcp listed = new() { Connected = true };
        WaitConditionService open = Create(tcp: listed, enabled: Enabled("Jobs", "Diagnostics"), options: allowed);
        OperationResult<WaitConditionResult> wrongPort = await open.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "example.com",
            Port = 80
        }, Cancel);
        Assert.Equal("destination_not_allowed", wrongPort.ErrorCode);
        Assert.Equal(0, listed.Calls);
        OperationResult<WaitConditionResult> rightPort = await open.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "example.com",
            Port = 443
        }, Cancel);
        FakeTcp loopback = new() { Connected = true };
        WaitConditionService local = Create(tcp: loopback, enabled: Enabled("Jobs"));
        OperationResult<WaitConditionResult> localhost = await local.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "localhost",
            Port = 9
        }, Cancel);
        OperationResult<WaitConditionResult> ipv6 = await local.WaitAsync(new WaitConditionRequest
        {
            Kind = "tcp_endpoint_ready",
            Host = "::1",
            Port = 9
        }, Cancel);

        Assert.Equal("module_disabled", moduleOff.ErrorCode);
        Assert.Contains("Diagnostics", moduleOff.Error, StringComparison.Ordinal);
        Assert.Equal(0, tcp.Calls);
        Assert.Equal("network_probes_disabled", probes.ErrorCode);
        Assert.Equal(0, tcp.Calls);
        Assert.True(rightPort.Value!.Satisfied);
        Assert.Equal(1, listed.Calls);
        Assert.True(localhost.Value!.Satisfied);
        Assert.True(Assert.IsType<TcpWaitObservation>(localhost.Value.Observed).Loopback);
        Assert.True(ipv6.Value!.Satisfied);
        Assert.Equal(2, loopback.Calls);
    }

    [Fact]
    public async Task WindowPresent_ClampsPollIntervalAndMatches()
    {
        FakeWindows windows = new();
        TimeSpan? seen = null;
        WaitConditionService service = Create(windows: windows, delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            seen = span;
            _clock.Advance(span);
            windows.Items.Add(new WindowSnapshot(4, "notepad", "Hello", "Notepad", 1));
            return Task.CompletedTask;
        });

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "Notepad.exe",
            TitleRegex = "hello",
            ClassName = "notepad",
            PollIntervalMs = 100,
            TimeoutSeconds = 5
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.Equal(2, result.Value.ChecksPerformed);
        Assert.Equal(500, result.Value.ElapsedMs);
        Assert.Equal(TimeSpan.FromMilliseconds(500), seen);
        WindowWaitObservation observed = Assert.IsType<WindowWaitObservation>(result.Value.Observed);
        Assert.Equal(1, observed.MatchCount);
        Assert.Equal(4, observed.Pid);
        Assert.Contains("Hello", observed.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowAbsent_RequiresAnEmptyUntruncatedList()
    {
        FakeWindows windows = new();
        WaitConditionService service = Create(windows: windows);
        OperationResult<WaitConditionResult> absent = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_absent",
            ProcessName = "notepad"
        }, Cancel);

        windows.Items.Add(new WindowSnapshot(4, "notepad", "Hello", "Notepad", 1));
        OperationResult<WaitConditionResult> present = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_absent",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 100
        }, Cancel);
        windows.Items.Clear();
        windows.Truncated = true;
        OperationResult<WaitConditionResult> truncated = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_absent",
            ClassName = "Notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 100
        }, Cancel);
        OperationResult<WaitConditionResult> badTitle = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            TitleRegex = "(?"
        }, Cancel);

        Assert.True(absent.Value!.Satisfied);
        Assert.Equal(0, Assert.IsType<WindowWaitObservation>(absent.Value.Observed).MatchCount);
        Assert.True(present.Value!.TimedOut);
        Assert.False(present.Value.Satisfied);
        Assert.Equal(TimeSpan.FromMilliseconds(500), _delays[0]);
        Assert.True(truncated.Value!.TimedOut);
        Assert.Contains("truncated", truncated.Value.Diagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("invalid_request", badTitle.ErrorCode);
        Assert.Contains("regular expression", badTitle.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JobTerminal_DelegatesToJobManager()
    {
        JobManager jobs = CreateJobs();
        WaitConditionService service = Create(jobs: jobs);
        OperationResult<JobInfo> succeeded = jobs.Start("test", "ok", (_, _) => Task.FromResult(0));
        await jobs.WaitAsync(succeeded.Value!.Id, TimeSpan.FromSeconds(5), Cancel);
        OperationResult<JobInfo> failed = jobs.Start("test", "bad", (_, _) => Task.FromResult(3));
        await jobs.WaitAsync(failed.Value!.Id, TimeSpan.FromSeconds(5), Cancel);
        OperationResult<JobInfo> running = jobs.Start("test", "block", async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            OperationResult<WaitConditionResult> done = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "job_terminal",
                JobId = succeeded.Value.Id,
                ExpectedStates = ["Succeeded"]
            }, Cancel);
            OperationResult<WaitConditionResult> wrong = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "job_terminal",
                JobId = failed.Value.Id,
                ExpectedStates = ["succeeded"]
            }, Cancel);
            OperationResult<WaitConditionResult> missing = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "job_terminal",
                JobId = "missing"
            }, Cancel);
            OperationResult<WaitConditionResult> badState = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "job_terminal",
                JobId = succeeded.Value.Id,
                ExpectedStates = ["running"]
            }, Cancel);
            using CancellationTokenSource cts = new();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.WaitAsync(new WaitConditionRequest
            {
                Kind = "job_terminal",
                JobId = running.Value!.Id,
                TimeoutSeconds = 30
            }, cts.Token));

            Assert.True(done.Value!.Satisfied);
            Assert.False(done.Value.TimedOut);
            Assert.Null(done.Value.Diagnostics);
            JobWaitObservation observed = Assert.IsType<JobWaitObservation>(done.Value.Observed);
            Assert.Equal("succeeded", observed.StateName);
            Assert.True(observed.Terminal);
            Assert.Equal(succeeded.Value.Id, observed.JobId);
            Assert.False(wrong.Value!.Satisfied);
            Assert.False(wrong.Value.TimedOut);
            Assert.Contains("failed", wrong.Value.Diagnostics, StringComparison.Ordinal);
            Assert.Equal("job_not_found", missing.ErrorCode);
            Assert.Equal("invalid_request", badState.ErrorCode);
        }
        finally
        {
            jobs.Cancel(running.Value!.Id);
            await jobs.WaitAsync(running.Value.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisabledModules_FailClosed()
    {
        File.WriteAllText(Work("secret.txt"), "SUPER_SECRET_PAYLOAD");
        FakeProcesses processes = new() { Items = { new ProcessSnapshot(1, "notepad", 1, DateTimeOffset.UtcNow) } };
        FakeServices services = new() { Current = Service("Spooler", ServiceStates.Running) };
        FakeWindows windows = new() { Items = { new WindowSnapshot(1, "notepad", "Hello", "Notepad", 1) } };
        WaitConditionService service = Create(
            enabled: Enabled("Jobs"),
            processes: processes,
            services: services,
            windows: windows);

        OperationResult<WaitConditionResult> process = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "notepad"
        }, Cancel);
        OperationResult<WaitConditionResult> exited = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 1
        }, Cancel);
        OperationResult<WaitConditionResult> serviceState = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "service_state",
            ServiceName = "Spooler",
            ExpectedState = "running"
        }, Cancel);
        OperationResult<WaitConditionResult> path = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:secret.txt"
        }, Cancel);
        OperationResult<WaitConditionResult> content = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:secret.txt",
            Pattern = "SUPER_SECRET_PAYLOAD"
        }, Cancel);
        OperationResult<WaitConditionResult> window = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad"
        }, Cancel);

        Assert.Equal("module_disabled", process.ErrorCode);
        Assert.Contains("Processes", process.Error, StringComparison.Ordinal);
        Assert.Equal("module_disabled", exited.ErrorCode);
        Assert.Equal("module_disabled", serviceState.ErrorCode);
        Assert.Contains("Services", serviceState.Error, StringComparison.Ordinal);
        Assert.Equal("module_disabled", path.ErrorCode);
        Assert.Contains("Files", path.Error, StringComparison.Ordinal);
        Assert.Equal("module_disabled", content.ErrorCode);
        Assert.DoesNotContain("SUPER_SECRET_PAYLOAD", content.Error, StringComparison.Ordinal);
        Assert.Equal("module_disabled", window.ErrorCode);
        Assert.Contains("Desktop", window.Error, StringComparison.Ordinal);
        Assert.Equal(0, processes.Calls);
        Assert.Equal(0, services.Calls);
        Assert.Equal(0, windows.Calls);
    }

    [Fact]
    public void WaitForCondition_UsesStructuredContent()
    {
        MethodInfo method = typeof(WaitTools).GetMethod(nameof(WaitTools.WaitForCondition))!;
        McpServerToolAttribute attribute = method.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.Equal("wait_for_condition", attribute.Name);
        Assert.True(attribute.UseStructuredContent);
        Assert.Contains(typeof(WaitTools), new JobsModule().ToolTypes);
        Assert.Contains(typeof(JobTools), new JobsModule().ToolTypes);
    }

    [Fact]
    public async Task EnabledModules_AreInferredFromOptions()
    {
        File.WriteAllText(Work("ready.txt"), "x");
        FakeProcesses processes = new() { Items = { new ProcessSnapshot(1, "notepad", 1, DateTimeOffset.UtcNow) } };
        WaitConditionService service = Create(processes: processes, inferModules: true);

        OperationResult<WaitConditionResult> process = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "notepad",
            TimeoutSeconds = 1
        }, Cancel);
        OperationResult<WaitConditionResult> path = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "PATH EXISTS",
            Path = "work:ready.txt",
            EntryType = "file"
        }, Cancel);

        Assert.Equal("module_disabled", process.ErrorCode);
        Assert.Equal(0, processes.Calls);
        Assert.True(path.Success, path.Error);
        Assert.True(path.Value!.Satisfied);
        Assert.Equal("path_exists", path.Value.Kind);
        Assert.Contains("Files", ModuleRegistry.ResolveEnabled(Options()), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Processes", ModuleRegistry.ResolveEnabled(Options()), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SlowWindowProbe_IsBoundedByTimeoutAndReportsTimedOut()
    {
        BlockingWindows windows = new();
        WaitConditionService service = Create(windows: windows, time: TimeProvider.System, realDelay: true);
        Stopwatch watch = Stopwatch.StartNew();
        Task<OperationResult<WaitConditionResult>> waiting = service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Task finished = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5), Cancel));
        Assert.Same(waiting, finished);
        OperationResult<WaitConditionResult> result = await waiting;
        watch.Stop();

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.Satisfied);
        Assert.True(result.Value.TimedOut);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        Assert.True(windows.ObservedCancellation);
        Assert.InRange(windows.SeenTimeout, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DeadlineMatch_IsKeptWhenTheProbeSucceedsAsTheTimerFires()
    {
        MatchingWindows windows = new();
        WaitConditionService service = Create(windows: windows, time: new ImmediateDeadlineTime());

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Equal(42, Assert.IsType<WindowWaitObservation>(result.Value.Observed).Pid);
    }

    [Fact]
    public async Task SlowProbe_CallerCancellationIsNotATimeout()
    {
        BlockingWindows windows = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        WaitConditionService service = Create(windows: windows, time: TimeProvider.System, realDelay: true);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 30,
            PollIntervalMs = 500
        }, cts.Token));
        Assert.True(windows.ObservedCancellation);
    }

    [Fact]
    public async Task JobTerminal_WaitsWhenTheJobTaskIsNotVisibleYet()
    {
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        JobManager jobs = CreateJobs();
        WaitConditionService service = Create(jobs: jobs, time: TimeProvider.System, realDelay: true);
        OperationResult<JobInfo> running = jobs.Start("test", "block", async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return 0;
        });
        Assert.True(running.Success, running.Error);
        HideJobTask(jobs, running.Value!.Id);

        Task<OperationResult<WaitConditionResult>> waiting = service.WaitAsync(new WaitConditionRequest
        {
            Kind = "job_terminal",
            JobId = running.Value.Id,
            TimeoutSeconds = 5
        }, Cancel);
        try
        {
            Task completed = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(200), Cancel));
            Assert.NotSame(waiting, completed);
            release.TrySetResult(true);
            OperationResult<WaitConditionResult> result = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Assert.True(result.Success, result.Error);
            Assert.True(result.Value!.Satisfied);
            Assert.False(result.Value.TimedOut);
            Assert.Equal("succeeded", Assert.IsType<JobWaitObservation>(result.Value.Observed).StateName);
        }
        finally
        {
            release.TrySetResult(true);
            jobs.Cancel(running.Value.Id);
            await jobs.WaitAsync(running.Value.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    [Fact]
    public async Task PathPoll_ReChecksReadRootAfterSymlinkEscape()
    {
        const string secret = "SUPER_SECRET_PAYLOAD";
        string outside = Path.Combine(_outside, "secret.txt");
        File.WriteAllText(outside, secret);
        string probeLink = Work("symlink-capability");
        try
        {
            File.CreateSymbolicLink(probeLink, outside);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Creating symlinks requires privilege on this runner.");
        }
        finally
        {
            TryDeleteFile(probeLink);
        }

        string link = Work("link.txt");
        int step = 0;
        WaitConditionService service = Create(delay: (span, token) =>
        {
            token.ThrowIfCancellationRequested();
            _clock.Advance(span);
            step++;
            if (step == 1)
            {
                if (File.Exists(link))
                {
                    File.Delete(link);
                }

                File.CreateSymbolicLink(link, outside);
            }

            return Task.CompletedTask;
        });

        OperationResult<WaitConditionResult> exists = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "path_exists",
            Path = "work:link.txt",
            EntryType = "file",
            TimeoutSeconds = 5,
            PollIntervalMs = 500
        }, Cancel);
        OperationResult<WaitConditionResult> content = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "file_content_match",
            Path = "work:link.txt",
            Pattern = secret,
            TimeoutSeconds = 5,
            PollIntervalMs = 500
        }, Cancel);

        Assert.False(exists.Success);
        Assert.Equal("outside_root", exists.ErrorCode);
        Assert.DoesNotContain(secret, exists.Error, StringComparison.Ordinal);
        Assert.False(content.Success);
        Assert.Equal("outside_root", content.ErrorCode);
        Assert.DoesNotContain(secret, content.Error ?? "", StringComparison.Ordinal);
        Assert.True(step >= 1);
    }

    [Fact]
    public async Task PathAbsent_AccessFailureIsNotAbsence()
    {
        string missing = Work("not-created.txt");
        WaitConditionService.PathEntryLookup missingLookup = WaitConditionService.DescribeEntry(missing);
        Assert.True(missingLookup.Absent);
        Assert.False(missingLookup.Failed);
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string dir = Work("sealed");
        Directory.CreateDirectory(dir);
        string hidden = Path.Combine(dir, "hidden.txt");
        File.WriteAllText(hidden, "secret");
        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.None);
            try
            {
                File.GetAttributes(hidden);
                Assert.Skip("Runner bypasses UnixFileMode.None permission denial.");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }

            WaitConditionService.PathEntryLookup lookup = WaitConditionService.DescribeEntry(hidden);
            Assert.True(lookup.Failed);
            Assert.False(lookup.Absent);
            Assert.False(File.Exists(hidden));

            WaitConditionService service = Create();
            OperationResult<WaitConditionResult> absent = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "path_absent",
                Path = "work:sealed/hidden.txt",
                TimeoutSeconds = 1,
                PollIntervalMs = 500
            }, Cancel);
            OperationResult<WaitConditionResult> exists = await service.WaitAsync(new WaitConditionRequest
            {
                Kind = "path_exists",
                Path = "work:sealed/hidden.txt",
                TimeoutSeconds = 1,
                PollIntervalMs = 500
            }, Cancel);

            Assert.False(absent.Success && absent.Value!.Satisfied);
            Assert.False(exists.Success && exists.Value!.Satisfied);
            if (absent.Success)
            {
                Assert.True(absent.Value!.TimedOut);
                Assert.Contains("could not be read", absent.Value.Diagnostics, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.False(string.Equals(absent.ErrorCode, "ok", StringComparison.Ordinal));
            }
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task ProcessExited_RejectsExpectedStartTimeWithoutPid()
    {
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, DateTimeOffset.UnixEpoch));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            ProcessName = "notepad",
            ExpectedStartTimeUtc = DateTimeOffset.UnixEpoch
        }, Cancel);

        Assert.False(result.Success);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Contains("pid", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, processes.Calls);
    }

    [Fact]
    public async Task ProcessName_IsNormalizedOnceForTheProbeAndTheMatch()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, start));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> process = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = " Notepad.exe "
        }, Cancel);

        Assert.True(process.Success, process.Error);
        Assert.True(process.Value!.Satisfied);
        Assert.Equal("Notepad", processes.QueriedName);
        Assert.Equal(42, Assert.IsType<ProcessWaitObservation>(process.Value.Observed).Pid);

        FakeWindows windows = new();
        windows.Items.Add(new WindowSnapshot(42, "cmd", "Other", "Console", 1));
        WaitConditionService windowService = Create(windows: windows);
        OperationResult<WaitConditionResult> wrongName = await windowService.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            Pid = 42,
            ProcessName = " Notepad.exe ",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        windows.Items[0] = new WindowSnapshot(42, "notepad", "Hello", "Notepad", 1);
        OperationResult<WaitConditionResult> rightName = await windowService.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            Pid = 42,
            ProcessName = " Notepad.exe ",
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(wrongName.Value!.TimedOut);
        Assert.False(wrongName.Value.Satisfied);
        Assert.True(rightName.Value!.Satisfied);
        Assert.Equal(42, rightName.Value.Observed is WindowWaitObservation seen ? seen.Pid : null);
        Assert.Equal("Notepad", windows.LastQuery!.ProcessName);
        Assert.Equal(42, windows.LastQuery.Pid);
    }

    [Fact]
    public async Task ProcessName_ReportExeExeDoesNotMatchReport()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "report", 1, start));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> doubled = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "report.exe.exe",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.Equal("report.exe", processes.QueriedName);
        Assert.True(doubled.Success, doubled.Error);
        Assert.True(doubled.Value!.TimedOut);
        Assert.False(doubled.Value.Satisfied);

        processes.Items[0] = new ProcessSnapshot(43, "report.exe", 1, start);
        OperationResult<WaitConditionResult> image = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "report.exe.exe"
        }, Cancel);

        Assert.True(image.Value!.Satisfied);
        Assert.Equal(43, Assert.IsType<ProcessWaitObservation>(image.Value.Observed).Pid);

        FakeWindows windows = new();
        windows.Items.Add(new WindowSnapshot(42, "report", "Hello", "Report", 1));
        WaitConditionService windowService = Create(windows: windows);
        OperationResult<WaitConditionResult> windowMiss = await windowService.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            Pid = 42,
            ProcessName = "report.exe.exe",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        windows.Items[0] = new WindowSnapshot(43, "report.exe", "Hello", "Report", 1);
        OperationResult<WaitConditionResult> windowHit = await windowService.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            Pid = 43,
            ProcessName = "report.exe.exe",
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(windowMiss.Value!.TimedOut);
        Assert.False(windowMiss.Value.Satisfied);
        Assert.True(windowHit.Value!.Satisfied);
        Assert.Equal(43, Assert.IsType<WindowWaitObservation>(windowHit.Value.Observed).Pid);

        WindowInfo report = new(
            "0x1",
            "Hello",
            "Report",
            42,
            7,
            "report",
            null,
            null,
            null,
            null,
            true,
            false,
            false,
            false,
            new DesktopRect(0, 0, 10, 10),
            null,
            new DesktopSize(10, 10),
            96,
            null,
            []);
        WindowWaitList missed = DesktopWindowWaitProbe.SelectWindows(
            new WindowWaitQuery("interactive", 42, "report.exe", null, null, null),
            new WindowListResult([report], [], false, 1));
        WindowWaitList matched = DesktopWindowWaitProbe.SelectWindows(
            new WindowWaitQuery("interactive", 43, "report.exe", null, null, null),
            new WindowListResult([report with { Handle = "0x2", ProcessId = 43, ProcessName = "report.exe" }], [], false, 1));

        Assert.Empty(missed.Windows);
        Assert.Equal("report.exe", matched.Windows.Single().ProcessName);
    }

    [Fact]
    public async Task ProcessExited_UnreadableStartTimeStaysPending()
    {
        DateTimeOffset expected = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "notepad", 1, null));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> pending = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = expected,
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        processes.Items[0] = new ProcessSnapshot(42, "notepad", 1, expected.AddMinutes(1));
        OperationResult<WaitConditionResult> reused = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = expected
        }, Cancel);
        processes.Items.Clear();
        OperationResult<WaitConditionResult> gone = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ExpectedStartTimeUtc = expected
        }, Cancel);

        Assert.True(pending.Success, pending.Error);
        Assert.True(pending.Value!.TimedOut);
        Assert.False(pending.Value.Satisfied);
        Assert.Contains("start time", pending.Value.Diagnostics, StringComparison.OrdinalIgnoreCase);
        ProcessWaitObservation observed = Assert.IsType<ProcessWaitObservation>(pending.Value.Observed);
        Assert.True(observed.Present);
        Assert.Null(observed.StartTimeUtc);
        Assert.True(reused.Value!.Satisfied);
        Assert.False(reused.Value.TimedOut);
        Assert.True(gone.Value!.Satisfied);
        Assert.False(Assert.IsType<ProcessWaitObservation>(gone.Value.Observed).Present);
    }

    [Fact]
    public async Task ProcessExited_UnreadableNameStaysPending()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        FakeProcesses processes = new();
        processes.Items.Add(new ProcessSnapshot(42, "", 1, start));
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> pending = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);
        processes.Items[0] = new ProcessSnapshot(42, "", 1, null);
        OperationResult<WaitConditionResult> unreadableStart = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_exited",
            Pid = 42,
            ProcessName = "notepad",
            ExpectedStartTimeUtc = start,
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(pending.Success, pending.Error);
        Assert.True(pending.Value!.TimedOut);
        Assert.False(pending.Value.Satisfied);
        ProcessWaitObservation observed = Assert.IsType<ProcessWaitObservation>(pending.Value.Observed);
        Assert.True(observed.Present);
        Assert.Equal(42, observed.Pid);
        Assert.Contains("still running", pending.Value.Diagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.True(unreadableStart.Value!.TimedOut);
        Assert.False(unreadableStart.Value.Satisfied);
        Assert.True(Assert.IsType<ProcessWaitObservation>(unreadableStart.Value.Observed).Present);
    }

    [Fact]
    public void WindowList_DropsTruncationWhenTheReportedSessionDiffers()
    {
        WindowInfo window = new(
            "0x1",
            "Hello",
            "Notepad",
            42,
            7,
            "notepad",
            null,
            null,
            null,
            null,
            true,
            false,
            false,
            false,
            new DesktopRect(0, 0, 10, 10),
            null,
            new DesktopSize(10, 10),
            96,
            null,
            []);
        WindowWaitQuery requested = new("interactive", null, null, null, null, 2);
        WindowWaitList mismatched = DesktopWindowWaitProbe.SelectWindows(
            requested,
            new WindowListResult([window], [], true, 1));
        WindowWaitList matched = DesktopWindowWaitProbe.SelectWindows(
            requested,
            new WindowListResult([window], [], true, 2));
        WindowWaitList unscoped = DesktopWindowWaitProbe.SelectWindows(
            requested with { SessionId = null },
            new WindowListResult([window], [], true, 1));

        Assert.Empty(mismatched.Windows);
        Assert.False(mismatched.Truncated);
        Assert.True(matched.Truncated);
        Assert.Equal(42, matched.Windows.Single().Pid);
        Assert.True(unscoped.Truncated);
        Assert.Equal(42, unscoped.Windows.Single().Pid);
    }

    [Fact]
    public async Task MatchObservedAfterDeadline_IsRejectedOnTheNormalPath()
    {
        FakeProcesses processes = new()
        {
            Items = { new ProcessSnapshot(42, "notepad", 1, DateTimeOffset.UnixEpoch) },
            OnQuery = () => _clock.Advance(TimeSpan.FromSeconds(2))
        };
        WaitConditionService service = Create(processes: processes);

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "process_started",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.Satisfied);
        Assert.True(result.Value.TimedOut);
        Assert.Equal(1, processes.Calls);
        Assert.Equal(1, result.Value.ChecksPerformed);
    }

    [Fact]
    public async Task MatchObservedAfterDeadline_IsRejectedOnTheGracePath()
    {
        ScriptedTime clock = new() { FireFirstTimer = true };
        DeferredWindows windows = new(clock, late: true);
        WaitConditionService service = Create(windows: windows, time: clock);

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(windows.ProducedMatch);
        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.Satisfied);
        Assert.True(result.Value.TimedOut);
    }

    [Fact]
    public async Task GracePath_KeepsMatchObservedBeforeDeadline()
    {
        ScriptedTime clock = new() { FireFirstTimer = true };
        DeferredWindows windows = new(clock, late: false);
        WaitConditionService service = Create(windows: windows, time: clock);

        OperationResult<WaitConditionResult> result = await service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        Assert.True(windows.ProducedMatch);
        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Equal(42, Assert.IsType<WindowWaitObservation>(result.Value.Observed).Pid);
    }

    [Fact]
    public async Task CallerCancel_DuringGrace_DoesNotReturnProbeFailure()
    {
        ScriptedTime clock = new();
        GateWindows windows = new(
            clock.GraceArmed.Task,
            OperationResult<WindowWaitList>.Fail("window_query_failed", "The window list could not be read."));
        WaitConditionService service = Create(windows: windows, time: clock);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        Task<OperationResult<WaitConditionResult>> waiting = service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 30,
            PollIntervalMs = 500
        }, cts.Token);

        await windows.Entered.WaitAsync(Cancel);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(windows.Completed);
    }

    [Fact]
    public async Task CallerCancel_DuringGrace_KeepsSatisfiedMatch()
    {
        ScriptedTime clock = new();
        GateWindows windows = new(
            clock.GraceArmed.Task,
            OperationResult<WindowWaitList>.Ok(
                new WindowWaitList([new WindowSnapshot(42, "notepad", "Hello", "Notepad", 1)], false)));
        WaitConditionService service = Create(windows: windows, time: clock);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        Task<OperationResult<WaitConditionResult>> waiting = service.WaitAsync(new WaitConditionRequest
        {
            Kind = "window_present",
            ProcessName = "notepad",
            TimeoutSeconds = 30,
            PollIntervalMs = 500
        }, cts.Token);

        await windows.Entered.WaitAsync(Cancel);
        cts.Cancel();
        OperationResult<WaitConditionResult> result = await waiting;

        Assert.True(windows.Completed);
        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Satisfied);
        Assert.False(result.Value.TimedOut);
        Assert.Equal(42, Assert.IsType<WindowWaitObservation>(result.Value.Observed).Pid);
    }

    [Fact]
    public async Task SynchronousProbe_ReturnsAtTheDeadlineWhileBlocked()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingServices services = new(started, release);
        WaitConditionService service = Create(services: services, time: TimeProvider.System, realDelay: true);
        Task<OperationResult<WaitConditionResult>> waiting = service.WaitAsync(new WaitConditionRequest
        {
            Kind = "service_state",
            ServiceName = "Spooler",
            ExpectedState = "running",
            TimeoutSeconds = 1,
            PollIntervalMs = 500
        }, Cancel);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2), Cancel);
            Task early = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(200), Cancel));
            Assert.NotSame(waiting, early);
            OperationResult<WaitConditionResult> result = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Assert.True(result.Success, result.Error);
            Assert.False(result.Value!.Satisfied);
            Assert.True(result.Value.TimedOut);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public void WindowSelector_PidAndProcessName_DoesNotUseOrSemantics()
    {
        WindowSelector selector = DesktopWindowWaitProbe.CreateSelector(new WindowWaitQuery(
            "interactive",
            42,
            " Notepad.exe ",
            "Hello",
            "Notepad",
            1));
        WindowSelector orSemantics = new(
            [42],
            ["notepad"],
            null,
            null,
            true,
            false,
            WindowSelector.DefaultLimit);

        Assert.Equal([42], selector.Pids);
        Assert.Empty(selector.ProcessNames);
        int crowded = 0;
        for (int pid = 1; pid <= WindowSelector.DefaultLimit; pid++)
        {
            if (orSemantics.MatchesProcess(pid, "notepad"))
            {
                crowded++;
            }

            if (pid != 42)
            {
                Assert.False(selector.MatchesProcess(pid, "notepad"));
            }
        }

        Assert.Equal(WindowSelector.DefaultLimit, crowded);
        Assert.True(selector.MatchesProcess(42, "cmd"));
    }

    private static void HideJobTask(JobManager jobs, string id)
    {
        FieldInfo jobsField = typeof(JobManager).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object map = jobsField.GetValue(jobs)!;
        object?[] args = [id, null];
        bool found = (bool)map.GetType().GetMethod("TryGetValue")!.Invoke(map, args)!;
        Assert.True(found);
        object entry = args[1]!;
        PropertyInfo task = entry.GetType().GetProperty("Task")!;
        Assert.NotNull(task.GetValue(entry));
        task.SetValue(entry, null);
        object completion = entry.GetType().GetProperty("Completion")!.GetValue(entry)!;
        Task completionTask = (Task)completion.GetType().GetProperty("Task")!.GetValue(completion)!;
        Assert.False(completionTask.IsCompleted);
    }

    private WaitConditionService Create(
        EnabledModules? enabled = null,
        bool inferModules = false,
        VestigoOptions? options = null,
        JobManager? jobs = null,
        IProcessWaitProbe? processes = null,
        IServiceControl? services = null,
        IWindowWaitProbe? windows = null,
        ITcpConnectProbe? tcp = null,
        TimeProvider? time = null,
        bool realDelay = false,
        ILogger<WaitConditionService>? logger = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        VestigoOptions vestigo = options ?? Options();
        Func<TimeSpan, CancellationToken, Task>? pause = realDelay
            ? null
            : delay ?? ((span, token) =>
            {
                token.ThrowIfCancellationRequested();
                _delays.Add(span);
                _clock.Advance(span);
                return Task.CompletedTask;
            });
        return new WaitConditionService(
            time ?? (realDelay ? TimeProvider.System : _clock),
            jobs ?? CreateJobs(),
            new RootPolicy(vestigo),
            vestigo,
            inferModules ? null : enabled ?? Enabled("Jobs", "Processes", "Services", "Files", "Desktop", "Diagnostics"),
            processes,
            services,
            windows,
            tcp,
            pause,
            logger);
    }

    private JobManager CreateJobs() => new(new VestigoOptions(), Path.Combine(_root, "jobs", Guid.NewGuid().ToString("N")));

    private VestigoOptions Options(RootAccess access = RootAccess.Read) => new()
    {
        Roots = [new RootDefinition { Name = "work", Path = _root, Access = access }]
    };

    private string Work(string name) => Path.Combine(_root, name);

    private static EnabledModules Enabled(params string[] names) => new(names);

    private static ServiceInfo Service(string name, string state) =>
        new(name, name, "win32", "WIN32_OWN_PROCESS", state, "demand", null, null, []);

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // A job spool can still be open for a moment after cancellation.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utc;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _utc.UtcTicks;

        public void Advance(TimeSpan by) => _utc = _utc.Add(by);
    }

    private sealed class FakeProcesses : IProcessWaitProbe
    {
        public List<ProcessSnapshot> Items { get; } = [];

        public int Calls { get; private set; }

        public string? QueriedName { get; private set; }

        public Action? OnQuery { get; set; }

        public IReadOnlyList<ProcessSnapshot> Query(string? processName, int? pid, int? sessionId)
        {
            Calls++;
            QueriedName = processName;
            OnQuery?.Invoke();
            return Items.ToArray();
        }
    }

    private sealed class FakeServices : IServiceControl
    {
        public ServiceInfo? Current { get; set; }

        public int Calls { get; private set; }

        public IReadOnlyList<ServiceInfo> List(ServiceKind kind) => throw new NotSupportedException();

        public ServiceInfo? Get(string name)
        {
            Calls++;
            return Current is not null && string.Equals(Current.Name, name, StringComparison.OrdinalIgnoreCase) ? Current : null;
        }

        public void Start(string name, IReadOnlyList<string> arguments) => throw new NotSupportedException();

        public void Stop(string name) => throw new NotSupportedException();

        public IReadOnlyList<string> ActiveDependents(string name) => throw new NotSupportedException();

        public void SetStartType(string name, ServiceStartType startType) => throw new NotSupportedException();
    }

    private sealed class FakeWindows : IWindowWaitProbe
    {
        public List<WindowSnapshot> Items { get; } = [];

        public bool Truncated { get; set; }

        public int Calls { get; private set; }

        public WindowWaitQuery? LastQuery { get; private set; }

        public Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            LastQuery = query;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(OperationResult<WindowWaitList>.Ok(new WindowWaitList(Items.ToArray(), Truncated)));
        }
    }

    private sealed class BlockingWindows : IWindowWaitProbe
    {
        public bool ObservedCancellation { get; private set; }

        public TimeSpan SeenTimeout { get; private set; }

        public async Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            SeenTimeout = timeout;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = true;
                throw;
            }

            return OperationResult<WindowWaitList>.Ok(new WindowWaitList([], false));
        }
    }

    private sealed class MatchingWindows : IWindowWaitProbe
    {
        public Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult<WindowWaitList>.Ok(
                new WindowWaitList([new WindowSnapshot(42, "notepad", "Hello", "Notepad", 1)], false)));
    }

    private sealed class DeferredWindows(ScriptedTime clock, bool late) : IWindowWaitProbe
    {
        public bool ProducedMatch { get; private set; }

        public async Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await clock.GraceArmed.Task.ConfigureAwait(false);
            if (late)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }

            ProducedMatch = true;
            return OperationResult<WindowWaitList>.Ok(
                new WindowWaitList([new WindowSnapshot(42, "notepad", "Hello", "Notepad", 1)], false));
        }
    }

    private sealed class GateWindows(Task release, OperationResult<WindowWaitList> result) : IWindowWaitProbe
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public bool Completed { get; private set; }

        public async Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await release.ConfigureAwait(false);
            Completed = true;
            return result;
        }
    }

    /// <summary>
    ///     Timers stay queued until <see cref="Advance" />.
    ///     The first timer can fire immediately and move the clock to its due time, which is the deadline.
    ///     The second timer is the grace delay and releases <see cref="GraceArmed" /> without waiting on the wall clock.
    /// </summary>
    private sealed class ScriptedTime : TimeProvider
    {
        private long _now;
        private int _timers;
        private TimerCallback? _graceCallback;
        private object? _graceState;
        private long _graceDue = long.MaxValue;

        public bool FireFirstTimer { get; init; }

        public TaskCompletionSource GraceArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_now);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers++;
            if (_timers == 1 && FireFirstTimer)
            {
                if (dueTime > TimeSpan.Zero)
                {
                    _now += dueTime.Ticks;
                }

                callback(state);
                return new IdleTimer();
            }

            if (_timers == 2)
            {
                _graceCallback = callback;
                _graceState = state;
                _graceDue = dueTime > TimeSpan.Zero ? _now + dueTime.Ticks : _now;
                GraceArmed.TrySetResult();
            }

            return new IdleTimer();
        }

        public void Advance(TimeSpan by)
        {
            _now += by.Ticks;
            if (_graceCallback is not null && _now >= _graceDue)
            {
                TimerCallback callback = _graceCallback;
                object? state = _graceState;
                _graceCallback = null;
                callback(state);
            }
        }
    }

    private sealed class BlockingServices(TaskCompletionSource started, TaskCompletionSource release) : IServiceControl
    {
        public IReadOnlyList<ServiceInfo> List(ServiceKind kind) => throw new NotSupportedException();

        public ServiceInfo? Get(string name)
        {
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return null;
        }

        public void Start(string name, IReadOnlyList<string> arguments) => throw new NotSupportedException();

        public void Stop(string name) => throw new NotSupportedException();

        public IReadOnlyList<string> ActiveDependents(string name) => throw new NotSupportedException();

        public void SetStartType(string name, ServiceStartType startType) => throw new NotSupportedException();
    }

    private sealed class ImmediateDeadlineTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return new IdleTimer();
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTcp : ITcpConnectProbe
    {
        public bool Connected { get; set; }

        public int Calls { get; private set; }

        public Task<bool> TryConnectAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Connected);
        }
    }

    private sealed class CollectingLogger : ILogger<WaitConditionService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
