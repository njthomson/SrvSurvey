using Newtonsoft.Json.Linq;
using SrvSurvey.net;
using System.Net;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class EddnServiceTests
{
    [Fact]
    public void EnqueuePersistsAsynchronouslyOffCallerThreadAndDrainsOnDispose()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            using var folder = new TemporaryFolder();
            var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
            var transport = EddnTransportTests.createTransport(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            var outbox = new EddnOutbox(
                path,
                transport,
                log: _ => { },
                automaticProcessing: false);

            using (var eddn = new EDDN(transport, outbox, initialEnabled: true, log: _ => { }))
            {
                var sink = (IEddnSessionSink)eddn;
                Assert.True(sink.tryBeginIngestion(out var generation));
                Assert.True(sink.tryEnqueue(prepared(), EddnTransportTests.header(), generation));
                Assert.Equal(1, eddn.pendingCount);
            }

            // Even when Dispose runs before the background writer starts, the accepted write persists cleanly.
            Assert.Single(Directory.GetFiles(path + ".d", "*.json"));
        }
    }

    [Fact]
    public async Task VerifyRuntimeAttributionDetectsSecondEliteClientImmediately()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var outbox = new EddnOutbox(
            path,
            transport,
            log: _ => { },
            automaticProcessing: false);
        var multipleClients = false;

        using var eddn = new EDDN(
            transport,
            outbox,
            initialEnabled: true,
            hasMultipleEliteProcesses: () => multipleClients,
            log: _ => { });
        await eddn.flushWritesAsync();

        var sink = (IEddnSessionSink)eddn;
        Assert.True(sink.tryBeginIngestion(out var generation));
        Assert.True(sink.verifyRuntimeAttribution(generation));

        multipleClients = true;
        Assert.False(sink.verifyRuntimeAttribution(generation));
        Assert.False(sink.tryBeginIngestion(out _));
    }

    [Fact]
    public async Task DisablingSharingDiscardsPendingUploadsAndInvokesRejectionCallback()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var outbox = new EddnOutbox(
            path,
            transport,
            log: _ => { },
            automaticProcessing: false);

        using var eddn = new EDDN(transport, outbox, initialEnabled: true, log: _ => { });
        await eddn.flushWritesAsync();

        var sink = (IEddnSessionSink)eddn;
        Assert.True(sink.tryBeginIngestion(out var generation));
        Assert.True(sink.tryEnqueue(prepared(), EddnTransportTests.header(), generation));
        await eddn.flushWritesAsync();
        Assert.Equal(1, eddn.pendingCount);

        eddn.setEnabled(false);
        await eddn.flushWritesAsync();

        Assert.Equal(0, eddn.pendingCount);
        Assert.False(Directory.Exists(path + ".d"));
        Assert.False(sink.tryBeginIngestion(out _));
        Assert.False(sink.tryEnqueue(prepared(), EddnTransportTests.header(), generation));
    }

    [Fact]
    public async Task BackgroundPersistenceRejectionInvokesSessionRollbackCallback()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        // A 1-byte storage cap forces background persistence to fail cleanly.
        var outbox = new EddnOutbox(
            path,
            transport,
            log: _ => { },
            automaticProcessing: false,
            maximumStoreBytes: 1);

        using var eddn = new EDDN(transport, outbox, initialEnabled: true, log: _ => { });
        await eddn.flushWritesAsync();

        var rejected = false;
        var sink = (IEddnSessionSink)eddn;
        Assert.True(sink.tryBeginIngestion(out var generation));
        Assert.True(sink.tryEnqueue(
            prepared(),
            EddnTransportTests.header(),
            generation,
            onRejected: () => rejected = true));
        await eddn.flushWritesAsync();

        Assert.True(rejected);
        Assert.Equal(0, eddn.pendingCount);
    }

    [Fact]
    public async Task MultipleEliteClientsOrCheckFailurePauseOnTriggerWithoutDroppingPendingQueue()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.path, "eddn-outbox-v1.json");
        var transport = EddnTransportTests.createTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var outbox = new EddnOutbox(
            path,
            transport,
            log: _ => { },
            automaticProcessing: false);
        var logs = new List<string>();
        var now = DateTimeOffset.Parse("2026-12-03T05:00:00Z");
        var checkCalls = 0;
        var multipleClients = false;
        var failCheck = false;

        using var eddn = new EDDN(
            transport,
            outbox,
            initialEnabled: true,
            hasMultipleEliteProcesses: () =>
            {
                checkCalls++;
                return failCheck
                    ? throw new InvalidOperationException("process lookup failed")
                    : multipleClients;
            },
            log: logs.Add,
            utcNow: () => now);
        await eddn.flushWritesAsync();

        // Idle startup performs zero process checks until a real EDDN trigger arrives.
        Assert.Equal(0, checkCalls);

        var sink = (IEddnSessionSink)eddn;
        Assert.True(sink.tryBeginIngestion(out var generation));
        Assert.True(sink.tryBeginIngestion(out _));
        Assert.Equal(1, checkCalls);
        Assert.True(sink.tryEnqueue(prepared(), EddnTransportTests.header(), generation));
        await eddn.flushWritesAsync();
        Assert.Equal(1, eddn.pendingCount);

        // After the 5-second cache expires, the next trigger detects a second local client.
        multipleClients = true;
        now = now.AddSeconds(6);
        Assert.False(sink.tryBeginIngestion(out _));
        Assert.Equal(2, checkCalls);
        Assert.Equal(1, eddn.pendingCount);

        // Once the extra local client exits, the next trigger resumes automatically.
        multipleClients = false;
        now = now.AddSeconds(6);
        Assert.True(sink.tryBeginIngestion(out _));
        Assert.Equal(3, checkCalls);

        // Process lookup failures fail closed without dropping pending uploads.
        failCheck = true;
        now = now.AddSeconds(6);
        Assert.False(sink.tryBeginIngestion(out _));
        Assert.Equal(1, eddn.pendingCount);
        Assert.Contains(logs, line => line.Contains("could not be checked", StringComparison.Ordinal));
    }

    private static EddnPreparedMessage prepared()
    {
        return new EddnPreparedMessage(
            "DockingGranted",
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            EddnTransportTests.message());
    }

    private sealed class TemporaryFolder : IDisposable
    {
        internal readonly string path = Path.Combine(
            Path.GetTempPath(),
            "SrvSurvey-EddnTests-" + Guid.NewGuid().ToString("N"));

        internal TemporaryFolder()
        {
            Directory.CreateDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
}
